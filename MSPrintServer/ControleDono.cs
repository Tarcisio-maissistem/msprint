using System.Text.Json;

namespace MSPrintServer;

/// <summary>O que fazer com o computador que acabou de se apresentar.</summary>
public enum DecisaoDono { Aceita, Recusa, Assume }

/// <summary>
/// v1.4.0 (13/11/2026) — UM CNPJ+SÉRIE, UM COMPUTADOR (pedido do dono).
///
/// Antes: dois computadores configurados com o mesmo CNPJ e série se derrubavam a cada 30 s
/// ("a conexão nova vence") e o MSPrint ficava vermelho sem dizer por quê (caso de 11 a 13/11).
///
/// Agora cada trinca tem um DONO (o primeiro computador que se apresentou). Outro computador
/// com a mesma trinca é RECUSADO e avisado do nome do dono; só entra se o operador confirmar
/// "Usar neste computador" (ASSUMIR), o que revoga o anterior. O dono fica gravado em
/// Diag\donos.json: vale mesmo com o dono desligado e sobrevive a reinício do servidor.
///
/// Agente antigo (não informa o computador) não vira dono e entra como antes — menos quando o
/// dono da trinca está conectado naquele momento (aí ele espera, para não derrubar o dono).
/// </summary>
public sealed class ControleDono
{
    public const string NomeArquivo = "donos.json";
    private readonly string? _caminho;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _donos;

    /// <param name="caminho">Arquivo onde os donos ficam gravados; null = só em memória (testes).</param>
    public ControleDono(string? caminho = null)
    {
        _caminho = caminho;
        _donos = Ler(caminho);
    }

    /// <summary>
    /// Decide a entrada de <paramref name="maquina"/> na trinca. Em Recusa e Assume,
    /// <paramref name="outro"/> é o computador dono (o atual / o que acabou de ser revogado).
    /// </summary>
    public DecisaoDono Decidir(string trinca, string? maquina, bool assumir, out string? outro)
    {
        outro = null;
        if (string.IsNullOrWhiteSpace(maquina)) return DecisaoDono.Aceita;   // agente antigo: regra antiga
        lock (_lock)
        {
            if (!_donos.TryGetValue(trinca, out var dono)) { _donos[trinca] = maquina; Gravar(); return DecisaoDono.Aceita; }
            if (string.Equals(dono, maquina, StringComparison.OrdinalIgnoreCase)) return DecisaoDono.Aceita;
            outro = dono;
            if (!assumir) return DecisaoDono.Recusa;
            _donos[trinca] = maquina; Gravar();
            return DecisaoDono.Assume;
        }
    }

    /// <summary>Dono atual da trinca (null se ainda não há).</summary>
    public string? Dono(string trinca) { lock (_lock) return _donos.TryGetValue(trinca, out var d) ? d : null; }

    /// <summary>
    /// Agente antigo (sem <paramref name="maquina"/>) só fica de fora se a trinca tem dono E esse
    /// dono é quem está conectado agora. Nos outros casos entra como sempre entrou.
    /// </summary>
    public static bool AntigoDeveEsperar(string? maquina, string? dono, string? conectadoAgora)
        => string.IsNullOrWhiteSpace(maquina) && !string.IsNullOrWhiteSpace(dono)
           && string.Equals(dono, conectadoAgora, StringComparison.OrdinalIgnoreCase);

    /// <summary>"NOME~código" -> "NOME" (o que aparece para o operador).</summary>
    public static string Nome(string? maquina)
    {
        if (string.IsNullOrWhiteSpace(maquina)) return "?";
        var i = maquina.IndexOf('~');
        return i > 0 ? maquina[..i] : maquina;
    }

    private static Dictionary<string, string> Ler(string? caminho)
    {
        try
        {
            if (caminho is not null && File.Exists(caminho))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(caminho)) ?? new();
        }
        catch { /* arquivo estragado: recomeça (o primeiro a conectar vira dono de novo) */ }
        return new();
    }

    private void Gravar()
    {
        if (_caminho is null) return;
        try
        {
            // escrita atômica: grava em .tmp e troca
            var tmp = _caminho + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_donos, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _caminho, overwrite: true);
        }
        catch { /* sem disco: vale em memória até o próximo reinício */ }
    }
}
