using System.Text;
using System.Text.RegularExpressions;

namespace MSPrintAgent;

/// <summary>
/// v1.8.0 (11/11/2026) — CUPOM QUE É UMA IMAGEM.
///
/// O Emissor novo (build de 30/10/2026) não gera mais o cupom como PDF com texto: grava um PNG
/// de 576 pontos de largura, e o roteador do servidor embrulha esse PNG num PDF de uma página.
/// 576 pontos é exatamente a cabeça de uma térmica de 80 mm a 203 dpi.
///
/// O motor antigo tratava esse PDF como qualquer outro: renderizava na resolução da impressora,
/// aparava a margem e REDIMENSIONAVA para a largura útil (96% de 72 mm). Redimensionar um traço
/// de 1 ponto deixa a borda cinza, e o driver da térmica pontilha o cinza: a letra fina saía
/// quebrada/ilegível (Ronaldo, Caribe, Frango Assado e Pão e Arte em 11/11).
///
/// Aqui só a parte que não depende de Windows: reconhecer o PDF-imagem e o limiar de preto.
/// Lógica pura para ser testada em qualquer SO.
/// </summary>
public static class CupomImagem
{
    // Largura plausível de um cupom-imagem (58 mm = 384 pts, 80 mm = 576 pts; folga para 300 dpi)
    public const int LarguraMin = 300, LarguraMax = 1300;

    /// <summary>Mais escuro que isto (0..255) vira ponto preto; o resto, branco. Sem cinza.</summary>
    public const byte LimiarPreto = 160;

