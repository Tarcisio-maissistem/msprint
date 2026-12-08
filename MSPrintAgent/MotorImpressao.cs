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
/// v1.6.0 (16/09/2026) — CORTE NA DIREITA (Frango Assado, Epson TM-T88V):
/// o PDF do emissor tem 79 mm de largura, mas a cabeça das térmicas de 80 mm só imprime ~72 mm.
/// A 1.5.2 criava um papel "custom" de 79 mm; o driver da Epson aceitava, passava a informar
/// área útil de 79 mm e a cabeça cortava os ~4 mm da direita (o valor do cupom). Agora:
///   1) o papel mantém a LARGURA do driver (só a altura acompanha o cupom);
///   2) a área útil tem teto de 72 mm (ou o valor calibrado no .ini: larguraUtil);
///   3) a margem branca lateral do PDF é aparada antes do encaixe (texto fica maior, não menor);
///   4) margens esquerda/direita/topo em mm vêm do .ini (tela "Ajustes de impressão").
///
/// v1.8.0 (11/11/2026) — CUPOM-IMAGEM PONTO A PONTO: o Emissor novo manda o cupom como imagem de
/// 576 pontos (a largura da cabeça de 80 mm a 203 dpi). Redimensionar essa imagem deixava a letra
/// fina cinza e o driver pontilhava: ilegível. Quando o PDF é uma imagem só e ela cabe na cabeça,
/// vai para o driver SEM redimensionar e em preto-e-branco puro (ver <see cref="CupomImagem"/>).
/// Nesse modo "escala" e "larguraUtil" não se aplicam; as margens continuam valendo. PDF com
/// texto, e imagem que não cabe (térmica de 180 dpi, bobina de 58 mm), seguem pelo caminho de antes.
/// </summary>
public static class MotorImpressao
{
    // Resolução de render: a da impressora quando o driver informa (180/203/300 dpi nas térmicas);
    // fora dessa faixa usa 203, o padrão das térmicas de 80mm.
    private const int DpiPadrao = 203, DpiMin = 150, DpiMax = 600;

    // Largura que a cabeça de uma térmica de 80 mm realmente imprime (576 pts a 203 dpi,
    // 512 pts a 180 dpi). Teto automático quando o técnico não calibrou "larguraUtil".
    public const double LarguraUtilPadraoMm = 72.0;

    // Pixel "com tinta" = mais escuro que isto (0..255). Serve só para achar a margem branca.
    private const byte LimiarTinta = 200;

    /// <summary>Geometria da impressão, em milímetros (vem do MSClient.ini).</summary>
    public sealed record Ajustes(int LarguraUtilMm, int MargemEsqMm, int MargemDirMm, int MargemTopoMm, int EscalaPercent,
                                 int Reforco = 0)   // v1.9.2: engrossa o traço fino do cupom-imagem (0 a 2)
    {
        public static Ajustes De(AgentConfig c) => new(c.LarguraUtil, c.MargemEsq, c.MargemDir, c.MargemTopo, c.Escala, c.Reforco);
    }

