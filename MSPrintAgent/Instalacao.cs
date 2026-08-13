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
    /// </summary>
    public static bool RegistrarTarefaAgora()
    {
        var exe = ExeAtual;
        var dir = Path.GetDirectoryName(exe)!;
        var usuario = $"{Environment.MachineName}\\{Environment.UserName}";
        var ps = new StringBuilder()
            .AppendLine("$ErrorActionPreference='Stop'")
            .AppendLine($"if (Get-ScheduledTask -TaskName '{NomeTarefa}' -EA SilentlyContinue) {{ Unregister-ScheduledTask -TaskName '{NomeTarefa}' -Confirm:$false }}")
            .AppendLine($"$a = New-ScheduledTaskAction -Execute '{exe}' -Argument '--agent' -WorkingDirectory '{dir}'")
            .AppendLine($"$g = New-ScheduledTaskTrigger -AtLogOn -User '{usuario}'")
            .AppendLine($"$p = New-ScheduledTaskPrincipal -UserId '{usuario}' -LogonType Interactive -RunLevel Limited")
            .AppendLine("$s = New-ScheduledTaskSettingsSet -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew")
            .AppendLine($"Register-ScheduledTask -TaskName '{NomeTarefa}' -Action $a -Trigger $g -Principal $p -Settings $s | Out-Null")
            .ToString();
        return RodarPowerShell(ps);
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
            var psi = new ProcessStartInfo("schtasks.exe", $"/run /tn {NomeTarefa}") { UseShellExecute = false, CreateNoWindow = true };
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

    /// <summary>Roda um bloco PowerShell via arquivo temporario (evita inferno de aspas).</summary>
    private static bool RodarPowerShell(string comando)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"msprint_reg_{Guid.NewGuid():N}.ps1");
        try
        {
            File.WriteAllText(tmp, comando, new UTF8Encoding(false));
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{tmp}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            UltimoErro = err;
            return p.ExitCode == 0;
        }
        catch (Exception ex) { UltimoErro = ex.Message; return false; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>Mensagem de erro da ultima operacao (para a UI mostrar).</summary>
    public static string UltimoErro { get; private set; } = "";
}
