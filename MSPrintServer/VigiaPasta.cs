using Microsoft.Extensions.Logging;

namespace MSPrintServer;

/// <summary>
/// Vigia a pasta de entrada e roteia cada PDF novo para a fila do terminal certo,
/// lendo a chave da NF-e do nome do arquivo. Faz uma varredura inicial (pega o que
/// já estava lá antes do serviço subir) + FileSystemWatcher para o que chega depois.
/// Nome sem chave válida vai para Rejeitados (defesa F7), não trava a fila.
/// </summary>
public sealed class VigiaPasta : IDisposable
{
    private readonly ServidorConfig _cfg;
    private readonly Fila _fila;
    private readonly ILogger _log;
    private FileSystemWatcher? _fsw;

    public VigiaPasta(ServidorConfig cfg, Fila fila, ILogger log) { _cfg = cfg; _fila = fila; _log = log; }

    public void Iniciar(CancellationToken ct)
    {
        // 1) Varredura inicial: cupons que já estavam na pasta
        foreach (var arq in Directory.GetFiles(_cfg.PastaEntrada, "*.pdf"))
            Rotear(arq);

        // 2) Watcher para os novos
        _fsw = new FileSystemWatcher(_cfg.PastaEntrada, "*.pdf")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
            EnableRaisingEvents = true
        };
        _fsw.Created += (_, e) => AoAparecer(e.FullPath);
        _fsw.Renamed += (_, e) => AoAparecer(e.FullPath);

        // 3) Rede de segurança: FileSystemWatcher pode perder eventos sob carga —
        //    uma varredura leve a cada 10s pega qualquer coisa que escapou.
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { break; }
                foreach (var arq in Directory.GetFiles(_cfg.PastaEntrada, "*.pdf"))
                    Rotear(arq);
            }
        }, ct);

        _log.LogInformation("Vigia ativo em {Pasta}", _cfg.PastaEntrada);
    }

    private void AoAparecer(string caminho)
    {
        // O emissor pode ainda estar gravando; espera o arquivo "assentar" antes de mover.
        _ = Task.Run(async () =>
        {
            if (await EsperarLiberar(caminho)) Rotear(caminho);
        });
    }

    private void Rotear(string caminho)
    {
        try
        {
            if (!File.Exists(caminho)) return;
            var nome = Path.GetFileName(caminho);

            if (!ChaveNFe.TentarExtrair(nome, out var chave) || chave is null)
            {
                _log.LogWarning("Sem chave NF-e válida: {Nome} -> Rejeitados.", nome);
                _fila.Rejeitar(caminho, "nome sem chave de 44 dígitos válida");
                return;
            }

            var id = _fila.Enfileirar(chave.Trinca, caminho);
            _log.LogInformation("Cupom {Id} roteado para {Trinca} ({Chave}).", id, chave.Trinca, chave);
        }
        catch (IOException) { /* arquivo em uso — próxima varredura pega */ }
        catch (Exception ex) { _log.LogError(ex, "Erro ao rotear {Caminho}", caminho); }
    }

    /// <summary>Espera o arquivo parar de crescer e ficar sem lock (emissor terminou de gravar).</summary>
    private static async Task<bool> EsperarLiberar(string caminho, int tentativas = 20)
    {
        long ultimo = -1;
        for (int i = 0; i < tentativas; i++)
        {
            try
            {
                if (!File.Exists(caminho)) return false;
                var tam = new FileInfo(caminho).Length;
                if (tam > 0 && tam == ultimo)
                {
                    using var fs = File.Open(caminho, FileMode.Open, FileAccess.Read, FileShare.None);
                    return true; // conseguiu lock exclusivo = ninguém está gravando
                }
                ultimo = tam;
            }
            catch (IOException) { /* ainda em uso */ }
            await Task.Delay(250);
        }
        return true; // desiste de esperar e tenta rotear mesmo assim
    }

    public void Dispose() => _fsw?.Dispose();
}
