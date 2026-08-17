using System.Drawing;
using System.Drawing.Printing;
using System.Windows.Forms;

namespace MSPrintAgent;

/// <summary>
/// Icone na bandeja do Windows (systray) mostrando o status pro usuario da loja.
/// Verde = conectado/ok, Amarelo = imprimindo/atencao, Vermelho = sem conexao/erro.
/// Roda na thread de UI; recebe as mudancas de EstadoConexao e atualiza com seguranca.
///
/// Pelo menu do icone o operador resolve o dia a dia sem chamar o tecnico:
/// ver a versao, abrir o HISTORICO (e reimprimir), TROCAR A IMPRESSORA e buscar atualizacao.
/// </summary>
public sealed class BandejaIcone : ApplicationContext
{
    private readonly NotifyIcon _icone;
    private readonly Icon _verde, _amarelo, _vermelho, _cinza;
    private readonly System.Threading.SynchronizationContext _ui;
    private readonly ToolStripMenuItem _itStatus  = new("Status") { Enabled = false };
    private readonly ToolStripMenuItem _itImpressora = new("Impressora");
    private FormHistorico? _historico;

    public BandejaIcone()
    {
        _verde    = CriarIcone(Color.FromArgb(46, 160, 87));
        _amarelo  = CriarIcone(Color.FromArgb(214, 158, 46));
        _vermelho = CriarIcone(Color.FromArgb(192, 57, 43));
        _cinza    = CriarIcone(Color.FromArgb(120, 120, 120));

        _icone = new NotifyIcon
        {
            Visible = true,
            Icon = _cinza,
            Text = "MSPrint: iniciando"
        };

        var menu = new ContextMenuStrip();
        // 1a linha: a VERSAO que esta rodando (o tecnico pergunta isso o tempo todo)
        menu.Items.Add(new ToolStripMenuItem($"MSPrint {Versao.Atual}")
        { Enabled = false, Font = new Font("Segoe UI", 9f, FontStyle.Bold) });
        menu.Items.Add(_itStatus);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Historico de impressao...", null, (_, _) => AbrirHistorico());
        menu.Items.Add(_itImpressora);                       // submenu montado ao abrir o menu
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Buscar atualizacao...", null, async (_, _) => await BuscarAtualizacaoAsync());
        menu.Items.Add("Abrir pasta de logs", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", @"C:\MaisSistem\MSPrint\logs"); } catch { }
        });

        // status e lista de impressoras sao montados na hora de abrir (sempre atuais)
        menu.Opening += (_, _) =>
        {
            _itStatus.Text = EstadoConexao.Instancia.Resumo().Replace("\n", "  |  ");
            MontarMenuImpressoras();
        };
        _icone.ContextMenuStrip = menu;
        _icone.DoubleClick += (_, _) => AbrirHistorico();

        // captura o contexto da thread de UI para atualizar o icone com seguranca
        _ui = System.Threading.SynchronizationContext.Current ?? new System.Threading.SynchronizationContext();
        EstadoConexao.Instancia.Mudou += AoMudar;
        Atualizar();
    }

    private void AoMudar() => _ui.Post(_ => Atualizar(), null);

    private void Atualizar()
    {
        var est = EstadoConexao.Instancia;
        _icone.Icon = est.Status switch
        {
            StatusAgente.Conectado    => _verde,
            StatusAgente.Imprimindo   => _amarelo,
            StatusAgente.Desconectado => _vermelho,
            StatusAgente.ErroImpressao => _vermelho,
            StatusAgente.SemConfig     => _amarelo,
            _                          => _cinza
        };
        _icone.Text = est.Resumo();
    }

    /// <summary>Uma janela de historico so; se ja esta aberta, traz pra frente.</summary>
    private void AbrirHistorico()
    {
        if (_historico is { IsDisposed: false }) { _historico.Activate(); return; }
        _historico = new FormHistorico();
        _historico.FormClosed += (_, _) => _historico = null;
        _historico.Show();
        _historico.Activate();
    }

    /// <summary>Submenu com as impressoras do Windows; a atual vem marcada. Clicou, trocou.</summary>
    private void MontarMenuImpressoras()
    {
        _itImpressora.DropDownItems.Clear();
        var atual = EstadoConexao.Instancia.Config?.Impressora ?? "";

        var padrao = new ToolStripMenuItem("(Padrao do Windows)") { Checked = atual.Length == 0 };
        padrao.Click += (_, _) => TrocarImpressora("");
        _itImpressora.DropDownItems.Add(padrao);
        _itImpressora.DropDownItems.Add(new ToolStripSeparator());

        foreach (string nome in PrinterSettings.InstalledPrinters)
        {
            var it = new ToolStripMenuItem(nome)
            { Checked = string.Equals(nome, atual, StringComparison.OrdinalIgnoreCase) };
            var alvo = nome;                       // copia para o closure
            it.Click += (_, _) => TrocarImpressora(alvo);
            _itImpressora.DropDownItems.Add(it);
        }
    }

    private void TrocarImpressora(string nome)
    {
        var (ok, erro) = EstadoConexao.Instancia.TrocarImpressora(nome);
        var texto = ok
            ? $"Agora imprimindo em: {(nome.Length == 0 ? "impressora padrao do Windows" : nome)}"
            : "Nao consegui gravar a impressora: " + erro;
        _icone.ShowBalloonTip(4000, "MSPrint", texto, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>Consulta o servidor fiscal e, se houver versao nova, atualiza na hora.</summary>
    private async Task BuscarAtualizacaoAsync()
    {
        _icone.ShowBalloonTip(3000, "MSPrint", "Procurando atualizacao...", ToolTipIcon.Info);
        var (info, erro) = await Atualizador.ConsultarAsync();
        if (info is null)
        {
            _icone.ShowBalloonTip(5000, "MSPrint", "Nao consegui consultar: " + erro, ToolTipIcon.Warning);
            return;
        }
        if (!Atualizador.EhMaisNova(info.Versao))
        {
            _icone.ShowBalloonTip(4000, "MSPrint", $"Ja esta na versao mais nova ({Versao.Atual}).", ToolTipIcon.Info);
            return;
        }
        var r = MessageBox.Show($"Versao {info.Versao} disponivel (voce tem a {Versao.Atual}).\n\n" +
                                "Atualizar agora? A impressao para por alguns segundos.",
                                "MSPrint", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes) return;

        var (ok, msg) = await Atualizador.AtualizarAsync();
        _icone.ShowBalloonTip(6000, "MSPrint", msg, ok ? ToolTipIcon.Info : ToolTipIcon.Error);
        if (ok) ExitThread();   // o agente novo ja subiu pela tarefa; este processo sai
    }

    /// <summary>Desenha um circulo colorido como icone (16x16), sem depender de arquivo .ico.</summary>
    private static Icon CriarIcone(Color cor)
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(cor);
            g.FillEllipse(b, 2, 2, 12, 12);
            using var caneta = new Pen(Color.FromArgb(60, 0, 0, 0));
            g.DrawEllipse(caneta, 2, 2, 12, 12);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icone.Visible = false;
            _icone.Dispose();
            _verde.Dispose(); _amarelo.Dispose(); _vermelho.Dispose(); _cinza.Dispose();
        }
        base.Dispose(disposing);
    }
}
