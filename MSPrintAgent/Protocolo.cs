using System.Text;

namespace MSPrintAgent;

/// <summary>
/// Protocolo mínimo MSPrint — 4 mensagens + heartbeat. Uma mensagem por linha (terminada em \n).
/// Cabeçalho em texto; o corpo do CUPOM vem como bloco binário anunciado por tamanho.
///
///   Agent  -> Server   OLA cnpj serie modelo versao [impressora]   (impressora = URL-encoded, opcional)
///   Server -> Agent    CUPOM id tamanhoBytes \n <bytes do pdf>
///   Agent  -> Server   OK id
///   Agent  -> Server   FALHA id motivo
///   ambos  <->         PING / PONG
///
/// Texto puro na porta 3001 (decidido). TLS fica reservado para ligar depois sem mudar o formato.
/// </summary>
public static class Protocolo
{
    public const string Ola   = "OLA";
    public const string Cupom = "CUPOM";
    public const string Ok    = "OK";
    public const string Falha = "FALHA";
    public const string Ping  = "PING";
    public const string Pong  = "PONG";
    /// <summary>v1.9.0: servidor -> terminal, "ATUALIZAR versao". O agente consulta e se atualiza sozinho.</summary>
    public const string Atualizar = "ATUALIZAR";

    /// <summary>v1.10.0: servidor -> terminal. "EMUSO nome" = este CNPJ+série é de outro computador;
    /// "REVOGADO nome" = outro computador assumiu. Nome URL-encoded.</summary>
    public const string EmUso = "EMUSO", Revogado = "REVOGADO";
    /// <summary>v1.10.0: 7º argumento do OLA — o operador confirmou "Usar neste computador".</summary>
    public const string Assumir = "ASSUMIR";

    public static readonly TimeSpan IntervaloPing = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan TimeoutPong   = TimeSpan.FromSeconds(45); // 3 pings sem resposta = conexão morta

    /// <summary>
    /// OLA + (v1.4.0) a impressora efetiva do terminal, URL-encoded para caber em UM argumento
    /// mesmo tendo espaços. Servidor antigo ignora o argumento extra (ele exige >= 3 args),
    /// então dá para atualizar agente e servidor em qualquer ordem.
    /// </summary>
    /// <remarks>
    /// v1.10.0: + o COMPUTADOR ("NOME~código") e, se o operador confirmou, ASSUMIR. Os argumentos
    /// são por posição, então impressora vazia vai como "-" quando há computador.
    /// </remarks>
    public static byte[] LinhaOla(AgentConfig c, string versao, string? impressora = null,
                                  string? maquina = null, bool assumir = false)
    {
        var temMaquina = !string.IsNullOrWhiteSpace(maquina);
        var extra = string.IsNullOrWhiteSpace(impressora)
            ? (temMaquina ? " -" : "")
            : " " + Uri.EscapeDataString(impressora.Length > 300 ? impressora[..300] : impressora);
        if (temMaquina) extra += " " + Uri.EscapeDataString(maquina!) + (assumir ? " " + Assumir : "");
        return Encoding.UTF8.GetBytes($"{Ola} {c.Cnpj} {c.Serie} {c.Modelo} {versao}{extra}\n");
    }

    public static byte[] LinhaOk(string id)
        => Encoding.UTF8.GetBytes($"{Ok} {id}\n");

    public static byte[] LinhaFalha(string id, string motivo)
        => Encoding.UTF8.GetBytes($"{Falha} {id} {SanitizarMotivo(motivo)}\n");

    public static byte[] LinhaPing() => Encoding.UTF8.GetBytes($"{Ping}\n");
    public static byte[] LinhaPong() => Encoding.UTF8.GetBytes($"{Pong}\n");

    /// <summary>Motivo cabe em uma linha: sem quebras, sem excesso.</summary>
    private static string SanitizarMotivo(string m)
    {
        m = m.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return m.Length > 200 ? m[..200] : m;
    }

    public sealed record Comando(string Verbo, string[] Args);

    /// <summary>Parseia a primeira palavra como verbo; o resto como argumentos.</summary>
    public static Comando ParseCabecalho(string linha)
    {
        var partes = linha.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return partes.Length == 0
            ? new Comando("", Array.Empty<string>())
            : new Comando(partes[0].ToUpperInvariant(), partes[1..]);
    }
}
