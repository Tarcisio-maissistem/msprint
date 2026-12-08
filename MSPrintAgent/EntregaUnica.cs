using System.Text;

namespace MSPrintAgent;

/// <summary>
/// v1.7.0 (02/10/2026) — ENTREGA ÚNICA: cada cupom entra na fila do Windows UMA vez só.
///
/// Caso real (Frango Assado, 02/10): impressora offline a manhã inteira, 14 cupons presos e o
/// servidor reenviando cada um ~2.140 vezes. Regra do dono: o MSPrint entrega o cupom à fila de
/// impressão uma única vez e não fica repetindo.
///
/// Este caderno guarda, em disco, os cupons que JÁ foram entregues à fila mas cujo OK o servidor
/// pode não ter recebido (conexão caiu, agente reiniciou). Se o servidor mandar o mesmo cupom de
/// novo, o agente só responde OK — não imprime outra vez.
///
/// Reimpressão legítima (o emissor regrava o MESMO nome de arquivo) continua saindo: ela só chega
/// depois de o servidor ter recebido o OK da anterior, e aí o cupom já saiu deste caderno.
///
/// Lógica pura (relógio e caminho injetados) para ser testada fora do Windows.
/// </summary>
public sealed class EntregaUnica
{
    /// <summary>
    /// Mesmo cupom chegando de novo neste intervalo após o OK = cópia repetida que já estava a
    /// caminho (servidor antigo reenviava sozinho). Reimpressão de verdade leva >= 5 s para chegar.
    /// </summary>
    public static readonly TimeSpan JanelaCopiaRepetida = TimeSpan.FromSeconds(2);

    /// <summary>Depois de reconectar, por quanto tempo um reenvio do servidor ainda é esperado.</summary>
    public static readonly TimeSpan ValidadeAposConectar = TimeSpan.FromMinutes(10);

    private enum Estado { Pendente, Confirmado }

    private sealed class Entrada
    {
        public Estado Estado;
        public DateTime Quando;        // UTC: quando entrou neste estado
        public DateTime? ValeAte;      // UTC: só para Pendente, definido ao reconectar
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Entrada> _itens = new(StringComparer.Ordinal);
    private readonly string? _arquivo;
    private readonly Func<DateTime> _agora;

    /// <param name="arquivo">Onde persistir (null = só memória, usado em teste).</param>
    /// <param name="agoraUtc">Relógio (null = DateTime.UtcNow).</param>
    public EntregaUnica(string? arquivo, Func<DateTime>? agoraUtc = null)
    {
        _arquivo = arquivo;
        _agora = agoraUtc ?? (() => DateTime.UtcNow);
        Carregar();
    }

    /// <summary>
    /// true = este cupom já foi entregue à fila do Windows e o servidor está repetindo o envio.
    /// O chamador responde OK sem imprimir.
    /// </summary>
    public bool JaEntregue(string id)
    {
        lock (_lock)
        {
            Podar();
            if (!_itens.TryGetValue(id, out var e)) return false;
            // Pendente = entregue, OK não confirmado. Confirmado há instantes = cópia repetida a caminho.
            return e.Estado == Estado.Pendente || _agora() - e.Quando < JanelaCopiaRepetida;
        }
    }

    /// <summary>ANTES de entregar à fila: grava em disco, para valer mesmo se o agente cair no meio.</summary>
    public void MarcarEntregando(string id)
    {
        lock (_lock)
        {
            _itens[id] = new Entrada { Estado = Estado.Pendente, Quando = _agora() };
            Gravar();
        }
    }

    /// <summary>Nada chegou à fila (erro antes do spool): o servidor PODE mandar de novo.</summary>
    public void Liberar(string id)
    {
        lock (_lock)
        {
            if (_itens.Remove(id)) Gravar();
        }
    }

    /// <summary>O OK foi escrito na conexão. Fica guardado até o servidor provar que leu (PONG) ou a conexão cair.</summary>
    public void MarcarOkEnviado(string id)
    {
        lock (_lock)
        {
            _itens[id] = new Entrada { Estado = Estado.Confirmado, Quando = _agora() };
            Gravar();
        }
    }

