using System.Collections.Concurrent;

namespace MSPrintServer;

/// <summary>
/// v1.2.0 (02/10/2026) — decide QUANDO um cupom da fila pode ser enviado ao terminal.
///
/// Regra do dono (Frango Assado, 02/10): cada cupom vai UMA vez. Antes o servidor reenviava
/// a cada 2 s enquanto o terminal respondesse FALHA (14 cupons x ~2.140 reenvios numa manhã,
/// 29.985 avisos que encheram o log) e reenviava sozinho após 120 s sem resposta — o que
/// duplicava o cupom quando o terminal só estava lento.
///
///   - enviado e sem resposta: NÃO reenvia nesta conexão (só se o terminal reconectar);
///   - FALHA (nada chegou à fila do terminal): tenta de novo, mas com intervalo.
///
/// Uma instância por conexão de terminal. Lógica pura (relógio injetado) para ser testada.
/// </summary>
public sealed class ControleEnvio
{
    /// <summary>Espera entre uma FALHA e a nova tentativa do mesmo cupom.</summary>
    public static readonly TimeSpan EsperaAposFalha = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, byte> _emVoo = new();          // enviado, aguardando OK/FALHA
    private readonly ConcurrentDictionary<string, DateTime> _liberaEm = new();   // falhou: só reenvia depois disto
    private readonly Func<DateTime> _agora;

    public ControleEnvio(Func<DateTime>? agoraUtc = null) => _agora = agoraUtc ?? (() => DateTime.UtcNow);

    /// <summary>true = pode mandar este cupom agora.</summary>
    public bool PodeEnviar(string id)
    {
        if (_emVoo.ContainsKey(id)) return false;                                     // já foi; aguarda resposta
        if (_liberaEm.TryGetValue(id, out var quando) && _agora() < quando) return false; // falhou há pouco
        return true;
    }

    /// <summary>Marcar ANTES de escrever no socket.</summary>
    public void MarcarEnviado(string id)
    {
        _liberaEm.TryRemove(id, out _);
        _emVoo[id] = 1;
    }

    /// <summary>OK do terminal: o cupom sai da fila e do controle.</summary>
    public void AoConfirmar(string id)
    {
        _emVoo.TryRemove(id, out _);
        _liberaEm.TryRemove(id, out _);
    }

    /// <summary>FALHA do terminal: fica na fila, com nova tentativa só após o intervalo.</summary>
    public void AoFalhar(string id)
    {
        _emVoo.TryRemove(id, out _);
        _liberaEm[id] = _agora() + EsperaAposFalha;
    }
}
