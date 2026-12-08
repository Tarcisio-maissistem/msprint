using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MSPrintAgent;

/// <summary>
/// v1.9.0 — vigia de versão: consulta o servidor sozinho (logo depois de subir e a cada ~6 h) e
/// também quando o servidor manda (linha ATUALIZAR). Achou versão nova: baixa, confere, troca o
/// programa e sobe o novo — sem janela, sem pedir permissão do Windows, sem ninguém na frente.
/// Desligável no MSClient.ini (atualizacaoAutomatica = 0).
/// </summary>
sealed class AtualizacaoAutomatica : BackgroundService
{
    private readonly ILogger<AtualizacaoAutomatica> _log;
    public AtualizacaoAutomatica(ILogger<AtualizacaoAutomatica> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var sorteio = new Random();
        using var pedido = new SemaphoreSlim(0);
        void AoPedir() { try { pedido.Release(); } catch { /* encerrando */ } }
        EstadoConexao.Instancia.AtualizacaoPedida += AoPedir;
        try
        {
            var espera = PoliticaAtualizacao.PrimeiraEspera(sorteio);
            while (!ct.IsCancellationRequested)
            {
                // acorda no horário OU quando o servidor pedir
                bool veioDoServidor = await pedido.WaitAsync(espera, ct);
                if (veioDoServidor)
                {
                    var atraso = PoliticaAtualizacao.EsperaAposPedidoDoServidor(sorteio);
                    _log.LogInformation("Servidor pediu atualizacao. Consultando em {Seg} s.", (int)atraso.TotalSeconds);
                    await Task.Delay(atraso, ct);
                    while (pedido.Wait(0)) { }   // pedidos repetidos nesse meio-tempo viram um só
                }
                espera = PoliticaAtualizacao.ProximaEspera(sorteio);

                var cfg = EstadoConexao.Instancia.Config;
                if (cfg is null || !cfg.AtualizacaoAutomatica) continue;   // sem config ou desligada no .ini

                var (atualizou, msg) = await Atualizador.AtualizarSemElevarAsync(() => EstadoConexao.Instancia.Imprimindo, ct);
                if (!atualizou) { _log.LogInformation("Atualizacao automatica: {Msg}", msg); continue; }

                _log.LogInformation("Atualizacao automatica: {Msg} Encerrando esta versao ({Versao}).", msg, Versao.Atual);
                EstadoConexao.Instancia.PedirEncerramento();   // a bandeja fecha o processo; o novo já está esperando
                await Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None);
                Environment.Exit(0);   // rede de segurança: se a bandeja não fechou, sai assim mesmo
            }
        }
        catch (OperationCanceledException) { /* agente encerrando */ }
        finally { EstadoConexao.Instancia.AtualizacaoPedida -= AoPedir; }
    }
}
