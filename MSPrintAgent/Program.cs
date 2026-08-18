using System.Reflection;
using System.Windows.Forms;
using MSPrintAgent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// UM exe so, tres modos:
//   (sem argumento)  -> janela do INSTALADOR (digita CNPJ, escolhe impressora, Instalar)
//   --agent          -> roda o AGENTE em segundo plano com icone na bandeja
//   --registrar      -> (uso interno, elevado) registra a tarefa de logon e sai
//   --atualizar      -> baixa a versao nova, troca o exe e re-registra (use --silencioso p/ sem janela)

internal static class Program
{
    // Pasta REAL do exe. Em exe unico (single-file) o AppContext.BaseDirectory aponta pra
    // uma pasta temporaria de extracao, NAO pra pasta do exe. O MSClient.ini fica ao lado
    // do exe, entao a config/logs se guiam por aqui (Environment.ProcessPath).
    internal static string PastaExe =>
        Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)!;

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.SystemAware);

        if (args.Contains("--agent"))     return RodarAgente(args);
        if (args.Contains("--registrar")) return Instalacao.RegistrarEIniciar() ? 0 : 1;
        if (args.Contains("--atualizar")) return Atualizar(args);

        // Sem argumento: instalador com janela
        Application.Run(new FormConfig());
        return 0;
    }

    /// <summary>
    /// Modo --atualizar: baixa e troca a versao SEM janela (suporte remoto e teste automatizado).
    /// Escreve o resultado no log do agente e devolve 0 = ok / 1 = falhou.
    /// </summary>
    private static int Atualizar(string[] args)
    {
        // o Atualizador le a URL do .ini; sem isso usaria o default do servidor fiscal
        var iniPath = Path.Combine(PastaExe, "MSClient.ini");
        EstadoConexao.Instancia.IniPath = iniPath;
        EstadoConexao.Instancia.Config = AgentConfig.Load(iniPath);

        var (ok, msg) = Atualizador.AtualizarAsync().GetAwaiter().GetResult();
        var log = new LogArquivoProvider(@"C:\MaisSistem\MSPrint\logs\agent.log").CreateLogger("Atualizador");
        if (ok) log.LogInformation("--atualizar: {Msg}", msg);
        else    log.LogError("--atualizar FALHOU: {Msg}", msg);
        // silencioso quando pedido (o suporte roda pela tarefa agendada, sem ninguem na frente)
        if (!args.Contains("--silencioso"))
            MessageBox.Show(msg, "MSPrint", MessageBoxButtons.OK,
                ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
        return ok ? 0 : 1;
    }

    private static int RodarAgente(string[] args)
    {
        // Instancia unica (defesa F2)
        using var mutex = new Mutex(true, @"Global\MSPrintAgent_UnicaInstancia", out var souOUnico);
        if (!souOUnico) return 0;

        // Rede de seguranca: nenhuma excecao solta derruba o terminal.
        TaskScheduler.UnobservedTaskException += (_, e) => e.SetObserved();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => { };

        // O .ini fica ao lado do exe (PastaExe), NAO em AppContext.BaseDirectory (temp de extracao).
        var iniPath = Path.Combine(PastaExe, "MSClient.ini");
        // Versao vem do csproj (<Version>), nunca mais escrita a mao: o build 1.4.0 se anunciava
        // como "1.3.0" no log e no OLA porque esta linha era uma constante esquecida.
        var versao = Versao.Atual;
        EstadoConexao.Instancia.IniPath = iniPath;
        Atualizador.LimparSobras();             // apaga o .exe.old da atualizacao anterior

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new LogArquivoProvider(@"C:\MaisSistem\MSPrint\logs\agent.log"));
        builder.Services.AddHostedService(sp =>
            new AgenteWorker(iniPath, versao, sp.GetRequiredService<ILogger<AgenteWorker>>()));

        var host = builder.Build();
        host.Start();

        Application.Run(new BandejaIcone()); // laco da bandeja (bloqueia ate sair)

        host.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return 0;
    }
}

/// <summary>Carrega config, valida, e mantem a conexao viva enquanto o app roda.</summary>
sealed class AgenteWorker : BackgroundService
{
    private readonly string _iniPath;
    private readonly string _versao;
    private readonly ILogger<AgenteWorker> _log;

    public AgenteWorker(string iniPath, string versao, ILogger<AgenteWorker> log)
    { _iniPath = iniPath; _versao = versao; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("MSPrintAgent {Versao} iniciando. Config: {Ini}", _versao, _iniPath);
        EstadoConexao.Instancia.Definir(StatusAgente.Iniciando);

        var cfg = AgentConfig.Load(_iniPath);
        if (!cfg.EhValida(out var motivo))
        {
            _log.LogError("Configuracao incompleta: {Motivo}. Aguardando preencher o .ini.", motivo);
            EstadoConexao.Instancia.Definir(StatusAgente.SemConfig, erro: motivo);
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                cfg = AgentConfig.Load(_iniPath);
                if (cfg.EhValida(out _)) break;
            }
            if (stoppingToken.IsCancellationRequested) return;
        }

        EstadoConexao.Instancia.Serie = cfg.Serie;
        EstadoConexao.Instancia.Config = cfg;   // a bandeja troca a impressora nesta instancia
        var impressora = new Impressora(cfg, _log);
        EstadoConexao.Instancia.Impressora = impressora.NomeEfetivo();
        _log.LogInformation("Terminal serie {Serie} | impressora: {Imp}", cfg.Serie, impressora.NomeEfetivo());

        var conexao = new ConexaoServidor(cfg, impressora, _log, _versao);
        await conexao.ExecutarAsync(stoppingToken);

        EstadoConexao.Instancia.Definir(StatusAgente.Desconectado);
        _log.LogInformation("MSPrintAgent encerrando.");
    }
}
