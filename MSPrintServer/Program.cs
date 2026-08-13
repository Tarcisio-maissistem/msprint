using System.Net;
using System.Net.Sockets;
using MSPrintServer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// MSPrintServer — serviço Windows no SERVIDOR fiscal.
// Headless (F1): nunca abre janela, sobe no boot sem sessão.
// Instância única (F2): mutex global impede duas cópias na mesma porta.

const string MutexNome = @"Global\MSPrintServer_UnicaInstancia";
using var mutex = new Mutex(true, MutexNome, out var souOUnico);
if (!souOUnico)
{
    Console.Error.WriteLine("MSPrintServer já está em execução. Esta segunda cópia vai encerrar.");
    return 2;
}

var baseDir = AppContext.BaseDirectory;
var iniPath = Path.Combine(baseDir, "MSPrintServer.ini");

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "MSPrintServer");
builder.Services.AddHostedService(sp => new ServidorWorker(iniPath, sp.GetRequiredService<ILogger<ServidorWorker>>()));
await builder.Build().RunAsync();
return 0;

/// <summary>Amarra tudo: config, pastas, vigia da pasta, status.json e o accept-loop TCP.</summary>
sealed class ServidorWorker : BackgroundService
{
    private readonly string _iniPath;
    private readonly ILogger<ServidorWorker> _log;

    public ServidorWorker(string iniPath, ILogger<ServidorWorker> log) { _iniPath = iniPath; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var cfg = ServidorConfig.Load(_iniPath);
        cfg.GarantirPastas();
        _log.LogInformation("MSPrintServer iniciando na porta {Porta}. Entrada: {Entrada}", cfg.Port, cfg.PastaEntrada);

        var registro = new RegistroTerminais();
        var fila = new Fila(cfg);

        using var vigia = new VigiaPasta(cfg, fila, _log);
        vigia.Iniciar(ct);

        var status = new StatusJson(cfg, registro, fila, _log);
        _ = status.ExecutarAsync(ct);

        // Accept-loop: cada terminal que conecta vira uma TerminalSessao independente
        var listener = new TcpListener(IPAddress.Any, cfg.Port);
        listener.Start();
        _log.LogInformation("Escutando terminais na porta {Porta}.", cfg.Port);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient cliente;
                try { cliente = await listener.AcceptTcpClientAsync(ct); }
                catch (OperationCanceledException) { break; }

                var sessao = new TerminalSessao(cliente, fila, registro, cfg, _log);
                _ = sessao.ExecutarAsync(ct); // não aguarda — cada terminal roda em paralelo
            }
        }
        finally
        {
            listener.Stop();
            _log.LogInformation("MSPrintServer encerrando.");
        }
    }
}