    /// <summary>
    /// Imprime todas as páginas do PDF em <paramref name="impressora"/>. Devolve o nº de folhas
    /// enviadas ao spooler. LANÇA exceção em qualquer falha (chamador transforma em FALHA).
    /// <paramref name="arquivoSaida"/> (opcional) imprime em arquivo — só para teste de geometria.
    /// </summary>
    public static int Imprimir(byte[] pdf, string impressora, Ajustes ajustes, ILogger? log = null, string? arquivoSaida = null,
                               double areaForcadaPx = 0)   // só para teste: finge a área que o driver informa
    {
        if (pdf is null || pdf.Length == 0) throw new InvalidOperationException("PDF vazio");
        int dpi = DpiDaImpressora(impressora);

        if (CupomImagem.Detectar(pdf, out int larguraImg, out int alturaImg))
        {
            double area = areaForcadaPx > 0 ? areaForcadaPx : AreaImprimivelPx(impressora, dpi);

            // v1.8.0: cupom que é uma imagem só -> ponto a ponto, se couber na cabeça desta impressora
            if (CupomImagem.Cabe(larguraImg, area))
            {
                var nativa = RenderizarNativo(pdf, larguraImg, alturaImg, dpi, ajustes.Reforco, cortarBrancos: true);
                return ImprimirNativo(nativa, dpi, impressora, ajustes, "MSPrint cupom", log, arquivoSaida, area);
            }

            // v1.9.3: não cabe (Epson do Frango Assado: o driver informa área menor que 576 pontos).
            // Reduz UMA vez aqui e manda preto-e-branco puro; antes caía no caminho antigo, onde o
            // driver recebia cinza e pontilhava -> letra fina falhada mesmo com o reforço.
            int alvo = CupomImagem.LarguraReduzida(larguraImg, area, ajustes.LarguraUtilMm / 25.4 * dpi);
            if (alvo > 0)
            {
                log?.LogInformation("Cupom-imagem {W} pontos nao cabe na area do driver ({Area:0} pontos, dpi={Dpi}): reduzindo para {Alvo}.",
                    larguraImg, area, dpi, alvo);
                // v1.9.4: limpa o pontilhado no tamanho ORIGINAL e só então reduz (ver RenderizarReduzido)
                var reduzida = RenderizarReduzido(pdf, larguraImg, alturaImg, alvo, dpi, ajustes.Reforco, log);
                return ImprimirNativo(reduzida, dpi, impressora, ajustes, "MSPrint cupom", log, arquivoSaida, area);
            }
        }

        // Renderiza TODAS as páginas antes de abrir o job: se o PDF for ilegível, falha aqui,
        // sem deixar job pela metade no spooler.
        var paginas = Renderizar(pdf, dpi);
        if (paginas.Count == 0) throw new InvalidOperationException("PDF sem páginas");
        return ImprimirImagens(paginas, dpi, impressora, ajustes, "MSPrint cupom", log, arquivoSaida);
    }

    /// <summary>
    /// Folha de CALIBRAÇÃO: moldura nas 4 bordas + régua em mm + valor alinhado à direita.
    /// Passa pelo MESMO caminho do cupom — se a moldura da direita e o "R$ 9.999,99" saem
    /// inteiros no papel, o cupom real também sai sem corte.
    /// </summary>
    public static int ImprimirTeste(string impressora, Ajustes ajustes, string? titulo = null, string? arquivoSaida = null)
    {
        int dpi = DpiDaImpressora(impressora);
        var img = FolhaDeTeste(dpi, titulo ?? "TESTE DE MARGENS - MSPrint " + Versao.Atual, ajustes);
        return ImprimirImagens(new List<Bitmap> { img }, dpi, impressora, ajustes, "MSPrint teste", null, arquivoSaida);
    }

    /// <summary>DPI que o driver informa (ou 203 se vier absurdo).</summary>
    private static int DpiDaImpressora(string impressora)
    {
        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = impressora;
        if (!doc.PrinterSettings.IsValid)
            throw new InvalidOperationException($"impressora '{impressora}' inválida para o Windows");
        int dpi = doc.PrinterSettings.DefaultPageSettings.PrinterResolution.X;
        return dpi is < DpiMin or > DpiMax ? DpiPadrao : dpi;
    }

    /// <summary>
    /// v1.9.3: "; dpi=203; area=576" para o resumo da impressora (log e status.json do servidor).
    /// Nunca lança: driver que não responde devolve vazio.
    /// </summary>
    public static string GeometriaResumo(string impressora)
    {
        try
        {
            int dpi = DpiDaImpressora(impressora);
            return $"; dpi={dpi}; area={AreaImprimivelPx(impressora, dpi):0}";
        }
        catch { return ""; }
    }

    /// <summary>Largura que o driver diz conseguir imprimir, em pontos do dispositivo.</summary>
    private static double AreaImprimivelPx(string impressora, int dpi)
    {
        using var doc = new PrintDocument();
        doc.PrinterSettings.PrinterName = impressora;
        if (!doc.PrinterSettings.IsValid) return 0;
        var ps = doc.PrinterSettings.DefaultPageSettings;
        float centesimos = ps.PrintableArea.Width > 0 ? ps.PrintableArea.Width : ps.PaperSize.Width;
        return centesimos / 100.0 * dpi;
    }

