namespace MSPrintAgent;

/// <summary>
/// v1.9.0 (11/11/2026) — QUANDO e DE ONDE o agente se atualiza sozinho.
///
/// Até a 1.8.0 a atualização só acontecia com alguém clicando em "Buscar atualização" em cada loja.
/// Em 11/11 a correção do cupom ilegível (1.8.0) ficou pronta e não havia como levá-la aos terminais
/// sem falar com loja por loja. Regra do dono: o agente se atualiza sozinho quando vê versão nova,
/// e o servidor pode disparar a atualização de todos.
///
/// Lógica pura (sem rede, sem relógio fixo) para ser testada em qualquer SO.
/// </summary>
public static class PoliticaAtualizacao
{
    /// <summary>true = <paramref name="publicada"/> é MAIOR que <paramref name="atual"/>. Lixo nunca é "mais nova".</summary>
    public static bool EhMaisNova(string? publicada, string? atual)
        => Version.TryParse(publicada, out var nova) && Version.TryParse(atual, out var esta) && nova > esta;

    // Os intervalos têm sorteio de propósito: o instalador tem ~180 MB e sai do link de casa.
    // Sem sorteio, todas as lojas baixariam no mesmo segundo.

    /// <summary>Primeira consulta depois de o agente subir: 3 a 8 minutos (deixa o caixa abrir em paz).</summary>
    public static TimeSpan PrimeiraEspera(Random sorteio) => TimeSpan.FromSeconds(sorteio.Next(180, 481));

    /// <summary>Consultas seguintes: a cada ~6 horas (5h30 a 6h30).</summary>
    public static TimeSpan ProximaEspera(Random sorteio) => TimeSpan.FromMinutes(sorteio.Next(330, 391));

    /// <summary>Servidor mandou atualizar: começa em 5 s a 2 min, para as lojas não baixarem todas juntas.</summary>
    public static TimeSpan EsperaAposPedidoDoServidor(Random sorteio) => TimeSpan.FromSeconds(sorteio.Next(5, 121));

    /// <summary>
    /// Endereços a tentar, em ordem. O do .ini primeiro; se ele for HTTPS na porta padrão, o mesmo
    /// endereço na 8443 em seguida — a operadora do servidor barra a ENTRADA na 443 para IPv4,
    /// então loja sem IPv6 só alcança o servidor pela 8443.
    /// </summary>
    public static IReadOnlyList<string> UrlsCandidatas(string? urlBase)
    {
        var lista = new List<string>();
        if (string.IsNullOrWhiteSpace(urlBase)) return lista;
        var principal = urlBase.Trim();
        if (!principal.EndsWith('/')) principal += "/";
        lista.Add(principal);

        if (Uri.TryCreate(principal, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort)
        {
            var reserva = new UriBuilder(uri) { Port = 8443 }.Uri.ToString();
            if (!lista.Contains(reserva, StringComparer.OrdinalIgnoreCase)) lista.Add(reserva);
        }
        return lista;
    }

    /// <summary>
    /// Confere o SHA-256 do instalador contra o publicado. Sem hash publicado (json antigo) não há
    /// o que conferir e passa; com hash publicado, qualquer diferença reprova.
    /// </summary>
    public static bool HashConfere(string? publicado, string? calculado)
    {
        if (string.IsNullOrWhiteSpace(publicado)) return true;
        return string.Equals(publicado.Trim(), calculado?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
