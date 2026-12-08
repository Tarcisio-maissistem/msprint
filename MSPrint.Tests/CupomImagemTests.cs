using System.Text;
using MSPrintAgent;
using Xunit;

namespace MSPrint.Tests;

/// <summary>
/// v1.8.0 — reconhecer o cupom que é uma imagem só (Emissor novo) e o limiar de preto.
/// Um PDF reconhecido por engano perderia a calibração (escala/largura útil); um não reconhecido
/// só volta ao caminho antigo. Por isso, na dúvida, a resposta tem de ser "não é".
/// </summary>
public class CupomImagemTests
{
    // PDF no formato que o roteador do servidor grava (msprint-router.ps1 v1.4.1+)
    private static byte[] PdfDoRoteador(int w = 576, int h = 1005, string extraNaPagina = "", int imagens = 1)
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n");
        sb.Append("1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n");
        sb.Append("2 0 obj\n<</Type/Pages/Kids[3 0 R]/Count 1>>\nendobj\n");
        sb.Append($"3 0 obj\n<</Type/Page/Parent 2 0 R/MediaBox[0 0 226.77 395.67]{extraNaPagina}/Resources<</XObject<</Im0 4 0 R>>>>/Contents 5 0 R>>\nendobj\n");
        for (int i = 0; i < imagens; i++)
            sb.Append($"4 0 obj\n<</Type/XObject/Subtype/Image/Width {w}/Height {h}/ColorSpace/DeviceGray/BitsPerComponent 1/Length 4>>\nstream\nÿ\u0000ÿ\u0000\nendstream\nendobj\n");
        sb.Append("5 0 obj\n<</Length 37>>\nstream\nq 226.77 0 0 395.67 0 0 cm /Im0 Do Q\nendstream\nendobj\n");
        sb.Append("trailer\n<</Size 6/Root 1 0 R>>\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    [Fact]
    public void Reconhece_o_pdf_do_roteador_e_devolve_o_tamanho_da_imagem()
    {
        Assert.True(CupomImagem.Detectar(PdfDoRoteador(576, 1005), out int w, out int h));
        Assert.Equal(576, w);
        Assert.Equal(1005, h);
    }

    [Fact]
    public void Pdf_com_fonte_tem_texto_de_verdade_e_segue_pelo_caminho_antigo()
    {
        var pdf = PdfDoRoteador(extraNaPagina: "/Resources2<</Font<</F1 9 0 R>>>>");
        Assert.False(CupomImagem.Detectar(pdf, out _, out _));
    }

    [Fact]
    public void Pdf_com_duas_imagens_nao_e_cupom_imagem()
        => Assert.False(CupomImagem.Detectar(PdfDoRoteador(imagens: 2), out _, out _));

    [Theory]
    [InlineData(120)]     // ícone, não cupom
    [InlineData(2480)]    // A4 a 300 dpi
    public void Largura_fora_da_faixa_de_bobina_nao_e_cupom_imagem(int largura)
    {
        Assert.False(CupomImagem.Detectar(PdfDoRoteador(w: largura), out int w, out int h));
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Fact]
    public void Lixo_ou_vazio_nunca_e_cupom_imagem()
    {
        Assert.False(CupomImagem.Detectar(null, out _, out _));
        Assert.False(CupomImagem.Detectar(Array.Empty<byte>(), out _, out _));
        Assert.False(CupomImagem.Detectar(Encoding.Latin1.GetBytes(new string('x', 500) + "/Subtype/Image/Width 576/Height 900/Type/Page"), out _, out _));
    }

    [Theory]
    [InlineData(576, 576.0, true)]    // cabeça de 80 mm a 203 dpi
    [InlineData(576, 575.4, true)]    // driver que arredonda para baixo
    [InlineData(576, 512.0, false)]   // 180 dpi: não cabe -> caminho antigo (redimensiona)
    [InlineData(576, 384.0, false)]   // bobina de 58 mm
    [InlineData(384, 576.0, true)]    // cupom de 58 mm numa térmica de 80 mm
    public void Cabe_ponto_a_ponto_so_quando_a_cabeca_comporta(int largura, double area, bool esperado)
        => Assert.Equal(esperado, CupomImagem.Cabe(largura, area));

    [Fact]
    public void Limiar_nao_deixa_cinza_e_conta_os_pontos_pretos()
    {
        // 4 pixels numa linha: preto, cinza escuro (150), cinza claro (170), branco. Stride com 1 byte de sobra.
        var bgr = new byte[] { 0, 0, 0, 150, 150, 150, 170, 170, 170, 255, 255, 255, 99 };
        int pretos = CupomImagem.PretoEBranco(bgr, largura: 4, altura: 1, stride: 13);

        Assert.Equal(2, pretos);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0, 255, 255, 255, 255, 255, 255 }, bgr[..12]);
        Assert.Equal(99, bgr[12]);   // o byte de alinhamento da linha não é tocado
    }

    // ---- v1.9.2: reforço do traço fino -------------------------------------------------------

    /// <summary>Monta a imagem a partir de linhas de texto: '#' = preto, '.' = branco.</summary>
    private static (byte[] bgr, int l, int a, int stride) Img(params string[] linhas)
    {
        int l = linhas[0].Length, a = linhas.Length, stride = l * 3;
        var b = new byte[stride * a];
        for (int y = 0; y < a; y++)
            for (int x = 0; x < l; x++)
            {
                byte v = linhas[y][x] == '#' ? (byte)0 : (byte)255;
                b[y * stride + x * 3] = b[y * stride + x * 3 + 1] = b[y * stride + x * 3 + 2] = v;
            }
        return (b, l, a, stride);
    }

    private static string[] Txt(byte[] bgr, int l, int a, int stride)
        => Enumerable.Range(0, a).Select(y => new string(Enumerable.Range(0, l).Select(x => bgr[y * stride + x * 3] == 0 ? '#' : '.').ToArray())).ToArray();

    [Fact]
    public void Reforco_1_dobra_o_traco_vertical_de_um_ponto()
    {
        var (b, l, a, s) = Img(".#....", ".#....", ".#....");
        int novos = CupomImagem.Reforcar(b, l, a, s, nivel: 1);
        Assert.Equal(3, novos);
        Assert.Equal(new[] { ".##...", ".##...", ".##..." }, Txt(b, l, a, s));
    }

    [Fact]
    public void Reforco_nao_engrossa_o_que_ja_e_grosso_nem_o_pontilhado()
    {
        // bloco 3x3 (negrito / módulo do QR Code) e pontos soltos da faixa cinza
        var (b, l, a, s) = Img("###....#.", "###......", "###...#..", ".......#.");
        var antes = Txt(b, l, a, s);
        // o ponto (6,2) tem vizinho na diagonal (7,3)? sim -> é traço; os de cima (7,0) não têm vizinho
        int novos = CupomImagem.Reforcar(b, l, a, s, nivel: 2);
        var depois = Txt(b, l, a, s);
        Assert.Equal(antes[0], depois[0]);                 // bloco e ponto solto intactos
        Assert.Equal(antes[1], depois[1]);
        Assert.StartsWith("###", depois[2]);
        Assert.True(novos <= 3);
    }

    [Fact]
    public void Reforco_nao_fecha_vao_de_um_ponto_entre_dois_tracos()
    {
        var (b, l, a, s) = Img(".#.#..", ".#.#..", ".#.#..");   // miolo de um "m": vão de 1 ponto
        CupomImagem.Reforcar(b, l, a, s, nivel: 1);
        // o traço da esquerda não cresce (fecharia o vão); o da direita cresce
        Assert.Equal(new[] { ".#.##.", ".#.##.", ".#.##." }, Txt(b, l, a, s));
    }

    [Fact]
    public void Reforco_2_tambem_dobra_o_traco_horizontal()
    {
        var (b, l, a, s) = Img(".....", ".###.", ".....", ".....");
        var n1 = (byte[])b.Clone(); CupomImagem.Reforcar(n1, l, a, s, nivel: 1);
        Assert.Equal(new[] { ".....", ".###.", ".....", "....." }, Txt(n1, l, a, s));   // nível 1 não mexe em horizontal
        CupomImagem.Reforcar(b, l, a, s, nivel: 2);
        Assert.Equal(new[] { ".....", ".###.", ".###.", "....." }, Txt(b, l, a, s));
    }

    [Fact]
    public void Reforco_0_nao_muda_nada()
    {
        var (b, l, a, s) = Img(".#....", ".#....", ".#....");
        var copia = (byte[])b.Clone();
        Assert.Equal(0, CupomImagem.Reforcar(b, l, a, s, nivel: 0));
        Assert.Equal(copia, b);
    }

    [Fact]
    public void Ini_le_e_grava_o_reforco_e_limita_a_faixa()
    {
        var arq = Path.GetTempFileName();
        try
        {
            File.WriteAllText(arq, "[Configuracoes]\ncnpj = 1\nreforco = 9\n");
            var c = AgentConfig.Load(arq);
            Assert.Equal(CupomImagem.ReforcoMax, c.Reforco);       // 9 vira o máximo
            c.Reforco = 0; c.Save(arq);
            Assert.Equal(0, AgentConfig.Load(arq).Reforco);
            Assert.Equal(2, new AgentConfig().Reforco);            // .ini antigo, sem a linha: padrão 2
        }
        finally { File.Delete(arq); }
    }

    // ---- v1.9.3: cupom que não cabe é reduzido por nós, não pelo driver --------------------

    [Theory]
    [InlineData(576, 510.2, 0, 510)]     // driver de 180 dpi (2,83 pol): reduz para 510
    [InlineData(576, 384.0, 0, 384)]     // bobina de 58 mm
    [InlineData(576, 510.0, 480.0, 480)] // técnico calibrou largura útil menor: respeita
    [InlineData(576, 510.0, 600.0, 510)] // largura útil maior que a área: vale a área
    [InlineData(576, 576.0, 0, 0)]       // cabe: não é caso de redução
    [InlineData(576, 120.0, 0, 0)]       // área absurda: caminho antigo
    public void Largura_reduzida_quando_o_cupom_nao_cabe(int img, double area, double util, int esperado)
        => Assert.Equal(esperado, CupomImagem.LarguraReduzida(img, area, util));

    [Fact]
    public void Limiar_do_cupom_reduzido_guarda_o_cinza_claro_do_traco_fino()
    {
        // traço de 1 ponto reduzido vira cinza ~190: no limiar normal some, no reduzido fica preto
        var normal = new byte[] { 190, 190, 190 }; var reduz = new byte[] { 190, 190, 190 };
        Assert.Equal(0, CupomImagem.PretoEBranco(normal, 1, 1, 3));
        Assert.Equal(1, CupomImagem.PretoEBranco(reduz, 1, 1, 3, CupomImagem.LimiarPretoReduzido));
    }

    // v1.9.4: a grade do pontilhado some; ponto final / pingo do i (soltos, fora da grade) e traço ficam
    [Fact]
    public void LimparPontilhado_apaga_a_grade_e_preserva_ponto_final_e_traco()
    {
        const int w = 40, h = 20, stride = w * 3;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int x, int y) { int i = y * stride + x * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        bool Preto(int x, int y) => buf[y * stride + x * 3] == 0;
        int grade = 0;
        for (int y = 2; y <= 10; y += 2)                      // faixa pontilhada igual à do Emissor
            for (int x = (y % 4 == 2 ? 4 : 0); x < 24; x += 8) { P(x, y); grade++; }
        P(35, 5);                                             // ponto final solto, longe da grade
        P(30, 15); P(31, 16);                                 // traço diagonal
        P(10, 5);                                             // ponto solto DENTRO da faixa, fora da grade
        Assert.Equal(grade, CupomImagem.LimparPontilhado(buf, w, h, stride));
        Assert.False(Preto(4, 2)); Assert.False(Preto(0, 4)); Assert.False(Preto(20, 10));
        Assert.True(Preto(35, 5)); Assert.True(Preto(30, 15)); Assert.True(Preto(31, 16)); Assert.True(Preto(10, 5));
    }

    // v1.9.5: faixa com 2 linhas de texto lado a lado vira 1 linha; a imagem encolhe
    [Fact]
    public void JuntarLinhasDasFaixas_sobe_a_segunda_linha_e_remove_as_vazias()
    {
        const int w = 60, stride = w * 3; int h = 40;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int x, int y) { int i = y * stride + x * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        for (int y = 12; y <= 17; y++) for (int x = 6; x <= 20; x++) P(x, y);     // linha 1, à esquerda
        for (int y = 22; y <= 27; y++) for (int x = 35; x <= 50; x++) P(x, y);    // linha 2, à direita
        P(10, 35);                                                                 // algo abaixo da faixa
        var novo = CupomImagem.JuntarLinhasDasFaixas(buf, w, ref h, stride, new[] { (10, 30) }, out int n);
        Assert.Equal(1, n);
        Assert.Equal(30, h);                                                       // 10 linhas a menos
        Assert.Equal(0, novo[17 * stride + 40 * 3]);                               // linha 2 subiu p/ a base da 1
        Assert.Equal(0, novo[12 * stride + 10 * 3]);                               // linha 1 intacta
        Assert.Equal(0, novo[25 * stride + 10 * 3]);                               // o de baixo subiu junto
    }

    [Fact]
    public void JuntarLinhasDasFaixas_nao_mexe_quando_as_linhas_se_sobrepoem()
    {
        const int w = 60, stride = w * 3; int h = 40;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int x, int y) { int i = y * stride + x * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        for (int y = 12; y <= 17; y++) for (int x = 6; x <= 40; x++) P(x, y);
        for (int y = 22; y <= 27; y++) for (int x = 35; x <= 50; x++) P(x, y);
        CupomImagem.JuntarLinhasDasFaixas(buf, w, ref h, stride, new[] { (10, 30) }, out int n);
        Assert.Equal(0, n); Assert.Equal(40, h);
    }

    // v1.9.7: largura normal — junta o título e o fundo pontilhado continua lá
    [Fact]
    public void JuntarTitulosMantendoFundo_junta_as_linhas_e_mantem_o_pontilhado()
    {
        const int w = 80, stride = w * 3; int h = 50;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int x, int y) { int i = y * stride + x * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        bool Texto(int x, int y) => (y >= 12 && y <= 17 && x >= 10 && x <= 26) || (y >= 22 && y <= 27 && x >= 46 && x <= 66);
        for (int y = 8; y <= 30; y += 2)                                           // fundo igual ao do Emissor
            for (int x = (y % 4 == 2 ? 4 : 0); x < w; x += 8)
            {
                bool perto = false;                                                // sem ponto colado na letra
                for (int dy = -2; dy <= 2; dy++) for (int dx = -2; dx <= 2; dx++) perto |= Texto(x + dx, y + dy);
                if (!perto) P(x, y);
            }
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) if (Texto(x, y)) P(x, y);
        var novo = CupomImagem.JuntarTitulosMantendoFundo(buf, w, ref h, stride, out int n);
        Assert.Equal(1, n);
        Assert.Equal(40, h);                                                       // 10 linhas a menos
        Assert.Equal(0, novo[17 * stride + 50 * 3]);                               // linha 2 subiu p/ a base da 1
        Assert.Equal(0, novo[8 * stride + 0 * 3]);                                 // ponto do fundo continua
        Assert.Equal(0, novo[10 * stride + 36 * 3]);
    }

    [Fact]
    public void JuntarTitulosMantendoFundo_sem_faixa_devolve_a_imagem_intacta()
    {
        const int w = 60, stride = w * 3; int h = 40;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        for (int x = 6; x <= 20; x++) buf[12 * stride + x * 3] = 0;
        var novo = CupomImagem.JuntarTitulosMantendoFundo(buf, w, ref h, stride, out int n);
        Assert.Equal(0, n); Assert.Equal(40, h); Assert.Same(buf, novo);
    }

    // v1.9.5: QR = bloco alto, quadrado e ~metade preto; linha de texto e régua não são
    [Fact]
    public void AcharQr_acha_o_bloco_quadrado_e_ignora_texto()
    {
        const int w = 300, h = 300, stride = w * 3;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int x, int y) { int i = y * stride + x * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        for (int y = 10; y < 22; y++) for (int x = 20; x < 280; x += 2) P(x, y);   // "texto"
        for (int x = 0; x < w; x++) P(x, 30);                                       // régua
        for (int y = 100; y < 220; y++)                                             // "QR" 120x120 xadrez 3x3
            for (int x = 90; x < 210; x++)
                if (y == 100 || y == 219 || x == 90 || x == 209 || ((x / 3 + y / 3) & 1) == 0) P(x, y);
        Assert.True(CupomImagem.AcharQr(buf, w, h, stride, out var qr));
        Assert.Equal((90, 100, 209, 219), qr);
        Assert.False(CupomImagem.AcharQr(Enumerable.Repeat((byte)255, stride * h).ToArray(), w, h, stride, out _));
    }

    // v1.9.6: vão comum cai para 6 linhas, vão grande (folga do QR) para 12; linha com tinta não some
    [Fact]
    public void CortarBrancos_encurta_os_vaos_e_preserva_as_linhas_com_tinta()
    {
        const int w = 10, stride = w * 3; int h = 60;
        var buf = Enumerable.Repeat((byte)255, stride * h).ToArray();
        void P(int y) { int i = y * stride + 3 * 3; buf[i] = buf[i + 1] = buf[i + 2] = 0; }
        P(3); P(4);          // vão inicial de 3 (fica)
        P(15);               // vão de 10 -> 6
        P(40);               // vão de 24 -> 12
        P(45);               // vão de 4 (fica); sobra final de 14 -> 6
        var novo = CupomImagem.CortarBrancos(buf, w, ref h, stride);
        Assert.Equal(3 + 2 + 6 + 1 + 12 + 1 + 4 + 1 + 6, h);
        int pretas = 0;
        for (int y = 0; y < h; y++) if (novo[y * stride + 3 * 3] == 0) pretas++;
        Assert.Equal(5, pretas);
        Assert.Equal(0, novo[(3 + 2 + 6) * stride + 3 * 3]);          // a linha 15 agora é a 11
    }
}
