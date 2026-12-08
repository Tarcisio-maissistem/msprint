using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace MSPrintAgent;

/// <summary>
/// Logica de instalacao do terminal, tudo em C# (sem .ps1 externo).
/// - registra a tarefa de logon que roda "exe --agent" na sessao do usuario
/// - cria os atalhos NF-e e PDV na area de trabalho
/// </summary>
public static class Instalacao
{
    public const string NomeTarefa = "MSPrintAgent";

    public static string ExeAtual =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MSPrint.exe");

    /// <summary>
    /// Pasta FIXA de instalacao (regra do dono, 17/08): o instalador pode ser executado de qualquer
    /// lugar (Downloads, Desktop, pendrive) mas o programa, o MSClient.ini, os logs e o historico
    /// moram SEMPRE em C:\MaisSistem\MSPrint. Antes ficava tudo ao lado do instalador -> lixo no Desktop.
    /// </summary>
    public const string PastaInstalacao = @"C:\MaisSistem\MSPrint";
    public static string ExeInstalado => Path.Combine(PastaInstalacao, "MSPrint.exe");
    public static string IniInstalado => Path.Combine(PastaInstalacao, "MSClient.ini");

    /// <summary>true = este processo esta rodando de dentro da pasta de instalacao.</summary>
    public static bool RodandoDaPastaInstalada =>
        string.Equals(Path.GetDirectoryName(ExeAtual)?.TrimEnd('\\'), PastaInstalacao, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Copia o exe que esta rodando para C:\MaisSistem\MSPrint\MSPrint.exe. Se ja existe um
    /// instalado, RENOMEIA o antigo (MSPrint.exe.anterior-AAAAMMDD-HHmm) e poe o novo no lugar - nunca
    /// apaga. Derruba o agente antigo antes (exe em uso nao pode ser renomeado? pode - o Windows
    /// permite renomear exe rodando; mata mesmo assim para o agente novo subir limpo).
    /// </summary>
    public static bool CopiarParaPastaInstalacao()
    {
        try
        {
            Directory.CreateDirectory(PastaInstalacao);
            if (RodandoDaPastaInstalada) return true;   // ja e o exe instalado (ex.: reinstalar/atualizar)
            // mesma versao e mesmo tamanho ja instalados = nada a fazer (evita .old inutil quando
            // o Instalar e o --registrar passam por aqui em sequencia)
            if (File.Exists(ExeInstalado)
                && new FileInfo(ExeInstalado).Length == new FileInfo(ExeAtual).Length
                && FileVersionInfo.GetVersionInfo(ExeInstalado).ProductVersion == FileVersionInfo.GetVersionInfo(ExeAtual).ProductVersion)
                return true;

            foreach (var pr in Process.GetProcessesByName("MSPrint"))
                if (pr.Id != Environment.ProcessId) { try { pr.Kill(); pr.WaitForExit(5000); } catch { } }

            if (File.Exists(ExeInstalado))
            {
                // ".anterior-..." e nao ".old": o Atualizador limpa "*.old" no boot (Win32 casa
                // "*.old" ate com ".old-2026...") e apagaria este backup - visto no teste de 17/08
                var velho = ExeInstalado + $".anterior-{DateTime.Now:yyyyMMdd-HHmm}";
                File.Move(ExeInstalado, velho, overwrite: true);
            }
            File.Copy(ExeAtual, ExeInstalado, overwrite: true);
            return true;
        }
        catch (Exception ex) { UltimoErro = "nao consegui copiar para " + PastaInstalacao + ": " + ex.Message; return false; }
    }

    public static bool EhAdmin()
    {
        try { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    /// <summary>
    /// Registra a tarefa de logon (roda "exe --agent" na sessao do usuario, RunLevel Limited
    /// para imprimir na termica, com auto-restart). Precisa de admin. Usado pelo modo --registrar.
    ///
    /// v1.3.1: NAO usa mais os cmdlets New-ScheduledTask* do PowerShell. Eles falhavam em
    /// terminal de cliente com "New-ScheduledTaskTrigger : nao e possivel localizar um parametro
    /// posicional que aceite o argumento ..." (resolucao de parameter set do modulo ScheduledTasks
    /// varia com a versao do Windows/PowerShell e com nome de usuario/caminho fora do trivial).
    /// Agora monta o XML da tarefa e registra com schtasks.exe - mesmo caminho que o proprio
    /// Agendador de Tarefas usa ao importar, sem depender de parse de aspas nem de cmdlet.
    /// </summary>
    public static bool RegistrarTarefaAgora()
    {
        // a tarefa aponta para o exe INSTALADO (C:\MaisSistem\MSPrint), nunca para o instalador
        // que o tecnico executou do Desktop/Downloads
        var exe = File.Exists(ExeInstalado) ? ExeInstalado : ExeAtual;
        var dir = Path.GetDirectoryName(exe)!;
        var usuario = $"{Environment.MachineName}\\{Environment.UserName}";

        // XML em UTF-16 (exigencia do schtasks /XML) num arquivo temporario
        var xml = MontarXml(exe, dir, usuario);
        var tmp = Path.Combine(Path.GetTempPath(), $"msprint_task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true)); // UTF-16 LE com BOM
            // /F sobrescreve a tarefa antiga (dispensa Unregister separado)
            if (RodarSchtasks($"/Create /TN \"{NomeTarefa}\" /XML \"{tmp}\" /F")) return true;
            var erro1 = UltimoErro;
            // Fallback: alguns ambientes exigem o /RU explicito para casar o principal do XML
            if (RodarSchtasks($"/Create /TN \"{NomeTarefa}\" /XML \"{tmp}\" /RU \"{usuario}\" /F")) return true;
            UltimoErro = $"{erro1} | {UltimoErro}";  // mostra as duas tentativas na UI
            return false;
        }
        catch (Exception ex) { UltimoErro = ex.Message; return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>XML da tarefa: gatilho de logon do usuario, sessao interativa, reinicio automatico.</summary>
    private static string MontarXml(string exe, string dir, string usuario)
    {
        // escapa & < > " ' nos caminhos e no nome do usuario (pasta de perfil pode ter qualquer coisa)
        string X(string s) => System.Security.SecurityElement.Escape(s) ?? "";
        return new StringBuilder()
            .AppendLine("<?xml version=\"1.0\" encoding=\"UTF-16\"?>")
            .AppendLine("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">")
            .AppendLine("  <RegistrationInfo>")
            .AppendLine("    <Description>MSPrint Agent - imprime cupons NFC-e na termica do terminal.</Description>")
            .AppendLine("  </RegistrationInfo>")
            .AppendLine("  <Triggers>")
            .AppendLine("    <LogonTrigger>")
            .AppendLine("      <Enabled>true</Enabled>")
            .AppendLine($"      <UserId>{X(usuario)}</UserId>")   // so no logon DESTE usuario
            .AppendLine("    </LogonTrigger>")
            .AppendLine("  </Triggers>")
            .AppendLine("  <Principals>")
            .AppendLine("    <Principal id=\"Author\">")
            .AppendLine($"      <UserId>{X(usuario)}</UserId>")
            .AppendLine("      <LogonType>InteractiveToken</LogonType>")  // sessao do usuario = enxerga a impressora
            .AppendLine("      <RunLevel>LeastPrivilege</RunLevel>")      // sem elevacao (equivale ao Limited antigo)
            .AppendLine("    </Principal>")
            .AppendLine("  </Principals>")
            .AppendLine("  <Settings>")
            .AppendLine("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>")
            .AppendLine("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>")
            .AppendLine("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>")
            .AppendLine("    <AllowHardTerminate>true</AllowHardTerminate>")
            .AppendLine("    <StartWhenAvailable>true</StartWhenAvailable>")
            .AppendLine("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>")
            .AppendLine("    <IdleSettings>")
            .AppendLine("      <StopOnIdleEnd>false</StopOnIdleEnd>")
            .AppendLine("      <RestartOnIdle>false</RestartOnIdle>")
            .AppendLine("    </IdleSettings>")
            .AppendLine("    <AllowStartOnDemand>true</AllowStartOnDemand>")
            .AppendLine("    <Enabled>true</Enabled>")
            .AppendLine("    <Hidden>false</Hidden>")
            .AppendLine("    <RunOnlyIfIdle>false</RunOnlyIfIdle>")
            .AppendLine("    <WakeToRun>false</WakeToRun>")
            .AppendLine("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>")  // nunca expira
            .AppendLine("    <Priority>7</Priority>")
            .AppendLine("    <RestartOnFailure>")
            .AppendLine("      <Interval>PT1M</Interval>")                    // cai -> volta em 1 min
            .AppendLine("      <Count>999</Count>")
            .AppendLine("    </RestartOnFailure>")
            .AppendLine("  </Settings>")
            .AppendLine("  <Actions Context=\"Author\">")
            .AppendLine("    <Exec>")
            .AppendLine($"      <Command>{X(exe)}</Command>")
            .AppendLine("      <Arguments>--agent</Arguments>")
            .AppendLine($"      <WorkingDirectory>{X(dir)}</WorkingDirectory>")
            .AppendLine("    </Exec>")
            .AppendLine("  </Actions>")
            .AppendLine("</Task>")
            .ToString();
    }

    /// <summary>
    /// Registra a tarefa elevando (UAC) quando o processo atual nao e admin - reexecuta a si
    /// mesmo com --registrar. E o caminho usado pelo botao Instalar e pelo Atualizar.
    /// </summary>
    public static bool RegistrarElevandoSePreciso()
    {
        if (EhAdmin()) return RegistrarEIniciar();
        try
        {
            var alvo = File.Exists(ExeInstalado) ? ExeInstalado : ExeAtual;
            var psi = new ProcessStartInfo(alvo, "--registrar") { UseShellExecute = true, Verb = "runas" };
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0) UltimoErro = "o registro elevado terminou com erro (permissao negada?).";
            return p.ExitCode == 0;
        }
        catch (Exception ex) { UltimoErro = ex.Message; return false; }
    }

    /// <summary>Registra a tarefa e ja sobe o agente. Usado pelo modo --registrar (elevado).</summary>
    public static bool RegistrarEIniciar()
    {
        if (!CopiarParaPastaInstalacao()) return false;   // garante o exe em C:\MaisSistem\MSPrint
        if (!RegistrarTarefaAgora()) return false;
        IniciarAgora();
        return true;
    }

    /// <summary>Sobe o agente agora (roda a tarefa na sessao).</summary>
    public static void IniciarAgora()
    {
        try
        {
            // mata instancia antiga que possa estar rodando (para pegar a config nova)
            foreach (var pr in Process.GetProcessesByName("MSPrint"))
                if (pr.Id != Environment.ProcessId) { try { pr.Kill(); } catch { } }
            var psi = new ProcessStartInfo("schtasks.exe", $"/Run /TN \"{NomeTarefa}\"") { UseShellExecute = false, CreateNoWindow = true };
            Process.Start(psi)?.WaitForExit(8000);
        }
        catch { }
    }

    // v1.10.1 (08/12/2026, pedido do dono): os atalhos usam o endereco COM a porta 8443
    public const string UrlEmissor = "https://fiscal.maissistem.com.br:8443";
    public static string UrlNfe => UrlEmissor + "/management/sainvoices";
    public static string UrlPdv => UrlEmissor + "/pos";

    /// <summary>Cria os atalhos NF-e e PDV na Area de Trabalho do usuario.</summary>
    public static void CriarAtalhos()
    {
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        CriarUrl(Path.Combine(desk, "NF-e.url"), UrlNfe);
        CriarUrl(Path.Combine(desk, "PDV.url"),  UrlPdv);
    }

    /// <summary>
    /// v1.10.1: corrige os atalhos ja existentes que apontam para o endereco SEM porta (instalados ate a 1.10.0).
    /// Roda na partida do agente, entao as lojas que se atualizam sozinhas ganham o atalho novo sem reinstalar.
    /// So reescreve atalho que existe e aponta para fiscal.maissistem.com.br sem ":"; nao cria nem apaga nada.
    /// Devolve quantos atalhos foram corrigidos.
    /// </summary>
    public static int CorrigirAtalhosAntigos()
    {
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var n = 0;
        foreach (var (nome, url) in new[] { ("NF-e.url", UrlNfe), ("PDV.url", UrlPdv) })
        {
            var caminho = Path.Combine(desk, nome);
            try
            {
                if (!File.Exists(caminho)) continue;
                var txt = File.ReadAllText(caminho);
                // antigo = aponta para o Emissor sem porta; ja corrigido ou de outro endereco = nao mexe
                if (!txt.Contains("URL=https://fiscal.maissistem.com.br/", StringComparison.OrdinalIgnoreCase)) continue;
                CriarUrl(caminho, url);
                n++;
            }
            catch { }
        }
        return n;
    }

    private static void CriarUrl(string caminho, string url)
    {
        try { File.WriteAllText(caminho, $"[InternetShortcut]\r\nURL={url}\r\n", new UTF8Encoding(false)); } catch { }
    }

    /// <summary>Roda o schtasks.exe e guarda a saida (o schtasks escreve o erro no stdout, em pt-BR).</summary>
    private static bool RodarSchtasks(string argumentos)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", argumentos)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi)!;
            var saida = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();
            UltimoErro = p.ExitCode == 0 ? "" : saida.Trim();
            return p.ExitCode == 0;
        }
        catch (Exception ex) { UltimoErro = ex.Message; return false; }
    }

    /// <summary>Mensagem de erro da ultima operacao (para a UI mostrar).</summary>
    public static string UltimoErro { get; private set; } = "";
}
