using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace MSPrintAgent;

/// <summary>
/// Motor de impressão v2 (1.5.2, 18/08/2026): PDF -> imagem (PDFium embutido, via PDFtoImage) -> GDI
/// (PrintDocument) direto no driver da térmica. Tudo dentro do processo: NENHUM exe externo,
/// NENHUMA caixa de diálogo.
///
/// Por que trocou: o motor antigo (PDFtoPrinter_m.exe, extraído no %TEMP%) num Windows 10 "lite"
/// (Divino Sabor, 18/08) abria um aviso "PDF corrupted?" e ficava esperando clique. Nenhuma
/// exceção chegava ao agente, que respondia "impresso" com a fila zerada — o cupom sumia.
/// Aqui qualquer problema (PDF ilegível, driver recusou, spooler negou) vira EXCEÇÃO -> FALHA
/// -> o servidor reenvia. Nunca "some em silêncio" (defesa F6).
///
/// A escala (%) — encaixe na área imprimível para a térmica não cortar o último dígito — agora é
/// aplicada no desenho (largura reduzida, centralizada), sem gerar PDF intermediário.
/// </summary>
public static class MotorImpressao
{
    // Resolução de render: a da impressora quando o driver informa (203/300 dpi nas térmicas);
    // fora dessa faixa usa 203, o padrão das térmicas de 80mm.
    private const int DpiPadrao = 203, DpiMin = 150, DpiMax = 600;

    /// <summary>
    /// Imprime todas as páginas do PDF em <paramref name="impressora"/>. Devolve o nº de páginas
    /// enviadas ao spooler. LANÇA exceção em qualquer falha (chamador transforma em FALHA).
    /// </summary>
    public static int Imprimir(byte[] pdf, string impressora, int escalaPercent, ILogger? log = null)
    {
        if (pdf is null || pdf.Length == 0) throw new InvalidOperationException("PDF vazio");

        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = impressora;
        if (!doc.PrinterSettings.IsValid)
            throw new InvalidOperationException($"impressora '{impressora}' inválida para o Windows");

        // Sem janela de progresso/diálogo: o agente roda sem UI e nada pode ficar esperando clique.
        doc.PrintController = new StandardPrintController();
        doc.DocumentName = "MSPrint cupom";
        doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
        doc.OriginAtMargins = false;

        int dpi = doc.PrinterSettings.DefaultPageSettings.PrinterResolution.X;
        if (dpi < DpiMin || dpi > DpiMax) dpi = DpiPadrao;

        // Renderiza TODAS as páginas antes de abrir o job: se o PDF for ilegível, falha aqui,
        // sem deixar job pela metade no spooler.
        var paginas = Renderizar(pdf, dpi);
        if (paginas.Count == 0) throw new InvalidOperationException("PDF sem páginas");

        try
        {
            // Papel do tamanho da página do PDF (a térmica aceita altura variável). Se o driver
            // não aceitar o tamanho custom, ele cai no papel padrão dele e o desenho pagina.
            var (wPt, hPt) = TamanhoPontos(paginas[0], dpi);
            try
            {
                var custom = new PaperSize("MSPrint " + Math.Round(wPt / 72.0 * 25.4) + "mm",
                                           (int)Math.Round(wPt / 72.0 * 100), (int)Math.Round(hPt / 72.0 * 100));
                doc.DefaultPageSettings.PaperSize = custom;
            }
            catch (Exception ex) { log?.LogDebug("Papel custom recusado ({Msg}); usando o padrão do driver.", ex.Message); }

            double s = Math.Clamp(escalaPercent, 50, 100) / 100.0;
            int idx = 0;           // página do PDF em curso
            float yOffset = 0;     // quanto da página já foi impresso (paginação de página alta)
            int enviadas = 0;

            doc.PrintPage += (_, e) =>
            {
                var g = e.Graphics!;
                g.PageUnit = GraphicsUnit.Pixel;   // desenha em pixels do dispositivo (dpi da impressora)
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;

                var img = paginas[idx];
                // Área ÚTIL (imprimível) em pixels do dispositivo. Com OriginAtMargins=false o (0,0)
                // do Graphics já é o canto da área imprimível — por isso PrintableArea, não PageBounds.
                var util = e.PageSettings.PrintableArea;
                if (util.Width <= 0 || util.Height <= 0) util = new RectangleF(0, 0, e.PageBounds.Width, e.PageBounds.Height);
                float areaW = util.Width  / 100f * g.DpiX;
                float areaH = util.Height / 100f * g.DpiY;

                // Encaixe: largura da imagem -> largura da área * escala; centralizado
                float fator = areaW * (float)s / img.Width;
                float destW = img.Width  * fator;
                float destH = img.Height * fator;
                float x = (areaW - destW) / 2f;

                // Recorte vertical: se a página do PDF é mais alta que o papel, continua na próxima folha
                float restante = destH - yOffset;
                float alturaNestaFolha = Math.Min(restante, areaH);
                var srcY = yOffset / fator;
                var srcH = alturaNestaFolha / fator;
                g.DrawImage(img,
                    new RectangleF(x, 0, destW, alturaNestaFolha),
                    new RectangleF(0, srcY, img.Width, srcH),
                    GraphicsUnit.Pixel);
                enviadas++;

                if (restante > areaH + 1)
                {
                    yOffset += areaH;               // mesma página do PDF, próxima folha
                    e.HasMorePages = true;
                    return;
                }
                yOffset = 0;
                idx++;
                e.HasMorePages = idx < paginas.Count;
            };

            doc.Print();   // qualquer recusa do driver/spooler lança aqui -> FALHA
            return enviadas;
        }
        finally
        {
            foreach (var p in paginas) p.Dispose();
        }
    }

