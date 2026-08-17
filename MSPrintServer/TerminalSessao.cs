using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MSPrintServer;

/// <summary>
/// Uma conexão de terminal do lado servidor. Faz o handshake (OLA), empurra os
/// cupons da fila daquele terminal, trata OK/FALHA e mantém o heartbeat.
/// Protocolo (espelho do Agent):
///   Agent  -> OLA cnpj serie modelo versao
///   Server -> CUPOM id tamanho \n &lt;bytes&gt;
///   Agent  -> OK id  |  FALHA id motivo
///   ambos  <-> PING / PONG
/// </summary>
public sealed class TerminalSessao
{
    public const string Ola = "OLA", Cupom = "CUPOM", Ok = "OK", Falha = "FALHA", Ping = "PING", Pong = "PONG";
    private static readonly TimeSpan IntervaloVarreFila = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TimeoutInatividade = TimeSpan.FromSeconds(45); // 3 PINGs

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly Fila _fila;
    private readonly RegistroTerminais _registro;
    private readonly ServidorConfig _cfg;
    private readonly ILogger _log;

    private TerminalConectado? _terminal;
    private readonly SemaphoreSlim _escrita = new(1, 1); // serializa escritas no socket

    // Cupons já ENVIADOS e aguardando OK/FALHA (id -> quando foi enviado).
    // Impede reenviar o mesmo cupom na próxima varredura antes do terminal confirmar
    // (senão imprimiria em duplicado). Reenvia só se estourar o timeout abaixo.
    private readonly ConcurrentDictionary<string, DateTime> _emVoo = new();
    private static readonly TimeSpan TimeoutEmVoo = TimeSpan.FromSeconds(120);

    public TerminalSessao(TcpClient tcp, Fila fila, RegistroTerminais registro, ServidorConfig cfg, ILogger log)
    {
        _tcp = tcp; _stream = tcp.GetStream(); _fila = fila; _registro = registro; _cfg = cfg; _log = log;
        _tcp.NoDelay = true;
    }

    public async Task ExecutarAsync(CancellationToken ct)
    {
        var endpoint = _tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        try
        {
            var leitor = new LeitorLinhas(_stream);

            // 1) Espera o OLA para saber QUEM é o terminal
            var primeira = await leitor.LerLinhaAsync(ct) ?? throw new IOException("sem OLA");
            var cmd = Parse(primeira);
            if (cmd.verbo != Ola || cmd.args.Length < 3)
                throw new IOException($"handshake inválido: {primeira}");

            var trinca = $"{cmd.args[0]}|{cmd.args[2]}|{cmd.args[1]}"; // cnpj|modelo|serie
            // args[3] = versão do agente; args[4] = impressora efetiva (agente >= 1.4.0, URL-encoded).
            // Agente antigo não manda: fica null e o status.json mostra "-".
            _terminal = new TerminalConectado
            {
                Trinca = trinca,
                Sessao = this,
                VersaoAgente = cmd.args.Length >= 4 ? cmd.args[3] : null,
                Impressora   = cmd.args.Length >= 5 ? Desescapar(cmd.args[4]) : null
            };

            // Regra "um cupom, um terminal": conexão nova vence, a antiga é derrubada
            _registro.Registrar(_terminal, out var substituido);
            if (substituido is not null)
            {
                _log.LogWarning("Trinca {Trinca} reconectou de {End}. Encerrando a conexão anterior.", trinca, endpoint);
                substituido.Sessao.Encerrar();
            }
            _log.LogInformation("Terminal {Trinca} conectado de {End}. Agente {Versao}, impressora: {Impressora}",
                trinca, endpoint, _terminal.VersaoAgente ?? "?", _terminal.Impressora ?? "(não informada)");

            var ultimaAtividade = DateTime.UtcNow;
            using var varreTimer = new PeriodicTimer(IntervaloVarreFila);

            // Loop A: empurra a fila periodicamente
            var empurraLoop = Task.Run(async () =>
            {
                while (await varreTimer.WaitForNextTickAsync(ct))
                    await EmpurrarFilaAsync(trinca, ct);
            }, ct);

            // Loop B: lê respostas do terminal
            while (!ct.IsCancellationRequested)
            {
                var linha = await leitor.LerLinhaAsync(ct);
                if (linha is null) throw new IOException("terminal fechou a conexão");
                ultimaAtividade = DateTime.UtcNow;
                if (_terminal is not null) _terminal.UltimoContatoUtc = ultimaAtividade;

                var c = Parse(linha);
                switch (c.verbo)
                {
                    case Ok:
                        if (c.args.Length >= 1)
                        {
                            _emVoo.TryRemove(c.args[0], out _);       // saiu de voo
                            _fila.Confirmar(trinca, c.args[0]);       // move p/ Arquivo
                            _log.LogInformation("Cupom {Id} confirmado por {Trinca}.", c.args[0], trinca);
                        }
                        break;
                    case Falha:
                        var idFalha = c.args.FirstOrDefault() ?? "";
                        var motivo = c.args.Length >= 2 ? string.Join(' ', c.args[1..]) : "sem motivo";
                        _emVoo.TryRemove(idFalha, out _);             // libera para reenviar já no próximo ciclo
                        _log.LogWarning("Cupom {Id} FALHOU em {Trinca}: {Motivo}. Fica na fila para reenvio.", idFalha, trinca, motivo);
                        break; // permanece na fila -> reenviado no próximo ciclo (defesa F6)
                    case Ping:  await EscreverAsync(Bytes($"{Pong}\n"), ct); break;
                    case Pong:  break; // heartbeat vivo
                    default:    _log.LogDebug("Ignorado de {Trinca}: {Linha}", trinca, linha); break;
                }
            }
        }
        catch (OperationCanceledException) { /* encerrando */ }
        catch (Exception ex)
        {
            _log.LogInformation("Sessão {End} encerrada: {Motivo}", endpoint, ex.Message);
        }
        finally
        {
            if (_terminal is not null) _registro.Remover(_terminal);
            try { _tcp.Close(); } catch { }
        }
    }

