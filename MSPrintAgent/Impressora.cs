using System.Drawing.Printing;
using Microsoft.Extensions.Logging;
using PDFtoPrinter;

namespace MSPrintAgent;

/// <summary>
/// Imprime o PDF do cupom na impressora configurada (ou na padrão do Windows se em branco).
/// Regra de ouro (defesa F6): só devolve sucesso se a impressão REALMENTE foi aceita pelo spool.
/// Papel acabou / impressora offline => devolve falha => o servidor reenvia. Nunca "some em silêncio".
/// </summary>
public sealed class Impressora
{
    private readonly AgentConfig _cfg;
    private readonly ILogger? _log;
    private readonly PDFtoPrinterPrinter _printer = new();
    // 2 min cobre fila/USB da térmica — passado ao Print (API do PDFtoPrinter 1.5.6)
    private static readonly TimeSpan TimeoutImpressao = TimeSpan.FromMinutes(2);

    public Impressora(AgentConfig cfg, ILogger? log = null) { _cfg = cfg; _log = log; }

    /// <summary>Nome efetivo: o configurado, ou a impressora padrão do Windows quando em branco.</summary>
    public string NomeEfetivo()
        => string.IsNullOrWhiteSpace(_cfg.Impressora) ? ImpressoraPadrao() : _cfg.Impressora;

    private static string ImpressoraPadrao()
    {
        using var doc = new PrintDocument();
        return doc.PrinterSettings.PrinterName;
    }

    /// <summary>true = a lista de impressoras do Windows contém a configurada (ou o campo está vazio).</summary>
    public bool ImpressoraExiste()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Impressora)) return true; // usa a padrão
        foreach (string nome in PrinterSettings.InstalledPrinters)
            if (string.Equals(nome, _cfg.Impressora, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Grava o PDF em arquivo temporário e imprime. Devolve (sucesso, motivo).
    /// Falha = impressora inexistente, offline, sem papel, ou erro no spool.
    /// </summary>
    public async Task<(bool ok, string motivo)> ImprimirAsync(byte[] pdf, string cupomId, CancellationToken ct)
    {
        if (!ImpressoraExiste())
            return (false, $"impressora '{_cfg.Impressora}' não encontrada no Windows");

        var tmp = Path.Combine(Path.GetTempPath(), $"msprint_{cupomId}.pdf");
        var tmpEscala = Path.Combine(Path.GetTempPath(), $"msprint_{cupomId}_s.pdf");
        try
        {
            await File.WriteAllBytesAsync(tmp, pdf, ct);

            // Encaixe na área imprimível: reduz o conteúdo (escala %) centralizado, criando
            // margem dos dois lados -> a térmica não corta o último dígito da direita.
            // Se a escala falhar por qualquer motivo, imprime o PDF original (não trava).
            var alvoImpressao = tmp;
            if (_cfg.Escala < 100)
            {
                if (EscaladorPdf.TentarEscalar(tmp, tmpEscala, _cfg.Escala))
                {
                    alvoImpressao = tmpEscala;
                    _log?.LogInformation("Escala {Pct}% aplicada (encaixe na área imprimível).", _cfg.Escala);
                }
                else
                    _log?.LogWarning("Falha ao escalar {Id}; imprimindo original (pode cortar à direita).", cupomId);
            }

            var alvo = NomeEfetivo();
            // PDFtoPrinter usa o PDFium embutido — não depende de Acrobat/leitor instalado no terminal
            await _printer.Print(new PrintingOptions(alvo, alvoImpressao), TimeoutImpressao);

            return (true, "");
        }
        catch (OperationCanceledException)
        {
            return (false, "cancelado (serviço encerrando)");
        }
        catch (Exception ex)
        {
            // qualquer erro de spool/driver/papel cai aqui -> vira FALHA -> reenvio pelo servidor
            return (false, $"erro ao imprimir: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* limpeza best-effort */ }
            try { if (File.Exists(tmpEscala)) File.Delete(tmpEscala); } catch { }
        }
    }
}