    /// <summary>
    /// v1.8.0: PDF-imagem -> bitmap do TAMANHO EXATO da imagem original (1 ponto do emissor = 1 pixel),
    /// já em preto-e-branco puro. Nada de cinza chega ao driver, então ele não tem o que pontilhar.
    /// </summary>
    private static Bitmap RenderizarNativo(byte[] pdf, int largura, int altura, int dpi, int reforco = 0,
                                           byte limiar = CupomImagem.LimiarPreto, bool cortarBrancos = false)
    {
        var opcoes = new PDFtoImage.RenderOptions(Width: largura, Height: altura, BackgroundColor: SKColors.White,
                                                  WithAnnotations: false, WithFormFill: false);
        using SKBitmap sk = PDFtoImage.Conversion.ToImage(pdf, page: 0, options: opcoes);
        using var png = sk.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(png.ToArray());
        using var tmp = new Bitmap(ms);
        var final = Opaca(tmp, dpi);

        byte[] buf = Array.Empty<byte>(); int w = final.Width, h = final.Height, stride = 0;
        Processar(final, (b, _, _, st) => { buf = (byte[])b.Clone(); stride = st; });
        CupomImagem.PretoEBranco(buf, w, h, stride, limiar);
        // v1.9.6: economia de papel — encurta os vãos em branco (antes do reforço: não muda a letra)
        // v1.9.7: título da faixa ("CÓDIGO DESCRIÇÃO ... VALOR") numa linha só, fundo cinza mantido
        if (cortarBrancos) buf = CupomImagem.JuntarTitulosMantendoFundo(buf, w, ref h, stride, out _);
        if (cortarBrancos) buf = CupomImagem.CortarBrancos(buf, w, ref h, stride);
        // v1.9.2: traço de 1 ponto vira 2 (térmica fraca não marca ponto sozinho)
        CupomImagem.Reforcar(buf, w, h, stride, Math.Clamp(reforco, 0, CupomImagem.ReforcoMax));
        if (h != final.Height)
        {
            final.Dispose();
            final = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            final.SetResolution(dpi, dpi);
        }
        Processar(final, (b, _, _, _) => Buffer.BlockCopy(buf, 0, b, 0, Math.Min(buf.Length, b.Length)));
        return final;
    }

