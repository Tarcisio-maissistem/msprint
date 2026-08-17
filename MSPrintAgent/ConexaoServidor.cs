using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MSPrintAgent;

/// <summary>
/// Mantém uma conexão viva com o MSPrintServer e imprime o que chega.
/// Defesa F3: reconexão que NUNCA desiste (espera crescente de 1s até 30s).
/// Defesa por heartbeat: PING a cada 15s; sem PONG em 45s, derruba e reconecta.
/// </summary>
public sealed class ConexaoServidor
{
    private readonly AgentConfig _cfg;
    private readonly Impressora _impressora;
    private readonly ILogger _log;
    private readonly string _versao;

    public ConexaoServidor(AgentConfig cfg, Impressora impressora, ILogger log, string versao)
    {
        _cfg = cfg; _impressora = impressora; _log = log; _versao = versao;
    }

    /// <summary>Laço externo: conecta, opera, e ao cair espera e tenta de novo — para sempre.</summary>
    public async Task ExecutarAsync(CancellationToken ct)
    {
        var espera = TimeSpan.FromSeconds(1);
        var esperaMax = TimeSpan.FromSeconds(30);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await UmaSessaoAsync(ct);
                espera = TimeSpan.FromSeconds(1); // conectou e operou bem -> zera o backoff
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break; // serviço encerrando, sai limpo
            }
            catch (Exception ex)
            {
                EstadoConexao.Instancia.Definir(StatusAgente.Desconectado, erro: ex.Message);
                _log.LogWarning("Conexao caiu ({Motivo}). Reconectando em {Seg}s.",
                    ex.Message, (int)espera.TotalSeconds);
            }

            try { await Task.Delay(espera, ct); } catch (OperationCanceledException) { break; }
            // backoff exponencial suave, com teto — nunca inunda o servidor
            espera = TimeSpan.FromSeconds(Math.Min(esperaMax.TotalSeconds, espera.TotalSeconds * 2));
        }
    }

    private async Task UmaSessaoAsync(CancellationToken ct)
    {
        using var tcp = new TcpClient();
        // O NOME resolve para o IP na hora da conexão -> troca de IP não quebra o terminal
        await tcp.ConnectAsync(_cfg.IpServidor, _cfg.Port, ct);
        tcp.NoDelay = true;
        using var stream = tcp.GetStream();

        // CTS da sessão: se QUALQUER parte falhar (leitura ou heartbeat), tudo para junto e
        // reconecta. Nenhuma exceção escapa como "não observada" (era a causa do crash).
        using var sessaoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sct = sessaoCts.Token;

        // 1) Se apresenta: "sou CNPJ, série, modelo" + qual impressora vai usar (v1.4.0),
        //    para o servidor mostrar isso no status.json. A SÉRIE é o endereço do terminal.
        var impressoraEfetiva = _impressora.DescricaoEfetiva();
        await stream.WriteAsync(Protocolo.LinhaOla(_cfg, _versao, impressoraEfetiva), sct);
        _log.LogInformation("Conectado a {Host}:{Porta} como serie {Serie}. Impressora: {Impressora}",
            _cfg.IpServidor, _cfg.Port, _cfg.Serie, impressoraEfetiva);

        // Avisa alto e claro se o terminal está conectado mas incapaz de imprimir — é o caso
        // em que tudo parece verde e o cliente diz "não saiu cupom".
        if (_impressora.MotivoNaoImprimir() is { } impedimento)
            _log.LogWarning("ATENÇÃO: este terminal NÃO vai imprimir — {Motivo}.", impedimento);
        EstadoConexao.Instancia.Definir(StatusAgente.Conectado);

        var ultimoPong = DateTime.UtcNow;

        // Heartbeat: manda PING a cada 15s; se ficar sem PONG, DERRUBA a sessão (cancela o CTS).
        // Toda exceção é engolida aqui dentro — o heartbeat nunca lança pra fora.
        async Task Heartbeat()
        {
            try
            {
                using var timer = new PeriodicTimer(Protocolo.IntervaloPing);
                while (await timer.WaitForNextTickAsync(sct))
                {
                    if (DateTime.UtcNow - ultimoPong > Protocolo.TimeoutPong)
                    {
                        _log.LogWarning("Servidor sem PONG há {Seg}s — derrubando e reconectando.",
                            (int)Protocolo.TimeoutPong.TotalSeconds);
                        break;
                    }
                    await stream.WriteAsync(Protocolo.LinhaPing(), sct);
                }
            }
            catch (OperationCanceledException) { /* sessão encerrando, normal */ }
            catch (Exception ex) { _log.LogDebug("Heartbeat parou: {Motivo}", ex.Message); }
            finally { try { sessaoCts.Cancel(); } catch { /* já descartado */ } }
        }

        var pingLoop = Heartbeat(); // função local -> exceções ficam nesta Task, observada no finally

        try
        {
            var buffer = new LeitorLinhas(stream);
            while (!sct.IsCancellationRequested)
            {
                var linha = await buffer.LerLinhaAsync(sct);
                if (linha is null) throw new IOException("servidor fechou a conexão");

                var cmd = Protocolo.ParseCabecalho(linha);
                switch (cmd.Verbo)
                {
                    case Protocolo.Pong:
                        ultimoPong = DateTime.UtcNow;
                        break;

                    case Protocolo.Ping: // servidor também pode nos sondar
                        await stream.WriteAsync(Protocolo.LinhaPong(), sct);
                        break;

                    case Protocolo.Cupom:
                        await ReceberEImprimirCupomAsync(cmd, buffer, stream, sct);
                        break;

                    default:
                        // Lixo (ex.: conectou em algo que não é o servidor) — ignora e segue.
                        // Se vier lixo demais, o LeitorLinhas corta a conexão (defesa abaixo).
                        _log.LogDebug("Mensagem ignorada: {Linha}", linha);
                        break;
                }
            }
        }
        finally
        {
            sessaoCts.Cancel();               // para o heartbeat
            try { await pingLoop; } catch { /* observa e ignora qualquer exceção do heartbeat */ }
        }
    }

    /// <summary>CUPOM id tamanho \n &lt;bytes&gt; — lê o PDF, imprime, e responde OK/FALHA.</summary>
    private async Task ReceberEImprimirCupomAsync(Protocolo.Comando cmd, LeitorLinhas buffer,
        NetworkStream stream, CancellationToken ct)
    {
        if (cmd.Args.Length < 2 || !int.TryParse(cmd.Args[1], out var tamanho) || tamanho <= 0)
        {
            _log.LogWarning("Cabeçalho de CUPOM inválido.");
            return;
        }
        var id = cmd.Args[0];

        var pdf = await buffer.LerBytesAsync(tamanho, ct);
        _log.LogInformation("Cupom {Id} recebido ({Bytes} bytes). Imprimindo em {Impressora}.",
            id, tamanho, _impressora.NomeEfetivo());
        EstadoConexao.Instancia.Definir(StatusAgente.Imprimindo, cupom: id);

        var (ok, motivo) = await _impressora.ImprimirAsync(pdf, id, ct);
        // historico do terminal (visivel pelo icone da bandeja) - guarda o PDF p/ reimpressao
        HistoricoImpressao.Instancia.Registrar(id, _impressora.NomeEfetivo(), ok, motivo, pdf);
        if (ok)
        {
            await stream.WriteAsync(Protocolo.LinhaOk(id), ct);
            _log.LogInformation("Cupom {Id} impresso. OK enviado.", id);
            EstadoConexao.Instancia.Definir(StatusAgente.Conectado);
        }
        else
        {
            await stream.WriteAsync(Protocolo.LinhaFalha(id, motivo), ct);
            _log.LogWarning("Cupom {Id} FALHOU ({Motivo}). Servidor vai reenviar.", id, motivo);
            EstadoConexao.Instancia.Definir(StatusAgente.ErroImpressao, erro: motivo);
        }
    }
}

