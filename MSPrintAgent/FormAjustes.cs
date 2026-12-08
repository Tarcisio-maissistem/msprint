using System.Windows.Forms;

namespace MSPrintAgent;

/// <summary>
/// Tela "Ajustes de impressão" (v1.6.0): calibra a geometria do cupom na térmica deste caixa,
/// sem editar o .ini na mão. Aberta pela bandeja (agente rodando) ou pelo instalador.
///
/// Fluxo do técnico: Imprimir teste -> a moldura saiu inteira? Se faltou a direita, aumenta a
/// margem direita (ou baixa a largura útil) -> Salvar -> Imprimir teste de novo. O próximo
/// cupom já sai com o ajuste (o agente relê o .ini antes de cada impressão).
/// </summary>
public sealed class FormAjustes : Form
{
    private readonly string _ini;
    private readonly AgentConfig _cfg;     // config viva do agente (bandeja) ou lida do .ini (instalador)

    private readonly NumericUpDown _largura = Numero(0, 80);
    private readonly NumericUpDown _esq     = Numero(0, 20);
    private readonly NumericUpDown _dir     = Numero(0, 20);
    private readonly NumericUpDown _topo    = Numero(0, 20);
    private readonly NumericUpDown _escala  = Numero(50, 100);
    private readonly NumericUpDown _reforco = Numero(0, CupomImagem.ReforcoMax);   // v1.9.2
    private readonly Label _status = new() { ForeColor = Color.DimGray };

    public FormAjustes(string iniPath, AgentConfig? configViva = null)
    {
        _ini = iniPath;
        _cfg = configViva ?? AgentConfig.Load(iniPath);

        Text = $"MSPrint {Versao.Atual} - Ajustes de impressao";
        try { Icon = Icon.ExtractAssociatedIcon(Instalacao.ExeAtual); } catch { }
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(470, 452);

        int x1 = 20, x2 = 250, y = 16, dy = 36;
        var imp = string.IsNullOrWhiteSpace(_cfg.Impressora) ? "(padrao do Windows)" : _cfg.Impressora;
        Controls.Add(new Label { Text = "Impressora: " + imp, Left = x1, Top = y, Width = 430, Font = new Font(Font, FontStyle.Bold) });
        y += 32;

        Campo("Largura util (mm, 0 = automatico):", _largura, _cfg.LarguraUtil, x1, x2, ref y, dy);
        Campo("Margem esquerda (mm):", _esq, _cfg.MargemEsq, x1, x2, ref y, dy);
        Campo("Margem direita (mm):", _dir, _cfg.MargemDir, x1, x2, ref y, dy);
        Campo("Margem do topo (mm):", _topo, _cfg.MargemTopo, x1, x2, ref y, dy);
        Campo("Escala (%):", _escala, _cfg.Escala, x1, x2, ref y, dy);
        Campo("Reforco da letra (0 a 2):", _reforco, _cfg.Reforco, x1, x2, ref y, dy);

        // Dica curta do que mexer — o técnico não precisa decorar nada
        Controls.Add(new Label
        {
            Left = x1, Top = y, Width = 430, Height = 64, ForeColor = Color.DimGray,
            Text = "Cortou a DIREITA: aumente a margem direita (2 a 4 mm) ou use largura util 70.\r\n"
                 + "Texto pequeno demais: suba a escala ate 100%. Epson TM-T88V/Elgin i9: 72 mm.\r\n"
                 + "Letra fina/falhada no cupom: reforco 2. Letra borrada/grossa demais: reforco 0."
        });
        y += 72;

        var btTeste = new Button { Text = "Imprimir teste", Left = x1, Top = y, Width = 130, Height = 32 };
        btTeste.Click += async (_, _) => await ImprimirTesteAsync();
        Controls.Add(btTeste);

        var btSalvar = new Button { Text = "Salvar", Left = x1 + 145, Top = y, Width = 130, Height = 32, Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        btSalvar.Click += (_, _) => Salvar();
        Controls.Add(btSalvar);

        var btFechar = new Button { Text = "Fechar", Left = x1 + 330, Top = y, Width = 100, Height = 32 };
        btFechar.Click += (_, _) => Close();
        Controls.Add(btFechar);
        y += 44;

        _status.SetBounds(x1, y, 430, 44);
        _status.Text = "Imprima o teste: a moldura precisa sair inteira nos 4 lados.";
        Controls.Add(_status);
    }

    private static NumericUpDown Numero(int min, int max) => new() { Minimum = min, Maximum = max, Width = 80 };

    private void Campo(string rotulo, NumericUpDown campo, int valor, int x1, int x2, ref int y, int dy)
    {
        Controls.Add(new Label { Text = rotulo, Left = x1, Top = y + 3, AutoSize = true });
        campo.Left = x2; campo.Top = y;
        campo.Value = Math.Clamp(valor, (int)campo.Minimum, (int)campo.Maximum);
        Controls.Add(campo);
        y += dy;
    }

    /// <summary>Largura útil só aceita 0 (auto) ou 40..80 mm — abaixo disso é erro de digitação.</summary>
    private int LarguraValida() => (int)_largura.Value is > 0 and < 40 ? 40 : (int)_largura.Value;

    /// <summary>Geometria que está NA TELA (ainda não salva) — o teste usa isto para comparar antes de gravar.</summary>
    private MotorImpressao.Ajustes AjustesDaTela()
        => new(LarguraValida(), (int)_esq.Value, (int)_dir.Value, (int)_topo.Value, (int)_escala.Value, (int)_reforco.Value);

    private async Task ImprimirTesteAsync()
    {
        var alvo = new Impressora(_cfg);
        if (alvo.MotivoNaoImprimir() is { } motivo) { Erro("Nao vai sair papel: " + motivo); return; }
        Info("Imprimindo teste...");
        try
        {
            var nome = alvo.NomeEfetivo();
            var aj = AjustesDaTela();
            // thread de fundo: driver lento não congela a janela
            await Task.Run(() => MotorImpressao.ImprimirTeste(nome, aj));
            Ok("Teste enviado. A moldura saiu inteira? Se sim, clique Salvar.");
        }
        catch (Exception ex) { Erro("Falha no teste: " + ex.Message); }
    }

    private void Salvar()
    {
        try
        {
            // Grava na MESMA instância (a bandeja passa a config viva do agente) e no .ini
            _cfg.LarguraUtil = LarguraValida();
            _cfg.MargemEsq = (int)_esq.Value;
            _cfg.MargemDir = (int)_dir.Value;
            _cfg.MargemTopo = (int)_topo.Value;
            _cfg.Escala = (int)_escala.Value;
            _cfg.Reforco = (int)_reforco.Value;
            // Instalação nova ainda sem .ini: não cria um .ini só com margens (CNPJ vazio)
            if (!File.Exists(_ini)) { Erro("Instale o terminal primeiro (falta o MSClient.ini)."); return; }
            _cfg.Save(_ini);
            Ok("Salvo. O proximo cupom ja sai com esses ajustes.");
        }
        catch (Exception ex) { Erro("Nao consegui salvar: " + ex.Message); }
    }

    private void Ok(string m)   { _status.ForeColor = Color.SeaGreen;  _status.Text = m; }
    private void Info(string m) { _status.ForeColor = Color.DimGray;   _status.Text = m; }
    private void Erro(string m) { _status.ForeColor = Color.Firebrick; _status.Text = m; }
}