    private static readonly Regex RxImagem  = new(@"/Subtype\s*/Image", RegexOptions.Compiled);
    private static readonly Regex RxLargura = new(@"/Width\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex RxAltura  = new(@"/Height\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex RxPaginas = new(@"/Type\s*/Page\b(?!s)", RegexOptions.Compiled);

    /// <summary>
    /// true = o PDF é UMA página com UMA imagem e nenhum texto (nenhuma fonte). Devolve o tamanho
    /// da imagem em pixels. Qualquer dúvida devolve false e o cupom segue pelo caminho antigo.
    /// </summary>
    public static bool Detectar(byte[]? pdf, out int largura, out int altura)
    {
        largura = altura = 0;
        if (pdf is null || pdf.Length < 64) return false;

        // Latin-1: 1 byte = 1 caractere, então os bytes da imagem não quebram a leitura do texto
        var texto = Encoding.Latin1.GetString(pdf);
        if (!texto.StartsWith("%PDF-", StringComparison.Ordinal)) return false;
        if (texto.Contains("/Font", StringComparison.Ordinal)) return false;      // tem texto de verdade
        if (RxPaginas.Matches(texto).Count != 1) return false;
        if (RxImagem.Matches(texto).Count != 1) return false;

        var ml = RxLargura.Match(texto);
        var ma = RxAltura.Match(texto);
        if (!ml.Success || !ma.Success) return false;
        if (!int.TryParse(ml.Groups[1].Value, out largura) || !int.TryParse(ma.Groups[1].Value, out altura)) return false;
        if (largura < LarguraMin || largura > LarguraMax || altura < 50 || altura > 30000)
        {
            largura = altura = 0;
            return false;
        }
        return true;
    }

    /// <summary>
    /// A imagem cabe ponto a ponto na área que a impressora imprime? Tolerância de 4 pontos:
    /// drivers de 80 mm informam 575 ou 576 conforme o arredondamento.
    /// </summary>
    public static bool Cabe(int larguraImagemPx, double areaImprimivelPx)
        => larguraImagemPx > 0 && areaImprimivelPx > 0 && larguraImagemPx <= areaImprimivelPx + 4;

    /// <summary>
    /// Limiariza em preto-e-branco puro, no lugar. <paramref name="bgr"/> são os pixels em 24 bits
    /// (B, G, R), <paramref name="stride"/> bytes por linha. Devolve quantos pontos ficaram pretos.
    /// </summary>
    public static int PretoEBranco(byte[] bgr, int largura, int altura, int stride, byte limiar = LimiarPreto)
    {
        int pretos = 0;
        for (int y = 0; y < altura; y++)
        {
            int linha = y * stride;
            for (int x = 0; x < largura; x++)
            {
                int i = linha + x * 3;
                // luminância aproximada (mesmos pesos do vídeo: verde pesa mais)
                int lum = (bgr[i] * 29 + bgr[i + 1] * 150 + bgr[i + 2] * 77) >> 8;
                byte v = lum < limiar ? (byte)0 : (byte)255;
                if (v == 0) pretos++;
                bgr[i] = bgr[i + 1] = bgr[i + 2] = v;
            }
        }
        return pretos;
    }

    /// <summary>
    /// v1.9.3: limiar usado quando o cupom foi REDUZIDO para caber. Reduzir espalha o traço de 1 ponto
    /// em cinza claro; com o limiar normal (160) esse cinza virava branco e a letra falhava.
    /// </summary>
    public const byte LimiarPretoReduzido = 205;

    /// <summary>
    /// v1.9.3 — cupom-imagem que NÃO cabe ponto a ponto (driver de 180 dpi, bobina de 58 mm, driver
    /// que informa área menor): largura, em pontos, para a qual ele deve ser reduzido. A redução é
    /// feita UMA vez, por nós, e o resultado sai em preto-e-branco puro — o driver não redimensiona
    /// nem pontilha. Devolve 0 quando não dá para aproveitar (área absurda): segue o caminho antigo.
    /// </summary>
    public static int LarguraReduzida(int larguraImagemPx, double areaImprimivelPx, double larguraUtilPx = 0)
    {
        double alvo = areaImprimivelPx;
        if (larguraUtilPx > 0 && larguraUtilPx < alvo) alvo = larguraUtilPx;   // técnico calibrou menor
        int px = (int)Math.Floor(alvo);
        if (larguraImagemPx <= 0 || px < 200 || px >= larguraImagemPx) return 0;
        return px;
    }

    /// <summary>
    /// v1.9.4 — APAGA O PONTILHADO das faixas cinza ("CÓDIGO DESCRIÇÃO", "FORMA PAGAMENTO"). O Emissor
    /// faz o cinza com pontos soltos numa grade fixa (um ponto a cada 8 na linha, linhas alternadas
    /// deslocadas 4, de 2 em 2 linhas); ao REDUZIR o cupom essa grade bate com a da impressora e vira
    /// mancha em cima do título (amostra de 12/11). Usar ANTES de reduzir.
    ///
    /// Não basta apagar "ponto solto": o ponto final, os dois-pontos e o pingo do "i" da letra fina
    /// também são pontos soltos (1a tentativa apagou "54.00" -> "54 00"). Por isso:
    ///   1) ponto CERTO da grade = solto E com pelo menos 2 vizinhos de grade (±4, ±2) também soltos;
    ///   2) apaga os certos e todo ponto solto que cai na MESMA grade de um certo próximo (os da
    ///      beirada da faixa e os colados na letra, que têm menos vizinhos).
    /// <paramref name="bgr"/> já em preto-e-branco puro. Devolve quantos pontos apagou.
    /// </summary>
    public static int LimparPontilhado(byte[] bgr, int largura, int altura, int stride)
        => LimparPontilhado(bgr, largura, altura, stride, out _);

    /// <summary>v1.9.5: idem, e devolve as FAIXAS (linha inicial e final) onde havia pontilhado.</summary>
    public static int LimparPontilhado(byte[] bgr, int largura, int altura, int stride, out List<(int Ini, int Fim)> faixas)
    {
        faixas = new List<(int Ini, int Fim)>();
        var orig = (byte[])bgr.Clone();                        // decide sempre pelo desenho original
        bool Preto(int x, int y) => x >= 0 && y >= 0 && x < largura && y < altura && orig[y * stride + x * 3] == 0;
        bool Solto(int x, int y)
        {
            if (!Preto(x, y)) return false;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if ((dx != 0 || dy != 0) && Preto(x + dx, y + dy)) return false;
            return true;
        }

        // mapas: 1 = ponto solto, 2 = ponto certo da grade
        var mapa = new byte[largura * altura];
        for (int y = 0; y < altura; y++)
            for (int x = 0; x < largura; x++)
                if (Solto(x, y)) mapa[y * largura + x] = 1;
        bool EhSolto(int x, int y) => x >= 0 && y >= 0 && x < largura && y < altura && mapa[y * largura + x] != 0;
        bool EhCerto(int x, int y) => x >= 0 && y >= 0 && x < largura && y < altura && mapa[y * largura + x] == 2;

        for (int y = 0; y < altura; y++)
            for (int x = 0; x < largura; x++)
            {
                if (mapa[y * largura + x] == 0) continue;
                int viz = (EhSolto(x - 4, y - 2) ? 1 : 0) + (EhSolto(x + 4, y - 2) ? 1 : 0)
                        + (EhSolto(x - 4, y + 2) ? 1 : 0) + (EhSolto(x + 4, y + 2) ? 1 : 0);
                if (viz >= 2) mapa[y * largura + x] = 2;
            }

        // faixas: linhas com ponto certo, emendando vãos de até 4 linhas (a grade pula de 2 em 2)
        int ini = -1, ult = -1;
        for (int y = 0; y < altura; y++)
        {
            bool tem = false;
            for (int x = 0; x < largura && !tem; x++) tem = mapa[y * largura + x] == 2;
            if (!tem) continue;
            if (ini >= 0 && y - ult > 4) { if (ult - ini >= 8) faixas.Add((ini, ult)); ini = -1; }
            if (ini < 0) ini = y;
            ult = y;
        }
        if (ini >= 0 && ult - ini >= 8) faixas.Add((ini, ult));

        int apagados = 0;
        for (int y = 0; y < altura; y++)
            for (int x = 0; x < largura; x++)
            {
                if (mapa[y * largura + x] == 0) continue;
                bool apaga = mapa[y * largura + x] == 2;
                // mesma grade de um certo próximo: deslocamento (4a, 2b) com a+b par
                for (int b = -4; b <= 4 && !apaga; b++)
                    for (int a = -4; a <= 4; a++)
                        if ((a != 0 || b != 0) && ((a + b) & 1) == 0 && EhCerto(x + 4 * a, y + 2 * b)) { apaga = true; break; }
                if (!apaga) continue;
                int i = y * stride + x * 3;
                bgr[i] = bgr[i + 1] = bgr[i + 2] = 255;
                apagados++;
            }
        return apagados;
    }

    /// <summary>
    /// v1.9.5 — TÍTULO DA FAIXA NUMA LINHA SÓ. O Emissor escreve "CÓDIGO  DESCRIÇÃO" numa linha e
    /// "QTD.UN x V.UNI = VALOR" na linha de baixo, à direita; no papel parece desalinhado (dono, 12/11).
    /// Em cada faixa com exatamente 2 linhas de texto que não se sobrepõem na horizontal, sobe a
    /// 2a linha para a altura da 1a e remove as linhas que sobraram. Qualquer dúvida, não mexe.
    /// <paramref name="faixas"/> vem de <see cref="LimparPontilhado(byte[],int,int,int,out List{ValueTuple{int,int}})"/>
    /// (imagem já sem o pontilhado). Devolve o novo buffer e ajusta <paramref name="altura"/>.
    /// </summary>
    public static byte[] JuntarLinhasDasFaixas(byte[] bgr, int largura, ref int altura, int stride,
                                               IReadOnlyList<(int Ini, int Fim)> faixas, out int juntadas)
        => JuntarLinhasDasFaixas(bgr, largura, ref altura, stride, faixas, out juntadas, out _);

    /// <summary>v1.9.7: idem, e devolve as linhas REMOVIDAS (numeração da imagem de entrada).</summary>
    public static byte[] JuntarLinhasDasFaixas(byte[] bgr, int largura, ref int altura, int stride,
                                               IReadOnlyList<(int Ini, int Fim)> faixas, out int juntadas,
                                               out List<(int De, int Ate)> removidas)
    {
        juntadas = 0;
        removidas = new List<(int De, int Ate)>();
        const int borda = 4;                                   // ignora a moldura lateral da faixa
        foreach (var (fIni, fFim) in faixas.OrderByDescending(f => f.Ini))   // de baixo p/ cima: índices seguem válidos
        {
            if (fIni < 0 || fFim >= altura || fFim <= fIni) continue;
            bool Preto(int x, int y) => bgr[y * stride + x * 3] == 0;

            // linhas de texto dentro da faixa (emenda vão de até 2 linhas: til e acento ficam soltos da letra)
            var blocos = new List<(int A, int B)>();
            int a = -1, u = -1;
            for (int y = fIni; y <= fFim; y++)
            {
                int n = 0;
                for (int x = borda; x < largura - borda; x++) if (Preto(x, y)) n++;
                if (n == 0 || n > largura * 6 / 10) continue;  // vazia, ou régua horizontal
                if (a >= 0 && y - u > 3) { blocos.Add((a, u)); a = -1; }
                if (a < 0) a = y;
                u = y;
            }
            if (a >= 0) blocos.Add((a, u));
            if (blocos.Count != 2) continue;

            (int Min, int Max) Extensao((int A, int B) b)
            {
                int min = int.MaxValue, max = -1;
                for (int y = b.A; y <= b.B; y++)
                    for (int x = borda; x < largura - borda; x++)
                        if (Preto(x, y)) { if (x < min) min = x; if (x > max) max = x; }
                return (min, max);
            }
            var (l1, l2) = (blocos[0], blocos[1]);
            var (e1, e2) = (Extensao(l1), Extensao(l2));
            if (!(e1.Max + 8 < e2.Min || e2.Max + 8 < e1.Min)) continue;   // se sobrepõem: não cabe na mesma linha

            int sobe = l2.B - l1.B;                            // alinha pela base da letra
            if (sobe <= 0 || l2.A - sobe < fIni) continue;
            for (int y = l2.A; y <= l2.B; y++)
                for (int x = e2.Min; x <= e2.Max; x++)
                {
                    if (!Preto(x, y)) continue;
                    int o = y * stride + x * 3, d = (y - sobe) * stride + x * 3;
                    bgr[d] = bgr[d + 1] = bgr[d + 2] = 0;
                    bgr[o] = bgr[o + 1] = bgr[o + 2] = 255;
                }

            // remove as linhas (l1.B+1 .. l2.B) que ficaram vazias; o espaço abaixo da 2a linha fica
            var novo = new byte[stride * (altura - sobe)];
            Buffer.BlockCopy(bgr, 0, novo, 0, (l1.B + 1) * stride);
            Buffer.BlockCopy(bgr, (l2.B + 1) * stride, novo, (l1.B + 1) * stride, (altura - l2.B - 1) * stride);
            // de baixo p/ cima: o que está acima ainda não mudou, então o número vale na imagem de entrada
            removidas.Add((l1.B + 1, l2.B));
            bgr = novo; altura -= sobe; juntadas++;
        }
        return bgr;
    }

    /// <summary>
    /// v1.9.7 — TÍTULO DA FAIXA NUMA LINHA SÓ, MANTENDO O FUNDO CINZA (cupom em largura normal; dono,
    /// 13/11: "ficou só desalinhado o título"). Tira o pontilhado numa cópia para enxergar as linhas
    /// de texto, junta as duas (<see cref="JuntarLinhasDasFaixas(byte[],int,int,int,IReadOnlyList{ValueTuple{int,int}},out int)"/>)
    /// e devolve os pontos do fundo às linhas que ficaram. Nada a juntar: devolve a imagem intacta.
    /// </summary>
    public static byte[] JuntarTitulosMantendoFundo(byte[] bgr, int largura, ref int altura, int stride, out int juntadas)
    {
        var limpo = (byte[])bgr.Clone();
        LimparPontilhado(limpo, largura, altura, stride, out var faixas);
        int alturaIn = altura, alturaOut = altura;
        var novo = JuntarLinhasDasFaixas(limpo, largura, ref alturaOut, stride, faixas, out juntadas, out var removidas);
        if (juntadas == 0) return bgr;

        // repõe o pontilhado (preto no original, branco na cópia limpa) nas linhas que sobraram
        int yNovo = 0;
        for (int y = 0; y < alturaIn; y++)
        {
            if (removidas.Any(r => y >= r.De && y <= r.Ate)) continue;
            for (int x = 0; x < largura; x++)
            {
                int o = y * stride + x * 3;
                if (bgr[o] != 0 || limpo[o] == 0) continue;
                int d = yNovo * stride + x * 3;
                novo[d] = novo[d + 1] = novo[d + 2] = 0;
            }
            yNovo++;
        }
        altura = alturaOut;
        return novo;
    }

    /// <summary>
    /// v1.9.5 — ACHA O QR CODE na imagem em preto-e-branco: o único bloco com mais de 100 linhas
    /// seguidas sem linha em branco, quase quadrado e meio preto/meio branco. Reduzido, o QR Code não
    /// lê (os quadradinhos ficam desiguais); achando, ele é impresso no tamanho ORIGINAL.
    /// Devolve false se não achar com segurança.
    /// </summary>
    public static bool AcharQr(byte[] bgr, int largura, int altura, int stride, out (int X0, int Y0, int X1, int Y1) qr)
    {
        qr = default;
        bool achou = false;
        int a = -1;
        for (int y = 0; y <= altura; y++)
        {
            bool tem = false;
            if (y < altura)
                for (int x = 0; x < largura && !tem; x++) tem = bgr[y * stride + x * 3] == 0;
            if (tem) { if (a < 0) a = y; continue; }
            if (a < 0) continue;
            int y0 = a, y1 = y - 1; a = -1;
            int h = y1 - y0 + 1;
            if (h < 100 || h > 600) continue;
            int min = int.MaxValue, max = -1, pretos = 0;
            for (int yy = y0; yy <= y1; yy++)
                for (int x = 0; x < largura; x++)
                    if (bgr[yy * stride + x * 3] == 0) { pretos++; if (x < min) min = x; if (x > max) max = x; }
            int w = max - min + 1;
            if (Math.Abs(w - h) > h / 10) continue;            // não é quadrado
            double cheio = (double)pretos / (w * h);
            if (cheio < 0.30 || cheio > 0.70) continue;        // QR Code é ~metade preto
            qr = (min, y0, max, y1); achou = true;             // fica com o último (o QR vem no fim do cupom)
        }
        return achou;
    }

    /// <summary>Espaço em branco máximo entre linhas do cupom (pontos) e ao redor de bloco grande (QR Code).</summary>
    public const int BrancoMax = 6, BrancoMaxGrande = 12;

    /// <summary>
    /// v1.9.6 — ECONOMIA DE PAPEL (pedido do dono, 12/11): encurta as sequências de linhas em branco.
    /// Vão comum (entre linhas de texto) fica com no máximo <see cref="BrancoMax"/> pontos; vão que já
    /// era grande (mais de 16: a folga do QR Code, que precisa de margem para ler) fica com
    /// <see cref="BrancoMaxGrande"/>. Nenhuma linha com tinta é tocada. <paramref name="bgr"/> em
    /// preto-e-branco puro. Devolve o novo buffer e ajusta <paramref name="altura"/>.
    /// </summary>
    public static byte[] CortarBrancos(byte[] bgr, int largura, ref int altura, int stride)
    {
        var manter = new bool[altura];
        int seguidas = 0, mantidas = 0;
        for (int y = 0; y <= altura; y++)
        {
            bool branca = false;
            if (y < altura)
            {
                branca = true;
                int linha = y * stride;
                for (int x = 0; x < largura; x++) if (bgr[linha + x * 3] == 0) { branca = false; break; }
            }
            if (branca) { seguidas++; continue; }
            // fechou um vão de `seguidas` linhas que termina em y-1: mantém só as primeiras até o teto
            int teto = seguidas > 16 ? BrancoMaxGrande : BrancoMax;
            for (int k = 0; k < seguidas; k++)
                if (k < teto) { manter[y - seguidas + k] = true; mantidas++; }
            seguidas = 0;
            if (y < altura) { manter[y] = true; mantidas++; }
        }
        if (mantidas == altura) return bgr;

        var novo = new byte[stride * mantidas];
        int d = 0;
        for (int y = 0; y < altura; y++)
            if (manter[y]) { Buffer.BlockCopy(bgr, y * stride, novo, d * stride, stride); d++; }
        altura = mantidas;
        return novo;
    }

    /// <summary>Reforço máximo aceito no .ini (0 = desligado, 1 = traço vertical, 2 = vertical e horizontal).</summary>
    public const int ReforcoMax = 2;

    /// <summary>
    /// v1.9.2 (12/11/2026) — ENGROSSA SÓ O TRAÇO FINO. O Emissor desenha a letra comum com traço de
    /// 1 ponto; térmica fraca (Epson TM-T do Frango Assado) não esquenta um ponto sozinho e a letra
    /// some. Aqui o traço de 1 ponto vira 2 pontos; o que já é grosso (negrito, QR Code) e o
    /// pontilhado das faixas cinza ficam como estão.
    /// <paramref name="bgr"/> já em preto-e-branco puro (saída de <see cref="PretoEBranco"/>).
    /// nível 1 = traço vertical/diagonal (largura); nível 2 = também o horizontal (altura).
    /// Devolve quantos pontos foram acrescentados.
    /// </summary>
    public static int Reforcar(byte[] bgr, int largura, int altura, int stride, int nivel)
    {
        if (nivel <= 0 || largura < 3 || altura < 3) return 0;
        var orig = (byte[])bgr.Clone();                        // decide sempre pelo desenho original
        bool Preto(int x, int y) => x >= 0 && y >= 0 && x < largura && y < altura && orig[y * stride + x * 3] == 0;
        void Pinta(int x, int y) { int i = y * stride + x * 3; bgr[i] = bgr[i + 1] = bgr[i + 2] = 0; }

        int novos = 0;
        for (int y = 0; y < altura; y++)
        {
            for (int x = 0; x < largura; x++)
            {
                if (!Preto(x, y)) continue;

                // traço de 1 ponto de LARGURA: branco dos dois lados, e continua na linha de cima ou de
                // baixo (reta ou diagonal). Ponto solto do pontilhado não tem continuação -> não engrossa.
                // x+2 branco: não fecha um vão de 1 ponto entre dois traços (miolo de "m", "e", "a").
                if (x + 1 < largura && !Preto(x - 1, y) && !Preto(x + 1, y) && !Preto(x + 2, y)
                    && (Preto(x - 1, y - 1) || Preto(x, y - 1) || Preto(x + 1, y - 1)
                     || Preto(x - 1, y + 1) || Preto(x, y + 1) || Preto(x + 1, y + 1)))
                {
                    Pinta(x + 1, y); novos++;
                }

                // traço de 1 ponto de ALTURA (nível 2): mesma regra, girada
                if (nivel >= 2 && y + 1 < altura && !Preto(x, y - 1) && !Preto(x, y + 1) && !Preto(x, y + 2)
                    && (Preto(x - 1, y - 1) || Preto(x - 1, y) || Preto(x - 1, y + 1)
                     || Preto(x + 1, y - 1) || Preto(x + 1, y) || Preto(x + 1, y + 1)))
                {
                    Pinta(x, y + 1); novos++;
                }
            }
        }
        return novos;
    }
}