/// <summary>Lê linhas (\n) e blocos binários de um stream, preservando o que sobra no buffer.</summary>
internal sealed class LeitorLinhas
{
    // Cabeçalho legítimo é curto ("CUPOM id tamanho"). Se uma "linha" passar disto sem \n,
    // é lixo (conectou em algo que não é o servidor) -> corta, não cresce buffer infinito.
    private const int MaxLinha = 64 * 1024;

    private readonly Stream _stream;
    private byte[] _buf = new byte[8192];
    private int _ini, _fim;

    public LeitorLinhas(Stream stream) => _stream = stream;

    public async Task<string?> LerLinhaAsync(CancellationToken ct)
    {
        while (true)
        {
            for (int i = _ini; i < _fim; i++)
            {
                if (_buf[i] == (byte)'\n')
                {
                    var linha = Encoding.UTF8.GetString(_buf, _ini, i - _ini).TrimEnd('\r');
                    _ini = i + 1;
                    return linha;
                }
            }
            if (_fim - _ini > MaxLinha)
                throw new IOException("linha longa demais sem terminador — conexão inválida (lixo?)");
            if (!await EncherAsync(ct)) return null;
        }
    }

    public async Task<byte[]> LerBytesAsync(int n, CancellationToken ct)
    {
        var saida = new byte[n];
        var escrito = 0;
        while (escrito < n)
        {
            if (_ini >= _fim && !await EncherAsync(ct))
                throw new IOException("conexão fechou no meio do cupom");
            var disp = Math.Min(_fim - _ini, n - escrito);
            Array.Copy(_buf, _ini, saida, escrito, disp);
            _ini += disp; escrito += disp;
        }
        return saida;
    }

    private async Task<bool> EncherAsync(CancellationToken ct)
    {
        if (_ini > 0) // compacta o buffer
        {
            Array.Copy(_buf, _ini, _buf, 0, _fim - _ini);
            _fim -= _ini; _ini = 0;
        }
        if (_fim == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
        var lido = await _stream.ReadAsync(_buf.AsMemory(_fim), ct);
        if (lido == 0) return false;
        _fim += lido;
        return true;
    }
}
