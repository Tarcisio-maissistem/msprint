using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MSPrintServer;

/// <summary>
/// Estado observável de FORA (defesa contra "tudo diz que está no ar, mas não funciona").
/// Reescreve status.json a cada 30s: terminais online, fila pendente, última entrega
/// por terminal. É o que o app de configuração e um humano leem para saber a verdade,
/// sem abrir o Gerenciador de Tarefas e adivinhar.
/// </summary>
public sealed class StatusJson
{
    private readonly ServidorConfig _cfg;
    private readonly RegistroTerminais _registro;
    private readonly Fila _fila;
    private readonly ILogger _log;
    private readonly DateTime _inicioUtc = DateTime.UtcNow;

    public StatusJson(ServidorConfig cfg, RegistroTerminais registro, Fila fila, ILogger log)
    { _cfg = cfg; _registro = registro; _fila = fila; _log = log; }

    public async Task ExecutarAsync(CancellationToken ct)
    {
        var caminho = Path.Combine(_cfg.PastaDiag, "status.json");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do { EscreverUmaVez(caminho); }
        while (await EsperarSeguro(timer, ct));
    }

    private static async Task<bool> EsperarSeguro(PeriodicTimer t, CancellationToken ct)
    { try { return await t.WaitForNextTickAsync(ct); } catch { return false; } }

    private void EscreverUmaVez(string caminho)
    {
        try
        {
            var terminais = _registro.Todos().Select(t => new
            {
                trinca = t.Trinca,
                // Impressora efetiva do terminal: sem isso, "não saiu papel" só se diagnostica
                // pedindo o log na máquina do cliente (caso de 16/08/2026).
                impressora = t.Impressora ?? "(agente antigo — não informa)",
                versaoAgente = t.VersaoAgente ?? "?",
                computador = ControleDono.Nome(t.Maquina),          // v1.4.0
                conectadoDesde = t.DesdeUtc.ToLocalTime(),
                ultimoContato = t.UltimoContatoUtc.ToLocalTime(),
                filaPendente = _fila.Contar(t.Trinca),
                ultimoCupom = t.UltimoCupomId,
                ultimaEntrega = t.UltimaEntregaUtc?.ToLocalTime()
            }).ToList();

            var status = new
            {
                servico = "MSPrintServer",
                // v1.3.0: a versão vem do assembly (<Version> do csproj) — o "1.2.0" escrito à mão ficaria errado a cada release
                versao = typeof(StatusJson).Assembly.GetName().Version?.ToString(3) ?? "?",
                agora = DateTime.Now,
                noArDesde = _inicioUtc.ToLocalTime(),
                porta = _cfg.Port,
                terminaisOnline = terminais.Count,
                filaTotalPendente = _fila.ContarTudo(),
                terminais
            };

            var json = JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true });
            // escrita atômica: grava em .tmp e troca, para nunca ser lido pela metade
            var tmp = caminho + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, caminho, overwrite: true);
        }
        catch (Exception ex) { _log.LogDebug(ex, "Falha ao escrever status.json"); }
    }
}