    /// <summary>Tamanho da página em pontos (1/72") a partir da imagem renderizada em <paramref name="dpi"/>.</summary>
    private static (double w, double h) TamanhoPontos(Bitmap img, int dpi)
        => (img.Width * 72.0 / dpi, img.Height * 72.0 / dpi);

    /// <summary>
    /// PDF -> lista de bitmaps (uma por página), fundo BRANCO opaco (térmica pinta transparente de preto).
    /// PDFium é o motor do Chrome — lê o PDF do FastReport/emissor sem depender de leitor instalado.
    /// (Docnet foi testado antes e descartado em 18/08: aplicava a escala 2x e cortava o cupom.)
    /// </summary>
    public static List<Bitmap> Renderizar(byte[] pdf, int dpi)
    {
        var lista = new List<Bitmap>();
        var opcoes = new PDFtoImage.RenderOptions(Dpi: dpi, BackgroundColor: SKColors.White, WithAnnotations: false, WithFormFill: false);
        int n = PDFtoImage.Conversion.GetPageCount(pdf);
        for (int i = 0; i < n; i++)
        {
            using SKBitmap sk = PDFtoImage.Conversion.ToImage(pdf, page: i, options: opcoes);
            // Skia -> System.Drawing via PNG em memória (sem depender de layout de pixels)
            using var png = sk.Encode(SKEncodedImageFormat.Png, 100);
            using var ms = new MemoryStream(png.ToArray());
            using var tmp = new Bitmap(ms);
            var final = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format24bppRgb);
            final.SetResolution(dpi, dpi);
            using (var g = Graphics.FromImage(final))
            {
                g.Clear(Color.White);           // fundo opaco garantido
                // Retângulo EXPLÍCITO: DrawImageUnscaled respeita o DPI da origem (72/96) contra o
                // do destino (203) e ampliava o cupom ~2,8x — saía cortado (bug pego no teste 18/08).
                g.DrawImage(tmp, new Rectangle(0, 0, tmp.Width, tmp.Height));
            }
            lista.Add(final);
        }
        return lista;
    }
}
