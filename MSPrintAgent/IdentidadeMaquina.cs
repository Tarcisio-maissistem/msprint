namespace MSPrintAgent;

/// <summary>
/// v1.10.0 — QUEM É ESTE COMPUTADOR para o servidor: "NOME~código". O nome é o do Windows (é o que
/// o operador reconhece na mensagem "em uso no computador X"); o código é sorteado uma vez e
/// gravado em C:\MaisSistem\MSPrint\maquina.id, para dois computadores de mesmo nome não se confundirem.
/// </summary>
public static class IdentidadeMaquina
{
    private static readonly Lazy<string> _atual = new(Carregar);
    public static string Atual => _atual.Value;

    private static string Carregar()
    {
        var nome = Environment.MachineName;
        try
        {
            var arq = Path.Combine(HistoricoImpressao.Pasta, "maquina.id");
            var codigo = File.Exists(arq) ? File.ReadAllText(arq).Trim() : "";
            if (codigo.Length != 8 || !codigo.All(char.IsLetterOrDigit))
            {
                codigo = Guid.NewGuid().ToString("N")[..8];
                Directory.CreateDirectory(HistoricoImpressao.Pasta);
                File.WriteAllText(arq, codigo);
            }
            return nome + "~" + codigo;
        }
        catch { return nome + "~00000000"; }   // sem disco: pelo menos o nome identifica
    }
}

/// <summary>v1.10.0: o servidor recusou (ou revogou) este computador para o CNPJ+série.</summary>
public sealed class EmUsoException : Exception
{
    public string Computador { get; }
    public EmUsoException(string computador, string mensagem) : base(mensagem) { Computador = computador; }
}
