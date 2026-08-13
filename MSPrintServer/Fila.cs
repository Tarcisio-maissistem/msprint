namespace MSPrintServer;

/// <summary>
/// Fila em disco, uma subpasta por terminal (trinca). É a transação: um arquivo
/// movido para a pasta do terminal está "na fila daquele terminal".
/// Sem banco (decisão de simplicidade). Sobrevive a reboot (defesa F5).
/// </summary>
public sealed class Fila
{
    private readonly ServidorConfig _cfg;

    public Fila(ServidorConfig cfg) => _cfg = cfg;

    // A trinca vira nome de pasta seguro (troca os separadores por _)
    private string PastaDoTerminal(string trinca)
    {
        var nome = trinca.Replace('|', '_');
        var dir = Path.Combine(_cfg.PastaFila, nome);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Enfileira o PDF para o terminal da trinca. Devolve o id do item (nome do arquivo).</summary>
    public string Enfileirar(string trinca, string pdfOrigem)
    {
        var destinoDir = PastaDoTerminal(trinca);
        var nome = Path.GetFileName(pdfOrigem);
        var destino = Path.Combine(destinoDir, nome);

        // Se já existe (reprocessamento), não duplica
        if (!File.Exists(destino))
            File.Move(pdfOrigem, destino);
        else
            File.Delete(pdfOrigem);

        return nome;
    }

    /// <summary>Lista os cupons pendentes de um terminal, em ordem de chegada (mais antigo primeiro).</summary>
    public IReadOnlyList<FileInfo> Pendentes(string trinca)
    {
        var dir = PastaDoTerminal(trinca);
        return new DirectoryInfo(dir)
            .GetFiles("*.pdf")
            .OrderBy(f => f.CreationTimeUtc)   // ordem de emissão
            .ToList();
    }

    /// <summary>Confirmado (OK do terminal): move da fila para o arquivo histórico.</summary>
    public void Confirmar(string trinca, string id)
    {
        var origem = Path.Combine(PastaDoTerminal(trinca), id);
        if (!File.Exists(origem)) return;
        var destinoDir = Path.Combine(_cfg.PastaArquivo, trinca.Replace('|', '_'));
        Directory.CreateDirectory(destinoDir);
        var destino = Path.Combine(destinoDir, id);
        if (File.Exists(destino)) File.Delete(destino);
        File.Move(origem, destino);
    }

    /// <summary>Quantos cupons esperando para um terminal.</summary>
    public int Contar(string trinca)
        => new DirectoryInfo(PastaDoTerminal(trinca)).GetFiles("*.pdf").Length;

    /// <summary>Total pendente em todas as filas (para o status.json).</summary>
    public int ContarTudo()
    {
        if (!Directory.Exists(_cfg.PastaFila)) return 0;
        return Directory.GetDirectories(_cfg.PastaFila)
            .Sum(d => Directory.GetFiles(d, "*.pdf").Length);
    }

    /// <summary>Move um arquivo sem chave válida para Rejeitados (defesa F7 — não trava a fila).</summary>
    public void Rejeitar(string pdfOrigem, string motivo)
    {
        Directory.CreateDirectory(_cfg.PastaRejeitados);
        var destino = Path.Combine(_cfg.PastaRejeitados, Path.GetFileName(pdfOrigem));
        try { if (File.Exists(destino)) File.Delete(destino); File.Move(pdfOrigem, destino); } catch { /* best effort */ }
        // registra o motivo ao lado
        try { File.WriteAllText(destino + ".motivo.txt", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {motivo}"); } catch { }
    }
}