    /// <summary>
    /// v1.9.4/1.9.5: cupom-imagem que não cabe na área do driver. Ordem que evita mancha:
    /// 1) renderiza no tamanho ORIGINAL em preto-e-branco; 2) apaga o pontilhado das faixas cinza
    /// (reduzido, vira mancha sobre o título) e põe o título da faixa numa linha só; 3) reduz com
    /// média de pixels — MENOS o QR Code, que vai no tamanho original (reduzido não lê);
    /// 4) volta a preto-e-branco puro e aplica o reforço. O driver recebe a imagem pronta, sem cinza.
    /// </summary>
    private static Bitmap RenderizarReduzido(byte[] pdf, int largura, int altura, int larguraAlvo, int dpi, int reforco, ILogger? log)
    {
        // 1 e 2) no tamanho original
        byte[] buf; int stride;
        using (var cheia = RenderizarNativo(pdf, largura, altura, dpi))           // P&B, sem reforço
        {
            var d = cheia.LockBits(new Rectangle(0, 0, largura, altura), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                stride = Math.Abs(d.Stride);
                buf = new byte[stride * altura];
                System.Runtime.InteropServices.Marshal.Copy(d.Scan0, buf, 0, buf.Length);
            }
            finally { cheia.UnlockBits(d); }
        }
        CupomImagem.LimparPontilhado(buf, largura, altura, stride, out var faixas);
        buf = CupomImagem.JuntarLinhasDasFaixas(buf, largura, ref altura, stride, faixas, out int juntadas);
        buf = CupomImagem.CortarBrancos(buf, largura, ref altura, stride);          // v1.9.6: economia de papel
        bool temQr = CupomImagem.AcharQr(buf, largura, altura, stride, out var qr);
        int qrW = qr.X1 - qr.X0 + 1, qrH = qr.Y1 - qr.Y0 + 1;
        if (temQr && qrW > larguraAlvo) temQr = false;                              // nem o QR cabe: reduz tudo

        using var limpa = new Bitmap(largura, altura, PixelFormat.Format24bppRgb);
        limpa.SetResolution(dpi, dpi);
        Processar(limpa, (b, w, h, st) => Buffer.BlockCopy(buf, 0, b, 0, Math.Min(buf.Length, b.Length)));

        // 3) reduz: parte de cima e parte de baixo do QR; o QR entra entre as duas, sem reduzir
        double escala = (double)larguraAlvo / largura;
        int cimaSrc = temQr ? qr.Y0 : altura, baixoSrc = temQr ? altura - qr.Y1 - 1 : 0;
        int cima = Math.Max(1, (int)Math.Round(cimaSrc * escala)), baixo = (int)Math.Round(baixoSrc * escala);
        var final = new Bitmap(larguraAlvo, cima + (temQr ? qrH : 0) + baixo, PixelFormat.Format24bppRgb);
        final.SetResolution(dpi, dpi);
        using (var g = Graphics.FromImage(final))
        using (var attr = new ImageAttributes())
        {
            g.Clear(Color.White);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            attr.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);     // borda sem moldura cinza
            g.DrawImage(limpa, new Rectangle(0, 0, larguraAlvo, cima), 0, 0, largura, cimaSrc, GraphicsUnit.Pixel, attr);
            if (baixo > 0)
                g.DrawImage(limpa, new Rectangle(0, cima + qrH, larguraAlvo, baixo), 0, qr.Y1 + 1, largura, baixoSrc, GraphicsUnit.Pixel, attr);
        }

