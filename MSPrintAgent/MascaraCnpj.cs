namespace MSPrintAgent;

/// <summary>
/// v1.9.1 (11/11/2026) — máscara do CNPJ no instalador (pedido do dono): o técnico digita só os
/// números e o campo mostra 00.000.000/0000-00. Colar com ou sem pontuação dá no mesmo.
/// Lógica pura (sem tela) para ser testada em qualquer SO.
/// </summary>
public static class MascaraCnpj
{
    public const int Digitos = 14;

    public static string SoDigitos(string? s) => s is null ? "" : new string(s.Where(char.IsDigit).ToArray());

    /// <summary>Formata o que já foi digitado: "27644" -> "27.644"; 14 dígitos -> "27.644.092/0001-07". Corta o excesso.</summary>
    public static string Formatar(string? texto)
    {
        var d = SoDigitos(texto);
        if (d.Length > Digitos) d = d[..Digitos];
        var sb = new System.Text.StringBuilder(18);
        for (int i = 0; i < d.Length; i++)
        {
            // o separador entra ANTES do dígito que abre o grupo seguinte (nada de ponto sobrando no fim)
            if (i == 2 || i == 5) sb.Append('.');
            else if (i == 8) sb.Append('/');
            else if (i == 12) sb.Append('-');
            sb.Append(d[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Onde o cursor deve ficar no texto formatado para continuar logo depois do mesmo dígito em que
    /// estava (<paramref name="digitosAntes"/> = quantos dígitos havia à esquerda do cursor).
    /// </summary>
    public static int PosicaoDoCursor(string formatado, int digitosAntes)
    {
        if (digitosAntes <= 0) return 0;
        int vistos = 0;
        for (int i = 0; i < formatado.Length; i++)
            if (char.IsDigit(formatado[i]) && ++vistos == digitosAntes) return i + 1;
        return formatado.Length;
    }
}
