using System.Reflection;

namespace MSPrintAgent;

/// <summary>
/// Versao do MSPrint em UM lugar so: a do assembly (que vem do &lt;Version&gt; do .csproj).
/// Antes o Program.cs tinha "1.3.0" no codigo e o csproj dizia outra coisa - o servidor
/// recebia versao errada no OLA. Fonte unica acaba com isso.
/// </summary>
public static class Versao
{
    /// <summary>Ex.: "1.3.2". Sem o sufixo de build (+abc123) que o SDK pode anexar.</summary>
    public static string Atual { get; } = Ler();

    private static string Ler()
    {
        var asm = Assembly.GetExecutingAssembly();
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var mais = info.IndexOf('+');            // "1.3.2+9a8b7c" -> "1.3.2"
            return mais > 0 ? info[..mais] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
