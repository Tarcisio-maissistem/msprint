using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace MSPrintAgent;

/// <summary>
/// Reduz o conteúdo do cupom para uma fração da largura (escala %), centralizado, mantendo
/// o MESMO tamanho de página. Assim sobra margem dos dois lados e a térmica (que não imprime
/// até a borda física) para de cortar o último dígito da direita. O conteúdo é redesenhado
/// como forma vetorial (XPdfForm) — não rasteriza, texto continua nítido.
/// </summary>
public static class EscaladorPdf
{
    /// <summary>
    /// Gera um novo PDF em <paramref name="destino"/> com o conteúdo de <paramref name="origem"/>
    /// escalado. Se algo der errado, devolve false e o chamador imprime o PDF original.
    /// </summary>
    public static bool TentarEscalar(string origem, string destino, int escalaPercent)
    {
        try
        {
            var s = Math.Clamp(escalaPercent, 50, 100) / 100.0;

            // XPdfForm = cada página do PDF de origem como uma "estampa" vetorial reutilizável
            using var form = XPdfForm.FromFile(origem);
            using var saida = new PdfDocument();

            for (int i = 0; i < form.PageCount; i++)
            {
                form.PageNumber = i + 1; // 1-based

                var pg = saida.AddPage();
                pg.Width  = form.PointWidth;   // mantém o tamanho original da página
                pg.Height = form.PointHeight;

                using var gfx = XGraphics.FromPdfPage(pg);

                double w = form.PointWidth  * s;      // conteúdo encolhido
                double h = form.PointHeight * s;
                double x = (form.PointWidth  - w) / 2; // centraliza -> margem igual nos 2 lados
                double y = (form.PointHeight - h) / 2;

                gfx.DrawImage(form, x, y, w, h);
            }

            saida.Save(destino);
            return File.Exists(destino) && new FileInfo(destino).Length > 0;
        }
        catch
        {
            // PDF exótico do emissor que o PdfSharp não digere: não quebra a impressão,
            // apenas cai no original (com o corte antigo) — melhor imprimir do que falhar.
            return false;
        }
    }
}
