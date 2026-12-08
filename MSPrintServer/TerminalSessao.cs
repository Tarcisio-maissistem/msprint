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
    /// <summary>v1.3.0: servidor -> terminal. O agente (>= 1.9.0) consulta a versão publicada e se atualiza.</summary>
    public const string Atualizar = "ATUALIZAR";
    /// <summary>v1.4.0: servidor -> terminal. "EMUSO nome" = a trinca é de outro computador (não entra);
    /// "REVOGADO nome" = outro computador assumiu a trinca (este foi desligado). Nome URL-encoded.</summary>
    public const string EmUso = "EMUSO", Revogado = "REVOGADO";
    /// <summary>v1.4.0: 7º argumento do OLA — o operador confirmou "Usar neste computador".</summary>
    public const string Assumir = "ASSUMIR";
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

    // v1.2.0: cada cupom vai UMA vez por conexão; FALHA tem intervalo antes de tentar de novo.
    private readonly ControleEnvio _envio = new();

    // v1.3.0: atualização geral. A versão-alvo é lida de Diag\versao-alvo.txt (uma leitura a cada 30 s,
    // compartilhada entre as sessões); cada sessão guarda quando avisou o seu terminal.
    private DateTime? _ultimoAvisoAtualizacao;
    private static readonly object _alvoLock = new();
    private static string? _alvoCache;
    private static DateTime _alvoLidoEm = DateTime.MinValue;

    // v1.4.0: dono de cada trinca (um CNPJ+série, um computador), compartilhado entre as sessões
    private static ControleDono? _donos;
    private static ControleDono Donos(ServidorConfig cfg)
    {
        lock (_alvoLock) return _donos ??= new ControleDono(Path.Combine(cfg.PastaDiag, ControleDono.NomeArquivo));
    }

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
            // v1.4.0: args[5] = computador ("NOME~código", agente >= 1.10.0); args[6] = ASSUMIR.
            // Trinca que já é de OUTRO computador: não entra, e fica sabendo de quem é.
            var maquina = cmd.args.Length >= 6 ? Desescapar(cmd.args[5]) : null;
            var assumir = cmd.args.Length >= 7 && cmd.args[6].Equals(Assumir, StringComparison.OrdinalIgnoreCase);
            var decisao = Donos(_cfg).Decidir(trinca, maquina, assumir, out var outro);
            if (decisao == DecisaoDono.Recusa)
            {
                _log.LogWarning("Trinca {Trinca} RECUSADA para o computador {Novo} ({End}): ja e do computador {Dono}.",
                    trinca, ControleDono.Nome(maquina), endpoint, ControleDono.Nome(outro));
                await EscreverAsync(Bytes($"{EmUso} {Uri.EscapeDataString(ControleDono.Nome(outro))}\n"), ct);
                return;   // não registra: o dono segue conectado e imprimindo
            }

            // Agente ANTIGO (não informa o computador) numa trinca cujo dono está conectado AGORA: é o
            // segundo computador do caso de 13/11 — se entrasse, derrubaria o dono a cada 30 s. Ele não
            // entende EMUSO; só tem a conexão fechada e tenta de novo. Dono fora do ar: entra como antes.
            if (ControleDono.AntigoDeveEsperar(maquina, Donos(_cfg).Dono(trinca), _registro.Obter(trinca)?.Maquina))
            {
                _log.LogWarning("Trinca {Trinca}: agente antigo de {End} nao entra enquanto o computador dono ({Dono}) esta conectado.",
                    trinca, endpoint, ControleDono.Nome(Donos(_cfg).Dono(trinca)));
                return;
            }

            // args[3] = versão do agente; args[4] = impressora efetiva (agente >= 1.4.0, URL-encoded).
            // Agente antigo não manda: fica null e o status.json mostra "-".
            _terminal = new TerminalConectado
            {
                Trinca = trinca,
                Sessao = this,
                VersaoAgente = cmd.args.Length >= 4 ? cmd.args[3] : null,
                Impressora   = cmd.args.Length >= 5 ? Desescapar(cmd.args[4]) : null,
                Maquina      = maquina
            };

            // Regra "um cupom, um terminal": conexão nova vence, a antiga é derrubada
            _registro.Registrar(_terminal, out var substituido);
            if (substituido is not null)
            {
                _log.LogWarning("Trinca {Trinca} reconectou de {End}. Encerrando a conexão anterior.", trinca, endpoint);
                // v1.4.0: o operador mandou usar ESTE computador — o anterior é avisado antes de cair
                if (decisao == DecisaoDono.Assume)
                    await substituido.Sessao.AvisarRevogadoAsync(ControleDono.Nome(maquina));
                substituido.Sessao.Encerrar();
            }
            if (decisao == DecisaoDono.Assume)
                _log.LogWarning("Trinca {Trinca} passou do computador {Antigo} para o {Novo} (confirmado pelo operador).",
                    trinca, ControleDono.Nome(outro), ControleDono.Nome(maquina));
            _log.LogInformation("Terminal {Trinca} conectado de {End}. Agente {Versao}, impressora: {Impressora}",
                trinca, endpoint, _terminal.VersaoAgente ?? "?", _terminal.Impressora ?? "(não informada)");

            var ultimaAtividade = DateTime.UtcNow;
            using var varreTimer = new PeriodicTimer(IntervaloVarreFila);

            // Loop A: empurra a fila periodicamente
            var empurraLoop = Task.Run(async () =>
            {
                while (await varreTimer.WaitForNextTickAsync(ct))
                {
                    await EmpurrarFilaAsync(trinca, ct);
                    await AvisarAtualizacaoSePrecisoAsync(trinca, ct);   // v1.3.0
                }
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
                            _fila.Confirmar(trinca, c.args[0]);       // move p/ Arquivo (ANTES de liberar o id:
                            _envio.AoConfirmar(c.args[0]);            //  a varredura não pode ver o arquivo já liberado)
                            _log.LogInformation("Cupom {Id} confirmado por {Trinca}.", c.args[0], trinca);
                        }
                        break;
                    case Falha:
                        var idFalha = c.args.FirstOrDefault() ?? "";
                        var motivo = c.args.Length >= 2 ? string.Join(' ', c.args[1..]) : "sem motivo";
                        _envio.AoFalhar(idFalha);                     // nova tentativa só após o intervalo
                        _log.LogWarning("Cupom {Id} FALHOU em {Trinca}: {Motivo}. Fica na fila; nova tentativa em {Seg}s.",
                            idFalha, trinca, motivo, (int)ControleEnvio.EsperaAposFalha.TotalSeconds);
                        break; // permanece na fila (defesa F6), sem martelar o terminal a cada 2 s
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
            // Já foi enviado nesta conexão (aguarda resposta) ou falhou há pouco? Não manda.
            // Reenvio sem resposta só acontece se o terminal reconectar (conexão nova).
            if (!_envio.PodeEnviar(arq.Name)) continue;

            byte[] pdf;
            try { pdf = await File.ReadAllBytesAsync(arq.FullName, ct); }
            catch { continue; } // arquivo sumiu/bloqueado — tenta no próximo ciclo
            if (pdf.Length == 0) continue; // emissor ainda gravando — o terminal não tem o que imprimir

            _envio.MarcarEnviado(arq.Name); // marca em voo ANTES de enviar
            var cabecalho = Bytes($"{Cupom} {arq.Name} {pdf.Length}\n");
            await EscreverAsync(cabecalho, ct);
            await EscreverAsync(pdf, ct);

            if (_terminal is not null) { _terminal.UltimoCupomId = arq.Name; _terminal.UltimaEntregaUtc = DateTime.UtcNow; }
            _log.LogInformation("Cupom {Id} enviado a {Trinca} ({Bytes} bytes). Aguardando OK.", arq.Name, trinca, pdf.Length);

            // Envia um por vez; o OK vem pelo loop de leitura e remove da fila.
            // Se o terminal não confirmar, o arquivo continua na fila até ele reconectar.
            // Para não floodar, só manda o próximo depois de uma pequena pausa.
            await Task.Delay(200, ct);
        }
    }

    /// <summary>
    /// v1.3.0: se há versão-alvo publicada e este terminal está abaixo dela (e entende o comando),
    /// manda "ATUALIZAR versão". Repete a cada 30 min enquanto ele continuar desatualizado.
    /// </summary>
    private async Task AvisarAtualizacaoSePrecisoAsync(string trinca, CancellationToken ct)
    {
        string? alvo;
        lock (_alvoLock)
        {
            if (DateTime.UtcNow - _alvoLidoEm >= ControleAtualizacao.ValidadeLeitura)
            {
                _alvoCache = ControleAtualizacao.LerAlvo(Path.Combine(_cfg.PastaDiag, ControleAtualizacao.NomeArquivoAlvo));
                _alvoLidoEm = DateTime.UtcNow;
            }
            alvo = _alvoCache;
        }
        var agora = DateTime.UtcNow;
        if (!ControleAtualizacao.DeveAvisar(_terminal?.VersaoAgente, alvo, _ultimoAvisoAtualizacao, agora)) return;

        _ultimoAvisoAtualizacao = agora;
        await EscreverAsync(Bytes($"{Atualizar} {alvo}\n"), ct);
        _log.LogInformation("Terminal {Trinca} está na {Versao}; mandei atualizar para a {Alvo}.", trinca, _terminal?.VersaoAgente, alvo);
    }

    private async Task EscreverAsync(byte[] dados, CancellationToken ct)
    {
        await _escrita.WaitAsync(ct);
        try { await _stream.WriteAsync(dados, ct); }
        finally { _escrita.Release(); }
    }

    public void Encerrar() { try { _tcp.Close(); } catch { } }

    /// <summary>v1.4.0: avisa este terminal que outro computador assumiu a trinca. Nunca lança.</summary>
    public async Task AvisarRevogadoAsync(string novoComputador)
    {
        try
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await EscreverAsync(Bytes($"{Revogado} {Uri.EscapeDataString(novoComputador)}\n"), limite.Token);
        }
        catch { /* conexão já morta: ele descobre ao reconectar (recebe EMUSO) */ }
    }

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
