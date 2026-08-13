using System.Text.RegularExpressions;

namespace MSPrintServer;

/// <summary>
/// Extrai a identidade do terminal a partir da chave de 44 dígitos da NF-e,
/// que já vem no nome do arquivo PDF do cupom. NÃO há cadastro de terminais.
///
/// Layout da chave (44 dígitos):
///   UF(2) AAMM(4) CNPJ(14) modelo(2) série(3) número(9) tpEmis(1) código(8) DV(1)
///   0..1  2..5    6..19     20..21    22..24    25..33     34       35..42   43
///
/// A trinca CNPJ+modelo+série é o "endereço" do terminal. A série é o que a
/// legislação obriga a ser única por ponto de emissão — por isso roteia sozinha.
/// </summary>
public sealed record ChaveNFe(string Cnpj, string Modelo, string Serie, string Numero)
{
    // trinca no MESMO formato que o Agent monta a partir do MSClient.ini
    public string Trinca => $"{Cnpj}|{Modelo}|{Serie}";

    // Uma sequência de 44 dígitos em qualquer lugar do nome do arquivo
    private static readonly Regex R44 = new(@"(\d{44})", RegexOptions.Compiled);

    /// <summary>Tenta achar e decompor a chave no nome do arquivo. false = nome sem chave válida (vai p/ Rejeitados).</summary>
    public static bool TentarExtrair(string nomeArquivo, out ChaveNFe? chave)
    {
        chave = null;
        var m = R44.Match(nomeArquivo);
        if (!m.Success) return false;

        var k = m.Groups[1].Value;
        var cnpj   = k.Substring(6, 14);
        var modelo = k.Substring(20, 2);
        var serie  = k.Substring(22, 3);
        var numero = k.Substring(25, 9);

        // sanidade mínima: modelo 55 (NF-e) ou 65 (NFC-e)
        if (modelo is not ("55" or "65")) return false;

        chave = new ChaveNFe(cnpj, modelo, serie, numero);
        return true;
    }

    public override string ToString() => $"NFe {Cnpj}/{Modelo}/{Serie} nº {Numero}";
}