    /// <summary>
    /// Chegou o PONG de um PING enviado em <paramref name="pingEnviadoEm"/>. O servidor lê a conexão
    /// em ordem: todo OK escrito ANTES daquele PING já foi lido por ele -> sai do caderno de vez.
    /// </summary>
    public void AoReceberPong(DateTime pingEnviadoEm)
    {
        lock (_lock)
        {
            var antes = _itens.Count;
            foreach (var id in _itens.Keys.ToList())
            {
                var e = _itens[id];
                if (e.Estado == Estado.Confirmado && e.Quando < pingEnviadoEm) _itens.Remove(id);
            }
            if (_itens.Count != antes) Gravar();
        }
    }

    /// <summary>
    /// A conexão caiu. OK que o servidor não provou ter lido (sem PONG depois dele) pode ter se
    /// perdido -> volta a pendente: o servidor vai reenviar e o agente não pode imprimir de novo.
    /// </summary>
    public void AoCairSessao()
    {
        lock (_lock)
        {
            foreach (var e in _itens.Values)
                if (e.Estado == Estado.Confirmado) { e.Estado = Estado.Pendente; e.ValeAte = null; }
            Gravar();
        }
    }

    /// <summary>
    /// Conectou de novo: o reenvio do servidor (se houver) vem logo. Passado o prazo, o pendente
    /// expira — senão uma reimpressão legítima, dias depois, seria engolida.
    /// </summary>
    public void AoConectar()
    {
        lock (_lock)
        {
            var limite = _agora() + ValidadeAposConectar;
            foreach (var e in _itens.Values)
                if (e.Estado == Estado.Pendente && e.ValeAte is null) e.ValeAte = limite;
            Podar();
            Gravar();
        }
    }

    /// <summary>Quantos cupons estão guardados (diagnóstico/teste).</summary>
    public int Total { get { lock (_lock) return _itens.Count; } }

    // tira pendente vencido (chamar com o lock na mão)
    private void Podar()
    {
        var agora = _agora();
        foreach (var id in _itens.Keys.ToList())
        {
            var e = _itens[id];
            if (e.Estado == Estado.Pendente && e.ValeAte is { } ate && agora > ate) _itens.Remove(id);
        }
    }

    // formato: id|P ou C|ticks do estado|ticks da validade (0 = sem prazo)
    private void Gravar()
    {
        if (_arquivo is null) return;
        try
        {
            var sb = new StringBuilder();
            foreach (var (id, e) in _itens)
                sb.Append(id).Append('|').Append(e.Estado == Estado.Pendente ? 'P' : 'C').Append('|')
                  .Append(e.Quando.Ticks).Append('|').Append(e.ValeAte?.Ticks ?? 0).Append('\n');
            Directory.CreateDirectory(Path.GetDirectoryName(_arquivo)!);
            var tmp = _arquivo + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
            File.Move(tmp, _arquivo, overwrite: true);   // troca atômica: nunca fica arquivo pela metade
        }
        catch { /* caderno é proteção extra; nunca pode derrubar a impressão */ }
    }

    private void Carregar()
    {
        if (_arquivo is null) return;
        try
        {
            if (!File.Exists(_arquivo)) return;
            foreach (var linha in File.ReadAllLines(_arquivo, Encoding.UTF8))
            {
                var c = linha.Split('|');
                if (c.Length < 4 || c[0].Length == 0) continue;
                if (!long.TryParse(c[2], out var q) || !long.TryParse(c[3], out var v)) continue;
                // O que sobrou no disco não teve o OK provado pelo servidor (o provado sai do
                // caderno no PONG): o agente reiniciou no meio -> tudo volta como pendente.
                _itens[c[0]] = new Entrada
                {
                    Estado = Estado.Pendente,
                    Quando = new DateTime(q, DateTimeKind.Utc),
                    ValeAte = c[1] == "P" && v > 0 ? new DateTime(v, DateTimeKind.Utc) : null
                };
            }
        }
        catch { /* arquivo corrompido não impede o agente de subir */ }
    }
}
