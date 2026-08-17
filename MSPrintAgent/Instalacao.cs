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
        var exe = ExeAtual;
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
            var psi = new ProcessStartInfo(ExeAtual, "--registrar") { UseShellExecute = true, Verb = "runas" };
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

    /// <summary>Cria os atalhos NF-e e PDV na Area de Trabalho do usuario.</summary>
    public static void CriarAtalhos()
    {
        var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        CriarUrl(Path.Combine(desk, "NF-e.url"), "https://fiscal.maissistem.com.br/management/sainvoices");
        CriarUrl(Path.Combine(desk, "PDV.url"),  "https://fiscal.maissistem.com.br/pos");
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
