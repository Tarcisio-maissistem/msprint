using System.Text;

namespace MSPrintAgent;

/// <summary>
/// Historico do que este terminal imprimiu - o operador ve pelo icone da bandeja.
/// Guarda em memoria (rapido) E em CSV (sobrevive a reinicio), mais o PDF dos ultimos
/// cupons para permitir REIMPRIMIR quando a via sai borrada / o papel acaba no meio.
/// </summary>
public sealed class HistoricoImpressao
{
    public static HistoricoImpressao Instancia { get; } = new();

    public static readonly string Pasta      = @"C:\MaisSistem\MSPrint";
    public static readonly string PastaPdf   = Path.Combine(Pasta, "cupons");
    public static readonly string ArquivoCsv = Path.Combine(Pasta, "historico.csv");

    private const int MaxMemoria = 200;  // linhas mostradas na janela
    private const int MaxPdfs    = 30;   // cupons guardados para reimpressao

    /// <summary>Uma impressao: quando, qual cupom, onde, deu certo, e o PDF (se ainda guardado).</summary>
    public sealed record Item(DateTime Quando, string CupomId, string Impressora, bool Ok, string Motivo, string? Pdf);

    private readonly object _lock = new();
    private readonly List<Item> _itens = new();

    /// <summary>Disparado quando entra impressao nova (a janela aberta se atualiza sozinha).</summary>
    public event Action? Mudou;

    private HistoricoImpressao() => Carregar();

    /// <summary>Os mais recentes primeiro.</summary>
    public IReadOnlyList<Item> Ultimos()
    {
        lock (_lock) return _itens.OrderByDescending(i => i.Quando).ToList();
    }

    /// <summary>Registra uma impressao (ok ou falha) e guarda o PDF para reimpressao.</summary>
    public void Registrar(string cupomId, string impressora, bool ok, string motivo, byte[]? pdf)
    {
        string? caminhoPdf = null;
        try
        {
            if (pdf is not null && pdf.Length > 0)
            {
                Directory.CreateDirectory(PastaPdf);
                caminhoPdf = Path.Combine(PastaPdf, $"{Limpar(cupomId)}.pdf");
                File.WriteAllBytes(caminhoPdf, pdf);
                PodarPdfs();
            }
        }
        catch { caminhoPdf = null; /* guardar o PDF e' bonus; nunca pode derrubar a impressao */ }

        // sanitiza aqui (nao so no CSV): motivo com \n desalinha a coluna da janela do historico
        var item = new Item(DateTime.Now, cupomId, impressora, ok, Limpar(motivo), caminhoPdf);
        lock (_lock)
        {
            _itens.Add(item);
            if (_itens.Count > MaxMemoria) _itens.RemoveRange(0, _itens.Count - MaxMemoria);
        }
        Gravar(item);
        Mudou?.Invoke();
    }

    /// <summary>Le o CSV ao subir para o historico nao comecar vazio a cada reinicio.</summary>
    private void Carregar()
    {
        try
        {
            if (!File.Exists(ArquivoCsv)) return;
            foreach (var linha in File.ReadLines(ArquivoCsv, Encoding.UTF8).Reverse().Take(MaxMemoria).Reverse())
            {
                var c = linha.Split(';');
                if (c.Length < 5 || !DateTime.TryParse(c[0], out var q)) continue;
                var pdf = c.Length > 5 && c[5].Length > 0 && File.Exists(c[5]) ? c[5] : null;
                _itens.Add(new Item(q, c[1], c[2], c[3] == "OK", c[4], pdf));
            }
        }
        catch { /* historico corrompido nao pode impedir o agente de subir */ }
    }

    private void Gravar(Item i)
    {
        try
        {
            Directory.CreateDirectory(Pasta);
            var linha = string.Join(';',
                i.Quando.ToString("yyyy-MM-dd HH:mm:ss"), Limpar(i.CupomId), Limpar(i.Impressora),
                i.Ok ? "OK" : "FALHA", Limpar(i.Motivo), i.Pdf ?? "");
            File.AppendAllText(ArquivoCsv, linha + Environment.NewLine, Encoding.UTF8);
        }
        catch { /* idem: log/historico nunca derruba impressao */ }
    }

    /// <summary>Mantem so os PDFs mais novos - disco de terminal e' pequeno.</summary>
    private static void PodarPdfs()
    {
        try
        {
            var velhos = new DirectoryInfo(PastaPdf).GetFiles("*.pdf")
                .OrderByDescending(f => f.LastWriteTime).Skip(MaxPdfs);
            foreach (var f in velhos) { try { f.Delete(); } catch { } }
        }
        catch { }
    }

    /// <summary>Tira ';' e quebras de linha - senao a coluna do CSV desanda.</summary>
    private static string Limpar(string s)
        => (s ?? "").Replace(';', ',').Replace('\r', ' ').Replace('\n', ' ').Trim();
}