        // 4) P&B puro + reforço; por último cola o QR ponto a ponto, centrado onde estava
        int qrX = temQr ? Math.Clamp((int)Math.Round((qr.X0 + qr.X1 + 1) / 2.0 * escala) - qrW / 2, 0, larguraAlvo - qrW) : 0;
        Processar(final, (b, w, h, st) =>
        {
            CupomImagem.PretoEBranco(b, w, h, st, CupomImagem.LimiarPretoReduzido);
            CupomImagem.Reforcar(b, w, h, st, Math.Clamp(reforco, 0, CupomImagem.ReforcoMax));
            if (!temQr) return;
            for (int y = 0; y < qrH; y++)
            {
                Array.Fill(b, (byte)255, (cima + y) * st, w * 3);                   // limpa a linha (respingo da redução)
                Buffer.BlockCopy(buf, (qr.Y0 + y) * stride + qr.X0 * 3, b, (cima + y) * st + qrX * 3, qrW * 3);
            }
        });
        log?.LogInformation("Cupom reduzido {W}->{Alvo} pontos: {Faixas} faixa(s) limpa(s), {Juntadas} titulo(s) em uma linha, QR {Qr}.",
            largura, larguraAlvo, faixas.Count, juntadas, temQr ? $"{qrW}x{qrH} no tamanho original" : "reduzido junto");
        return final;
    }

    /// <summary>Roda <paramref name="acao"/> sobre os pixels (24 bits, B G R) do bitmap, no lugar.</summary>
    private static void Processar(Bitmap bmp, Action<byte[], int, int, int> acao)
    {
        var dados = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
        try
        {
            int stride = Math.Abs(dados.Stride);
            var buf = new byte[stride * bmp.Height];
            System.Runtime.InteropServices.Marshal.Copy(dados.Scan0, buf, 0, buf.Length);
            acao(buf, bmp.Width, bmp.Height, stride);
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, dados.Scan0, buf.Length);
        }
        finally { bmp.UnlockBits(dados); }
    }

    /// <summary>
    /// v1.8.0: manda o cupom-imagem para o driver SEM redimensionar (origem e destino com o mesmo
    /// número de pixels). Centraliza na área imprimível; papel na largura do driver e altura do cupom.
    /// Descarta a imagem no fim.
    /// </summary>
    private static int ImprimirNativo(Bitmap img, int dpi, string impressora, Ajustes aj,
                                      string nomeJob, ILogger? log, string? arquivoSaida, double areaPx = 0)
    {
        try
        {
            using var doc = new PrintDocument();
            doc.PrinterSettings.PrinterName = impressora;
            if (!doc.PrinterSettings.IsValid)
                throw new InvalidOperationException($"impressora '{impressora}' inválida para o Windows");
            if (!string.IsNullOrWhiteSpace(arquivoSaida))
            {
                doc.PrinterSettings.PrintToFile = true;
                doc.PrinterSettings.PrintFileName = arquivoSaida;
            }
            doc.PrintController = new StandardPrintController();
            doc.DocumentName = nomeJob;
            doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            doc.OriginAtMargins = false;

            var papelDriver = doc.PrinterSettings.DefaultPageSettings.PaperSize;
            try
            {
                int alturaCentesimos = (int)Math.Ceiling(((double)img.Height / dpi + aj.MargemTopoMm / 25.4) * 100) + 20; // +5 mm p/ o corte
                if (papelDriver.Width > 0)
                    doc.DefaultPageSettings.PaperSize = new PaperSize("MSPrint rolo", papelDriver.Width, alturaCentesimos);
            }
            catch (Exception ex) { log?.LogDebug("Altura custom recusada ({Msg}); usando o papel do driver.", ex.Message); }

            int yOrigem = 0;       // quantas linhas da imagem já foram impressas
            int enviadas = 0;

            doc.PrintPage += (_, e) =>
            {
                var g = e.Graphics!;
                g.PageUnit = GraphicsUnit.Pixel;
                // vizinho mais próximo + meio pixel: com origem e destino do mesmo tamanho, cada
                // pixel cai exatamente em um ponto da cabeça (nenhuma mistura, nenhum cinza)
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;

                var util = e.PageSettings.PrintableArea;
                if (util.Width <= 0 || util.Height <= 0) util = new RectangleF(0, 0, e.PageBounds.Width, e.PageBounds.Height);
                float pxPorMm = g.DpiX / 25.4f;
                int areaW = (int)Math.Round(util.Width / 100f * g.DpiX);
                int areaH = (int)Math.Floor(util.Height / 100f * g.DpiY);

                // centraliza; a margem esquerda do .ini empurra só enquanto o cupom continuar cabendo
                int folga = Math.Max(areaW - img.Width, 0);
                int x = folga / 2;
                int esq = (int)Math.Round(aj.MargemEsqMm * pxPorMm);
                if (esq > 0) x = Math.Min(x + esq, folga);
                int topo = yOrigem == 0 ? (int)Math.Round(aj.MargemTopoMm * pxPorMm) : 0;

                int restante = img.Height - yOrigem;
                int nestaFolha = Math.Min(restante, Math.Max(areaH - topo, 1));
                g.DrawImage(img, new Rectangle(x, topo, img.Width, nestaFolha),
                            new Rectangle(0, yOrigem, img.Width, nestaFolha), GraphicsUnit.Pixel);
                enviadas++;

                yOrigem += nestaFolha;
                e.HasMorePages = yOrigem < img.Height;   // cupom mais alto que o papel continua na próxima folha
            };

            doc.Print();   // qualquer recusa do driver/spooler lança aqui -> FALHA
            log?.LogInformation("Cupom-imagem {W}x{H} pontos impresso ponto a ponto (dpi={Dpi}, papel do driver={Pw}, area={Area:0}, reforco={Rf}).",
                img.Width, img.Height, dpi, papelDriver.Width, areaPx, aj.Reforco);
            return enviadas;
        }
        finally { img.Dispose(); }
    }

    /// <summary>Manda as imagens para o driver com a geometria calibrada. Descarta as imagens no fim.</summary>
    private static int ImprimirImagens(List<Bitmap> paginas, int dpi, string impressora, Ajustes aj,
                                       string nomeJob, ILogger? log, string? arquivoSaida)
    {
        try
        {
            using var doc = new PrintDocument();
            doc.PrinterSettings.PrinterName = impressora;
            if (!doc.PrinterSettings.IsValid)
                throw new InvalidOperationException($"impressora '{impressora}' inválida para o Windows");

            // Teste de geometria sem gastar papel (ex.: Microsoft Print to PDF -> arquivo)
            if (!string.IsNullOrWhiteSpace(arquivoSaida))
            {
                doc.PrinterSettings.PrintToFile = true;
                doc.PrinterSettings.PrintFileName = arquivoSaida;
            }

            // Sem janela de progresso/diálogo: o agente roda sem UI e nada pode ficar esperando clique.
            doc.PrintController = new StandardPrintController();
            doc.DocumentName = nomeJob;
            doc.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
            doc.OriginAtMargins = false;

            // Apara a margem branca lateral de cada página (o PDF do emissor vem com ~1,6 mm de
            // branco na esquerda e ~1 mm na direita, além de ser mais largo que a cabeça).
            var recortes = paginas.Select(RecorteLateral).ToList();

            // PAPEL: mantém a LARGURA do driver (ele sabe o rolo que tem) e só ajusta a ALTURA
            // ao cupom. Forçar a largura do PDF (79 mm) era o que fazia a Epson cortar a direita.
            var papelDriver = doc.PrinterSettings.DefaultPageSettings.PaperSize;
            try
            {
                double larguraUtilPx = LarguraUtilMm(aj, papelDriver.Width / 100.0 * 25.4) / 25.4 * dpi;
                double alturaPx = 0;
                for (int i = 0; i < paginas.Count; i++)
                    alturaPx += paginas[i].Height * Fator(recortes[i].Width, larguraUtilPx, aj, dpi);
                int alturaCentesimos = (int)Math.Ceiling((alturaPx / dpi + aj.MargemTopoMm / 25.4) * 100) + 20; // +5 mm de sobra p/ o corte
                // papel do tamanho do cupom (como na 1.5.2: não desperdiça rolo), só que na largura do driver
                if (papelDriver.Width > 0)
                    doc.DefaultPageSettings.PaperSize = new PaperSize("MSPrint rolo", papelDriver.Width, alturaCentesimos);
            }
            catch (Exception ex) { log?.LogDebug("Altura custom recusada ({Msg}); usando o papel do driver.", ex.Message); }

            int idx = 0;           // página do PDF em curso
            float yOffset = 0;     // quanto (em px do destino) da página já foi impresso
            int enviadas = 0;

            doc.PrintPage += (_, e) =>
            {
                var g = e.Graphics!;
                g.PageUnit = GraphicsUnit.Pixel;   // desenha em pixels do dispositivo (dpi da impressora)
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;

                // Área imprimível informada pelo driver, em px do dispositivo. Com OriginAtMargins=false
                // o (0,0) do Graphics já é o canto da área imprimível.
                var util = e.PageSettings.PrintableArea;
                if (util.Width <= 0 || util.Height <= 0) util = new RectangleF(0, 0, e.PageBounds.Width, e.PageBounds.Height);
                float pxPorMm = g.DpiX / 25.4f;
                float areaW = (float)(LarguraUtilMm(aj, util.Width / 100.0 * 25.4) * pxPorMm); // com teto de 72 mm
                float areaH = util.Height / 100f * g.DpiY;

                var img = paginas[idx];
                var rec = recortes[idx];

                // Encaixe: largura útil - margens, vezes a escala; centralizado no espaço que sobrou
                float esq = aj.MargemEsqMm * pxPorMm, dir = aj.MargemDirMm * pxPorMm;
                float topo = (idx == 0 && yOffset == 0) ? aj.MargemTopoMm * pxPorMm : 0;
                float caixaW = Math.Max(areaW - esq - dir, 10 * pxPorMm);          // nunca menor que 10 mm
                float destW = caixaW * Math.Clamp(aj.EscalaPercent, 50, 100) / 100f;
                float fator = destW / rec.Width;
                float destH = img.Height * fator;
                float x = esq + (caixaW - destW) / 2f;

                // Recorte vertical: se a página do PDF é mais alta que o papel, continua na próxima folha
                float restante = destH - yOffset;
                float alturaNestaFolha = Math.Min(restante, areaH - topo);
                // TileFlipXY: sem isso o bicúbico "desbota" a última coluna/linha da imagem contra o
                // vazio de fora e a térmica apaga traço fino na borda (a moldura da direita sumia no teste).
                using (var attr = new ImageAttributes())
                {
                    attr.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                    var destino = Rectangle.Round(new RectangleF(x, topo, destW, alturaNestaFolha));
                    g.DrawImage(img, destino, rec.X, yOffset / fator, rec.Width, alturaNestaFolha / fator, GraphicsUnit.Pixel, attr);
                }
                enviadas++;

                if (restante > alturaNestaFolha + 1)
                {
                    yOffset += alturaNestaFolha;    // mesma página do PDF, próxima folha
                    e.HasMorePages = true;
                    return;
                }
                yOffset = 0;
                idx++;
                e.HasMorePages = idx < paginas.Count;
            };

            doc.Print();   // qualquer recusa do driver/spooler lança aqui -> FALHA
            log?.LogDebug("Geometria: dpi={Dpi} papelDriver={W}x{H} larguraUtil={Lu}mm margens E{E}/D{D}/T{T}mm escala={Es}%",
                dpi, papelDriver.Width, papelDriver.Height, aj.LarguraUtilMm, aj.MargemEsqMm, aj.MargemDirMm, aj.MargemTopoMm, aj.EscalaPercent);
            return enviadas;
        }
        finally
        {
            foreach (var p in paginas) p.Dispose();
        }
    }

    /// <summary>
    /// Largura útil em mm: a calibrada no .ini (larguraUtil &gt; 0) vence; senão a do driver com
    /// teto de 72 mm — drivers de 80 mm costumam informar mais do que a cabeça imprime.
    /// </summary>
    public static double LarguraUtilMm(Ajustes aj, double larguraDriverMm)
    {
        if (aj.LarguraUtilMm > 0) return aj.LarguraUtilMm;
        if (larguraDriverMm <= 0) return LarguraUtilPadraoMm;
        return Math.Min(larguraDriverMm, LarguraUtilPadraoMm);
    }

    /// <summary>Fator de escala imagem->destino (usado para estimar a altura do papel).</summary>
    private static double Fator(int larguraRecorte, double larguraUtilPx, Ajustes aj, int dpi)
    {
        double pxPorMm = dpi / 25.4;
        double caixa = Math.Max(larguraUtilPx - (aj.MargemEsqMm + aj.MargemDirMm) * pxPorMm, 10 * pxPorMm);
        return caixa * Math.Clamp(aj.EscalaPercent, 50, 100) / 100.0 / Math.Max(larguraRecorte, 1);
    }

    /// <summary>
    /// Faixa horizontal que tem conteúdo (sem as colunas totalmente brancas das laterais).
    /// Página em branco devolve a imagem inteira.
    /// </summary>
    public static Rectangle RecorteLateral(Bitmap img)
    {
        var dados = img.LockBits(new Rectangle(0, 0, img.Width, img.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int w = img.Width, h = img.Height, stride = Math.Abs(dados.Stride);
            var linha = new byte[stride];
            int min = w, max = -1;
            for (int y = 0; y < h; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(dados.Scan0 + y * dados.Stride, linha, 0, stride);
                for (int x = 0; x < w; x++)
                {
                    int i = x * 3;
                    // B, G, R: qualquer canal escuro = tinta
                    if (linha[i] < LimiarTinta || linha[i + 1] < LimiarTinta || linha[i + 2] < LimiarTinta)
                    {
                        if (x < min) min = x;
                        if (x > max) max = x;
                    }
                }
            }
            if (max < min) return new Rectangle(0, 0, w, h);          // página branca
            // folga de ~0,5 mm de cada lado: a tinta não fica colada na borda do recorte
            int folga = Math.Max(2, (int)(img.HorizontalResolution * 0.5 / 25.4));
            min = Math.Max(0, min - folga); max = Math.Min(w - 1, max + folga);
            return new Rectangle(min, 0, max - min + 1, h);
        }
        finally { img.UnlockBits(dados); }
    }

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
            lista.Add(Opaca(tmp, dpi));
        }
        return lista;
    }

    /// <summary>Copia para 24 bits com fundo branco garantido.</summary>
    private static Bitmap Opaca(Bitmap origem, int dpi)
    {
        var final = new Bitmap(origem.Width, origem.Height, PixelFormat.Format24bppRgb);
        final.SetResolution(dpi, dpi);
        using var g = Graphics.FromImage(final);
        g.Clear(Color.White);           // fundo opaco garantido
        // Retângulo EXPLÍCITO: DrawImageUnscaled respeita o DPI da origem (72/96) contra o
        // do destino (203) e ampliava o cupom ~2,8x — saía cortado (bug pego no teste 18/08).
        g.DrawImage(origem, new Rectangle(0, 0, origem.Width, origem.Height));
        return final;
    }

    /// <summary>
    /// Desenha a folha de calibração do tamanho de um cupom de 80 mm: moldura colada nas bordas,
    /// régua de 10 em 10 mm e textos encostados na esquerda e na direita.
    /// </summary>
    private static Bitmap FolhaDeTeste(int dpi, string titulo, Ajustes aj)
    {
        double pxMm = dpi / 25.4;
        int w = (int)Math.Round(79 * pxMm), h = (int)Math.Round(70 * pxMm);   // mesma largura do PDF do emissor
        var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        bmp.SetResolution(dpi, dpi);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;

        int espessura = Math.Max(2, (int)(0.4 * pxMm));
        using var caneta = new Pen(Color.Black, espessura);
        int dentro = (int)Math.Round(1 * pxMm);   // moldura 1 mm para dentro: o recorte automático não a encosta na borda
        g.DrawRectangle(caneta, dentro, dentro, w - 2 * dentro, h - 2 * dentro);   // moldura

        // régua: traço a cada 5 mm, maior a cada 10 mm (com o número)
        using var fontePeq = new Font("Arial", 6f, GraphicsUnit.Point);
        using var fonte = new Font("Consolas", 8f, GraphicsUnit.Point);
        using var fonteGrande = new Font("Consolas", 10f, FontStyle.Bold, GraphicsUnit.Point);
        for (int mm = 5; mm < 79; mm += 5)
        {
            float x = (float)(mm * pxMm);
            float alt = (float)((mm % 10 == 0 ? 4 : 2) * pxMm);
            g.DrawLine(caneta, x, dentro, x, dentro + alt);
            if (mm % 10 == 0) g.DrawString(mm.ToString(), fontePeq, Brushes.Black, x - 6, (float)(5 * pxMm));
        }

        float y = (float)(12 * pxMm);
        var direita = new StringFormat { Alignment = StringAlignment.Far };
        var areaTexto = new RectangleF((float)(1.5 * pxMm), 0, w - (float)(3 * pxMm), 0);
        void Linha(string esq, string? dir = null, Font? f = null)
        {
            f ??= fonte;
            g.DrawString(esq, f, Brushes.Black, areaTexto.X, y);
            if (dir is not null) g.DrawString(dir, f, Brushes.Black, new RectangleF(areaTexto.X, y, areaTexto.Width, f.GetHeight(g) + 4), direita);
            y += f.GetHeight(g) + (float)(1 * pxMm);
        }
        Linha(titulo, null, fonteGrande);
        Linha(DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));
        Linha($"largura util: {(aj.LarguraUtilMm > 0 ? aj.LarguraUtilMm + " mm" : "auto (72 mm)")}");
        Linha($"margem esq {aj.MargemEsqMm} / dir {aj.MargemDirMm} / topo {aj.MargemTopoMm} mm");
        Linha($"escala {aj.EscalaPercent}%");
        Linha("ESQUERDA", "DIREITA");
        Linha("TOTAL", "R$ 9.999,99", fonteGrande);
        y += (float)(2 * pxMm);
        Linha("A moldura precisa sair INTEIRA");
        Linha("nos 4 lados. Faltou a direita?");
        Linha("Aumente a margem direita.");
        return bmp;
    }
}
