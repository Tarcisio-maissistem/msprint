using System.Drawing;
using System.Windows.Forms;

namespace MSPrintAgent;

/// <summary>
/// Icone na bandeja do Windows (systray) mostrando o status pro usuario da loja.
/// Verde = conectado/ok, Amarelo = imprimindo/atencao, Vermelho = sem conexao/erro.
/// Roda na thread de UI; recebe as mudancas de EstadoConexao e atualiza com seguranca.
/// </summary>
public sealed class BandejaIcone : ApplicationContext
{
    private readonly NotifyIcon _icone;
    private readonly Icon _verde, _amarelo, _vermelho, _cinza;
    private readonly System.Threading.SynchronizationContext _ui;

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

        // menu de clique-direito: so informacao + sair (o servico normalmente nao se fecha)
        var menu = new ContextMenuStrip();
        var itStatus = new ToolStripMenuItem("Status") { Enabled = false };
        menu.Items.Add(itStatus);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Abrir pasta de logs", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", @"C:\MaisSistem\MSPrint\logs"); } catch { }
        });
        menu.Opening += (_, _) => itStatus.Text = EstadoConexao.Instancia.Resumo().Replace("\n", "  |  ");
        _icone.ContextMenuStrip = menu;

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