    /// <summary>Empurra todos os cupons pendentes daquele terminal, em ordem de emissão.</summary>
    private async Task EmpurrarFilaAsync(string trinca, CancellationToken ct)
    {
        foreach (var arq in _fila.Pendentes(trinca))
        {
            // Já foi enviado e ainda espera OK? Não reenvia (evita duplicar), a menos
            // que tenha estourado o timeout (terminal travado sem responder).
            if (_emVoo.TryGetValue(arq.Name, out var enviadoEm))
            {
                if (DateTime.UtcNow - enviadoEm < TimeoutEmVoo) continue;
                _log.LogWarning("Cupom {Id} sem confirmação há mais de {Seg}s — reenviando.", arq.Name, (int)TimeoutEmVoo.TotalSeconds);
            }

            byte[] pdf;
            try { pdf = await File.ReadAllBytesAsync(arq.FullName, ct); }
            catch { continue; } // arquivo sumiu/bloqueado — tenta no próximo ciclo

            _emVoo[arq.Name] = DateTime.UtcNow; // marca em voo ANTES de enviar
            var cabecalho = Bytes($"{Cupom} {arq.Name} {pdf.Length}\n");
            await EscreverAsync(cabecalho, ct);
            await EscreverAsync(pdf, ct);

            if (_terminal is not null) { _terminal.UltimoCupomId = arq.Name; _terminal.UltimaEntregaUtc = DateTime.UtcNow; }
            _log.LogInformation("Cupom {Id} enviado a {Trinca} ({Bytes} bytes). Aguardando OK.", arq.Name, trinca, pdf.Length);

            // Envia um por vez; o OK vem pelo loop de leitura e remove da fila.
            // Se o terminal não confirmar, o arquivo continua e reaparece no próximo ciclo.
            // Para não floodar, só manda o próximo depois de uma pequena pausa.
            await Task.Delay(200, ct);
        }
    }

    private async Task EscreverAsync(byte[] dados, CancellationToken ct)
    {
        await _escrita.WaitAsync(ct);
        try { await _stream.WriteAsync(dados, ct); }
        finally { _escrita.Release(); }
    }

    public void Encerrar() { try { _tcp.Close(); } catch { } }

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>Desfaz o URL-encode do OLA. Terminal mal-comportado não derruba a sessão.</summary>
    private static string? Desescapar(string valor)
    {
        try { return Uri.UnescapeDataString(valor); } catch { return valor; }
    }

    private static (string verbo, string[] args) Parse(string linha)
    {
        var p = linha.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == 0 ? ("", Array.Empty<string>()) : (p[0].ToUpperInvariant(), p[1..]);
    }
}

/// <summary>Lê linhas (\n) e blocos binários de um stream, guardando o resto no buffer.</summary>
internal sealed class LeitorLinhas
{
    private readonly Stream _s; private byte[] _buf = new byte[8192]; private int _ini, _fim;
    public LeitorLinhas(Stream s) => _s = s;

    public async Task<string?> LerLinhaAsync(CancellationToken ct)
    {
        while (true)
        {
            for (int i = _ini; i < _fim; i++)
                if (_buf[i] == (byte)'\n')
                {
                    var linha = Encoding.UTF8.GetString(_buf, _ini, i - _ini).TrimEnd('\r');
                    _ini = i + 1; return linha;
                }
            if (!await EncherAsync(ct)) return null;
        }
    }
    private async Task<bool> EncherAsync(CancellationToken ct)
    {
        if (_ini > 0) { Array.Copy(_buf, _ini, _buf, 0, _fim - _ini); _fim -= _ini; _ini = 0; }
        if (_fim == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
        var n = await _s.ReadAsync(_buf.AsMemory(_fim), ct);
        if (n == 0) return false;
        _fim += n; return true;
    }
}
