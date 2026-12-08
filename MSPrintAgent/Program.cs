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
//   --versao <arq>   -> (uso interno, v1.9.0) grava a versao deste exe no arquivo e sai: e o teste que a
//                       atualizacao automatica faz no exe BAIXADO antes de trocar o que esta rodando
//   --aguardar-pid N -> (uso interno, v1.9.0) junto de --agent: espera o processo N (a versao velha) sair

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

        if (args.Contains("--versao"))    return GravarVersao(args);   // antes de tudo: nao abre janela nem toca em nada
        if (args.Contains("--agent"))     return RodarAgente(args);
        if (args.Contains("--registrar")) return Instalacao.RegistrarEIniciar() ? 0 : 1;
        if (args.Contains("--atualizar")) return Atualizar(args);
        if (args.Contains("--teste-impressao")) return TesteImpressao(args);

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

    /// <summary>
    /// Modo suporte (v1.6.0): imprime um PDF de cupom (ou a folha de margens) com a calibração do
    /// .ini, sem servidor. Uso: MSPrint.exe --teste-impressao "Impressora" [cupom.pdf] [--arquivo saida] [--reforco 0..2] [--area-px N]
    /// --arquivo manda para arquivo (ex.: Microsoft Print to PDF) — confere a geometria sem gastar papel.
    /// Resultado vai no agent.log; devolve 0 = enviado / 1 = falhou.
    /// </summary>
    private static int TesteImpressao(string[] args)
    {
        var log = new LogArquivoProvider(@"C:\MaisSistem\MSPrint\logs\agent.log").CreateLogger("TesteImpressao");
        try
        {
            var i = Array.IndexOf(args, "--teste-impressao");
            var livres = args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--")).ToList();
            var j = Array.IndexOf(args, "--arquivo");
            var saida = j >= 0 && j + 1 < args.Length ? args[j + 1] : null;

            var cfg = AgentConfig.Load(Path.Combine(PastaExe, "MSClient.ini"));
            var impressora = livres.Count > 0 ? livres[0] : new Impressora(cfg).NomeEfetivo();
            var ajustes = MotorImpressao.Ajustes.De(cfg);
            // v1.9.2: --reforco N compara os níveis sem mexer no .ini
            var k = Array.IndexOf(args, "--reforco");
            if (k >= 0 && k + 1 < args.Length && int.TryParse(args[k + 1], out var rf))
                ajustes = ajustes with { Reforco = Math.Clamp(rf, 0, CupomImagem.ReforcoMax) };
            // v1.9.3: --area-px N finge a área (em pontos) que o driver informa, para reproduzir no
            // escritório a impressora de uma loja cujo driver diz ter menos de 576 pontos
            var m = Array.IndexOf(args, "--area-px");
            double area = m >= 0 && m + 1 < args.Length && double.TryParse(args[m + 1], out var ap) ? ap : 0;
            int folhas = livres.Count > 1
                ? MotorImpressao.Imprimir(File.ReadAllBytes(livres[1]), impressora, ajustes, log, saida, area)
                : MotorImpressao.ImprimirTeste(impressora, ajustes, null, saida);
            log.LogInformation("--teste-impressao: {Folhas} folha(s) em {Imp} (saida={Saida}).", folhas, impressora, saida ?? "papel");
            return 0;
        }
        catch (Exception ex)
        {
            log.LogError("--teste-impressao FALHOU: {Msg}", ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Modo --versao &lt;arquivo&gt; (v1.9.0): prova que este exe abre e diz que versao e'. Grava em arquivo
    /// porque o MSPrint e' programa de janela (sem console): a saida padrao nao e' confiavel.
    /// </summary>
    private static int GravarVersao(string[] args)
    {
        try
        {
            var i = Array.IndexOf(args, "--versao");
            if (i < 0 || i + 1 >= args.Length) return 2;
            File.WriteAllText(args[i + 1], Versao.Atual);
            return 0;
        }
        catch { return 1; }
    }

    /// <summary>
    /// v1.9.0: quem subiu este processo foi a versao velha, logo depois de trocar o exe. Ela ainda segura
    /// a trava de instancia unica por alguns instantes: espera sair (ate 30 s); se travou, encerra.
    /// </summary>
    private static void AguardarAntecessor(string[] args)
    {
        var i = Array.IndexOf(args, "--aguardar-pid");
        if (i < 0 || i + 1 >= args.Length || !int.TryParse(args[i + 1], out var pid)) return;
        try
        {
            using var velho = System.Diagnostics.Process.GetProcessById(pid);
            if (!velho.WaitForExit(30000)) { velho.Kill(); velho.WaitForExit(5000); }
        }
        catch { /* ja saiu (GetProcessById lanca) - e' o caso normal */ }
    }

    private static int RodarAgente(string[] args)
    {
        AguardarAntecessor(args);

        // Instancia unica (defesa F2)
        using var mutex = new Mutex(true, @"Global\MSPrintAgent_UnicaInstancia", out var souOUnico);
        if (!souOUnico)
        {
            // partida normal com outro agente rodando: sai. Vindo de uma atualizacao, a trava pode levar
            // um instante para ser solta pelo processo antigo: espera um pouco antes de desistir.
            if (!args.Contains("--aguardar-pid")) return 0;
            try { souOUnico = mutex.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (AbandonedMutexException) { souOUnico = true; }   // o antigo morreu segurando: a trava e' nossa
            if (!souOUnico) return 0;
        }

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
        var atalhosCorrigidos = Instalacao.CorrigirAtalhosAntigos();   // v1.10.1: atalhos NF-e/PDV com a porta 8443

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new LogArquivoProvider(@"C:\MaisSistem\MSPrint\logs\agent.log"));
        builder.Services.AddHostedService(sp =>
            new AgenteWorker(iniPath, versao, sp.GetRequiredService<ILogger<AgenteWorker>>()));
        builder.Services.AddHostedService<AtualizacaoAutomatica>();   // v1.9.0: se atualiza sozinho

        var host = builder.Build();
        host.Start();
        if (atalhosCorrigidos > 0)
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Instalacao")
                .LogInformation("Atalhos da area de trabalho corrigidos para {Url}: {N}", Instalacao.UrlEmissor, atalhosCorrigidos);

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
