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

    // v1.7.0: caderno dos cupons já entregues à fila do Windows (cada cupom entra UMA vez só)
    private readonly EntregaUnica _entregas;

    // v1.10.0: um CNPJ+série, um computador. _assumir = operador confirmou "Usar neste computador";
    // _esperaCts acorda a espera entre tentativas quando ele confirma.
    private volatile bool _assumir;
    private CancellationTokenSource? _esperaCts;
    private static readonly TimeSpan EsperaEmUso = TimeSpan.FromSeconds(60);

    public ConexaoServidor(AgentConfig cfg, Impressora impressora, ILogger log, string versao, EntregaUnica? entregas = null)
    {
        _cfg = cfg; _impressora = impressora; _log = log; _versao = versao;
        _entregas = entregas ?? new EntregaUnica(Path.Combine(HistoricoImpressao.Pasta, "entregues.txt"));
    }

    /// <summary>Laço externo: conecta, opera, e ao cair espera e tenta de novo — para sempre.</summary>
    public async Task ExecutarAsync(CancellationToken ct)
    {
        var espera = TimeSpan.FromSeconds(1);
        var esperaMax = TimeSpan.FromSeconds(30);
        void AoPedirAssumir() { _assumir = true; try { _esperaCts?.Cancel(); } catch { } }
        EstadoConexao.Instancia.AssumirPedido += AoPedirAssumir;

        while (!ct.IsCancellationRequested)
        {
            var esperaDestaVez = (TimeSpan?)null;
            try
            {
                await UmaSessaoAsync(ct);
                espera = TimeSpan.FromSeconds(1); // conectou e operou bem -> zera o backoff
            }
            catch (EmUsoException ex)
            {
                // v1.10.0: o servidor não deixou entrar. Não é queda: fica vermelho COM o motivo e
                // tenta de novo devagar (se liberarem o CNPJ por lá, volta sozinho).
                EstadoConexao.Instancia.DefinirEmUso(ex.Computador);
                _log.LogWarning("{Motivo} Nova tentativa em {Seg}s, ou use 'Usar este CNPJ neste computador' no icone.",
                    ex.Message, (int)EsperaEmUso.TotalSeconds);
                esperaDestaVez = EsperaEmUso;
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

            using (var esperaCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                _esperaCts = esperaCts;
                try { if (!_assumir) await Task.Delay(esperaDestaVez ?? espera, esperaCts.Token); }
                catch (OperationCanceledException) { if (ct.IsCancellationRequested) break; }   // senão: operador mandou assumir
                finally { _esperaCts = null; }
            }
            if (esperaDestaVez is not null) continue;   // recusa não entra no backoff de queda
            // backoff exponencial suave, com teto — nunca inunda o servidor
            espera = TimeSpan.FromSeconds(Math.Min(esperaMax.TotalSeconds, espera.TotalSeconds * 2));
        }
        EstadoConexao.Instancia.AssumirPedido -= AoPedirAssumir;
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
        // v1.10.0: + este computador; ASSUMIR só vai uma vez, logo depois do operador confirmar
        var assumir = _assumir; _assumir = false;
        await stream.WriteAsync(Protocolo.LinhaOla(_cfg, _versao, impressoraEfetiva, IdentidadeMaquina.Atual, assumir), sct);
        if (assumir) _log.LogWarning("Pedindo ao servidor para usar este CNPJ+serie NESTE computador (confirmado pelo operador).");
        _log.LogInformation("Conectado a {Host}:{Porta} como serie {Serie}. Impressora: {Impressora}",
            _cfg.IpServidor, _cfg.Port, _cfg.Serie, impressoraEfetiva);

        // Avisa alto e claro se o terminal está conectado mas incapaz de imprimir — é o caso
        // em que tudo parece verde e o cliente diz "não saiu cupom".
        if (_impressora.MotivoSemFila() is { } impedimento)
            _log.LogWarning("ATENÇÃO: este terminal NÃO vai imprimir — {Motivo}.", impedimento);
        else if (_impressora.MotivoNaoImprimir() is { } parada)
            _log.LogWarning("Impressora parada ({Motivo}) — os cupons vão ficar na fila do Windows até ela voltar.", parada);
        EstadoConexao.Instancia.Definir(StatusAgente.Conectado);
        _entregas.AoConectar();   // reenvio de cupom já entregue (se houver) é esperado a partir de agora

        var ultimoPong = DateTime.UtcNow;
        // v1.7.0: enquanto imprime, o laço de leitura está ocupado e não lê PONG — o heartbeat
        // não pode derrubar a conexão por isso (derrubava em 45 s, antes do teto de 2 min da impressão).
        var imprimindo = false;
        // hora de cada PING ainda sem PONG: o PONG prova que o servidor leu tudo que foi escrito antes
        var pingsSemPong = new System.Collections.Concurrent.ConcurrentQueue<DateTime>();

        // "Sincronizar agora" (bandeja): encerra esta sessão e o laço externo reconecta em 1s.
        // Na reconexão o servidor empurra de novo tudo que está pendente para este caixa.
        var sincronizar = false;
        void AoPedirSincronizar() { sincronizar = true; try { sessaoCts.Cancel(); } catch { } }
        EstadoConexao.Instancia.SincronizacaoPedida += AoPedirSincronizar;

        // Heartbeat: manda PING a cada 15s; se ficar sem PONG, DERRUBA a sessão (cancela o CTS).
        // Toda exceção é engolida aqui dentro — o heartbeat nunca lança pra fora.
        async Task Heartbeat()
        {
            try
            {
                using var timer = new PeriodicTimer(Protocolo.IntervaloPing);
                while (await timer.WaitForNextTickAsync(sct))
                {
                    // impressora voltou e a fila escoou: tira o vermelho da bandeja sem esperar outro cupom
                    if (!imprimindo && EstadoConexao.Instancia.Status == StatusAgente.ErroImpressao
                        && _impressora.MotivoNaoImprimir() is null)
                        EstadoConexao.Instancia.Definir(StatusAgente.Conectado);

                    if (!imprimindo && DateTime.UtcNow - ultimoPong > Protocolo.TimeoutPong)
                    {
                        _log.LogWarning("Servidor sem PONG há {Seg}s — derrubando e reconectando.",
                            (int)Protocolo.TimeoutPong.TotalSeconds);
                        break;
                    }
                    pingsSemPong.Enqueue(DateTime.UtcNow);   // registra ANTES de escrever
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
                        // servidor responde 1 PONG por PING, em ordem: este é do PING mais antigo
                        if (pingsSemPong.TryDequeue(out var pingEm)) _entregas.AoReceberPong(pingEm);
                        break;

                    case Protocolo.Ping: // servidor também pode nos sondar
                        await stream.WriteAsync(Protocolo.LinhaPong(), sct);
                        break;

                    case Protocolo.Cupom:
                        imprimindo = true;
                        EstadoConexao.Instancia.Imprimindo = true;    // v1.9.0: a atualização não troca o programa no meio de um cupom
                        try { await ReceberEImprimirCupomAsync(cmd, buffer, stream, sct, ct); }
                        finally { ultimoPong = DateTime.UtcNow; imprimindo = false; EstadoConexao.Instancia.Imprimindo = false; }
                        break;

                    case Protocolo.Atualizar: // v1.9.0: atualização geral disparada pelo servidor
                        _log.LogInformation("Servidor mandou atualizar ({Linha}).", linha.Trim());
                        EstadoConexao.Instancia.PedirAtualizacao();
                        break;

                    case Protocolo.EmUso:     // v1.10.0: este CNPJ+série é de outro computador
                    case Protocolo.Revogado:  //          ou outro computador acabou de assumir
                    {
                        var nome = cmd.Args.Length >= 1 ? Uri.UnescapeDataString(cmd.Args[0]) : "?";
                        throw new EmUsoException(nome, cmd.Verbo == Protocolo.Revogado
                            ? $"O computador {nome} assumiu este CNPJ+serie; este foi desligado do servidor."
                            : $"Este CNPJ+serie ja esta em uso no computador {nome}; o servidor nao deixou entrar.");
                    }

                    default:
                        // Lixo (ex.: conectou em algo que não é o servidor) — ignora e segue.
                        // Se vier lixo demais, o LeitorLinhas corta a conexão (defesa abaixo).
                        _log.LogDebug("Mensagem ignorada: {Linha}", linha);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (sincronizar && !ct.IsCancellationRequested)
        {
            _log.LogInformation("Sincronizacao pedida pela bandeja - reconectando ao servidor.");
        }
        finally
        {
            EstadoConexao.Instancia.SincronizacaoPedida -= AoPedirSincronizar;
            _entregas.AoCairSessao();         // OK sem PONG depois dele pode não ter chegado ao servidor
            sessaoCts.Cancel();               // para o heartbeat
            try { await pingLoop; } catch { /* observa e ignora qualquer exceção do heartbeat */ }
        }
    }

    /// <summary>
    /// CUPOM id tamanho \n &lt;bytes&gt; — lê o PDF, entrega à fila do Windows e responde OK/FALHA.
    /// v1.7.0: cada cupom entra na fila UMA vez. FALHA (= servidor pode reenviar) só quando nada
    /// chegou à fila; em todo o resto a resposta é OK, e reenvio de cupom já entregue é ignorado.
    /// </summary>
    /// <param name="ct">Conexão: vale para ler e responder.</param>
    /// <param name="ctServico">Agente encerrando: só isto interrompe uma impressão em andamento
    /// (queda de conexão no meio NÃO cancela — o cupom termina de entrar na fila).</param>
    private async Task ReceberEImprimirCupomAsync(Protocolo.Comando cmd, LeitorLinhas buffer,
        NetworkStream stream, CancellationToken ct, CancellationToken ctServico)
    {
        if (cmd.Args.Length < 2 || !int.TryParse(cmd.Args[1], out var tamanho) || tamanho <= 0)
        {
            _log.LogWarning("Cabeçalho de CUPOM inválido.");
            // responde FALHA: sem resposta o servidor deixaria este cupom parado até reconectar
            if (cmd.Args.Length >= 1)
                await stream.WriteAsync(Protocolo.LinhaFalha(cmd.Args[0], "cabeçalho de cupom inválido (PDF vazio?)"), ct);
            return;
        }
        var id = cmd.Args[0];

        var pdf = await buffer.LerBytesAsync(tamanho, ct);

        // O servidor repetiu um cupom que já está na fila do Windows (o OK não chegou lá):
        // só confirma de novo. Imprimir aqui seria a cópia duplicada.
        if (_entregas.JaEntregue(id))
        {
            _log.LogWarning("Cupom {Id} já foi entregue à fila — reenvio do servidor ignorado (não imprime de novo).", id);
            HistoricoImpressao.Instancia.Registrar(id, _impressora.NomeEfetivo(), true,
                "reenvio do servidor ignorado (já entregue à fila)", null);
            await stream.WriteAsync(Protocolo.LinhaOk(id), ct);
            _entregas.MarcarOkEnviado(id);
            return;
        }

        _log.LogInformation("Cupom {Id} recebido ({Bytes} bytes). Imprimindo em {Impressora}.",
            id, tamanho, _impressora.NomeEfetivo());
        EstadoConexao.Instancia.Definir(StatusAgente.Imprimindo, cupom: id);

        _entregas.MarcarEntregando(id);   // gravado ANTES: vale mesmo se o agente cair no meio
        var (ok, motivo, reenviar) = await _impressora.ImprimirAsync(pdf, id, ctServico);
        // historico do terminal (visivel pelo icone da bandeja) - guarda o PDF p/ reimpressao
        HistoricoImpressao.Instancia.Registrar(id, _impressora.NomeEfetivo(), ok, motivo, pdf);

        if (reenviar)
        {
            // nada chegou à fila (sem impressora / driver recusou): libera e o servidor tenta de novo
            _entregas.Liberar(id);
            await stream.WriteAsync(Protocolo.LinhaFalha(id, motivo), ct);
            _log.LogWarning("Cupom {Id} FALHOU ({Motivo}). Servidor vai reenviar.", id, motivo);
            EstadoConexao.Instancia.Definir(StatusAgente.ErroImpressao, erro: motivo);
            return;
        }

        // Entregue (ou incerto): responde OK para o servidor NUNCA mandar este cupom de novo.
        await stream.WriteAsync(Protocolo.LinhaOk(id), ct);
        _entregas.MarcarOkEnviado(id);
        if (ok && motivo.Length == 0)
        {
            _log.LogInformation("Cupom {Id} impresso. OK enviado.", id);
            EstadoConexao.Instancia.Definir(StatusAgente.Conectado);
        }
        else
        {
            // está na fila com a impressora parada, ou a entrega travou: avisa na bandeja
            _log.LogWarning("Cupom {Id}: {Motivo}. OK enviado (não será reenviado).", id, motivo);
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
