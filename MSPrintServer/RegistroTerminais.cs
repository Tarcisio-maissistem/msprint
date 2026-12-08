using System.Collections.Concurrent;

namespace MSPrintServer;

/// <summary>Uma conexão viva de terminal, identificada pela trinca.</summary>
public sealed class TerminalConectado
{
    public required string Trinca { get; init; }
    public required TerminalSessao Sessao { get; init; }
    public DateTime DesdeUtc { get; } = DateTime.UtcNow;
    public DateTime UltimoContatoUtc { get; set; } = DateTime.UtcNow;
    public string? UltimoCupomId { get; set; }
    public DateTime? UltimaEntregaUtc { get; set; }
    /// <summary>Versão do agente e impressora efetiva, informadas no OLA (agente >= 1.4.0).</summary>
    public string? VersaoAgente { get; init; }
    public string? Impressora { get; init; }
    /// <summary>v1.4.0: computador ("NOME~código") informado no OLA (agente >= 1.10.0).</summary>
    public string? Maquina { get; init; }
}

/// <summary>
/// Registro dos terminais conectados AGORA. Aplica a regra "um cupom, um terminal"
/// (decisão do dono): registro EXCLUSIVO por trinca — a conexão mais recente vence,
/// a anterior é encerrada e o evento vai ao log. Nunca imprime em dois.
/// </summary>
public sealed class RegistroTerminais
{
    private readonly ConcurrentDictionary<string, TerminalConectado> _porTrinca = new();

    /// <summary>
    /// Registra o terminal. Se já havia um com a mesma trinca, devolve o antigo
    /// (que o chamador vai encerrar) — a conexão nova vence.
    /// </summary>
    public TerminalConectado? Registrar(TerminalConectado novo, out TerminalConectado? substituido)
    {
        substituido = null;
        if (_porTrinca.TryGetValue(novo.Trinca, out var antigo) && !ReferenceEquals(antigo, novo))
            substituido = antigo;

        _porTrinca[novo.Trinca] = novo;
        return substituido;
    }

    /// <summary>Remove o terminal só se a conexão registrada ainda for esta (evita remover a nova por engano).</summary>
    public void Remover(TerminalConectado t)
    {
        if (_porTrinca.TryGetValue(t.Trinca, out var atual) && ReferenceEquals(atual, t))
            _porTrinca.TryRemove(t.Trinca, out _);
    }

    public TerminalConectado? Obter(string trinca)
        => _porTrinca.TryGetValue(trinca, out var t) ? t : null;

    public IReadOnlyCollection<TerminalConectado> Todos() => _porTrinca.Values.ToList();
}
