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
    // v1.10.0: so aparece quando o servidor recusou este computador (CNPJ+serie em uso em outro)
    private readonly ToolStripMenuItem _itAssumir = new("Usar este CNPJ neste computador...") { Visible = false };
    private StatusAgente _statusAnterior = StatusAgente.Iniciando;
    private FormHistorico? _historico;
    private FormAjustes? _ajustes;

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
        _itAssumir.Click += (_, _) => Assumir();
        menu.Items.Add(_itAssumir);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Sincronizar agora", null, (_, _) => Sincronizar());
        menu.Items.Add("Historico de impressao...", null, (_, _) => AbrirHistorico());
        menu.Items.Add(_itImpressora);                       // submenu montado ao abrir o menu
        menu.Items.Add("Ajustes de impressao (margens)...", null, (_, _) => AbrirAjustes());
        // v1.9.1 (pedido do dono): abrir a tela de configuracao por aqui, sem ter de achar o MSPrint.exe
        menu.Items.Add("Configuracoes (CNPJ, serie, servidor)...", null, (_, _) => AbrirConfiguracoes());
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("Buscar atualizacao...", null, async (_, _) => await BuscarAtualizacaoAsync());
        menu.Items.Add("Abrir pasta de logs", null, (_, _) =>
        {
            try { System.Diagnostics.Process.Start("explorer.exe", @"C:\MaisSistem\MSPrint\logs"); } catch { }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Fechar o MSPrint", null, (_, _) => Fechar());

        // status e lista de impressoras sao montados na hora de abrir (sempre atuais)
        menu.Opening += (_, _) =>
        {
            _itStatus.Text = EstadoConexao.Instancia.Resumo().Replace("\n", "  |  ");
            _itAssumir.Visible = EstadoConexao.Instancia.Status == StatusAgente.EmUsoEmOutro;
            MontarMenuImpressoras();
        };
        _icone.ContextMenuStrip = menu;
        _icone.DoubleClick += (_, _) => AbrirHistorico();

        // captura o contexto da thread de UI para atualizar o icone com seguranca
        _ui = System.Threading.SynchronizationContext.Current ?? new System.Threading.SynchronizationContext();
        EstadoConexao.Instancia.Mudou += AoMudar;
        // v1.9.0: a atualização automática já subiu a versão nova — este processo sai sem perguntar nada
        EstadoConexao.Instancia.EncerramentoPedido += () => _ui.Post(_ => { _icone.Visible = false; ExitThread(); }, null);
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
            StatusAgente.EmUsoEmOutro  => _vermelho,
            _                          => _cinza
        };
        _icone.Text = est.Resumo();

        // v1.10.0: avisa UMA vez ao entrar no estado (a cada nova tentativa recusada nao repete)
        if (est.Status == StatusAgente.EmUsoEmOutro && _statusAnterior != StatusAgente.EmUsoEmOutro)
            _icone.ShowBalloonTip(15000, "MSPrint - CNPJ em uso em outro computador",
                $"Este CNPJ e serie ja estao em uso no computador {est.OutroComputador}. Este computador NAO imprime.\n" +
                "Para usar aqui: clique no icone com o botao direito > 'Usar este CNPJ neste computador'.", ToolTipIcon.Warning);
        // o verde pisca por um instante a cada tentativa recusada: nao conta como "saiu do estado"
        if (est.Status != StatusAgente.Conectado || _statusAnterior != StatusAgente.EmUsoEmOutro) _statusAnterior = est.Status;
    }

    /// <summary>
    /// v1.10.0: transfere o CNPJ+serie para ESTE computador. Confirma antes: o outro para de imprimir.
    /// </summary>
    private void Assumir()
    {
        var outro = EstadoConexao.Instancia.OutroComputador;
        var r = MessageBox.Show(
            $"Este CNPJ e serie estao em uso no computador {outro}.\n\n" +
            $"Usar NESTE computador? O computador {outro} sera desligado do servidor e deixa de imprimir os cupons " +
            "(la aparece o aviso de que o acesso foi transferido).\n\n" +
            "Se os dois precisam imprimir, cancele e configure uma SERIE diferente em um deles.",
            "MSPrint", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (r != DialogResult.Yes) return;
        _statusAnterior = StatusAgente.Iniciando;          // se for recusado de novo, avisa de novo
        EstadoConexao.Instancia.PedirAssumir();
        _icone.ShowBalloonTip(4000, "MSPrint", "Transferindo o acesso para este computador...", ToolTipIcon.Info);
    }

    /// <summary>Reconecta ao servidor na hora (cupons pendentes deste caixa vêm em seguida).</summary>
    private void Sincronizar()
    {
        var (ok, msg) = EstadoConexao.Instancia.PedirSincronizacao();
        _icone.ShowBalloonTip(4000, "MSPrint", msg, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
    }

    /// <summary>Tela de margens/largura/escala; edita a config VIVA (vale no próximo cupom).</summary>
    /// <summary>
    /// v1.9.1: abre a tela de configuracao/instalacao. Vai em OUTRO processo (o mesmo exe, sem
    /// argumento) de proposito: o botao Instalar dela encerra o agente em execucao para subir com a
    /// configuracao nova - se a janela morasse neste processo, fecharia a si mesma no meio.
    /// </summary>
    private void AbrirConfiguracoes()
    {
        try
        {
            var exe = Instalacao.ExeAtual;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
        }
        catch (Exception ex)
        {
            _icone.ShowBalloonTip(5000, "MSPrint", "Nao consegui abrir as configuracoes: " + ex.Message, ToolTipIcon.Warning);
        }
    }

    private void AbrirAjustes()
    {
        if (_ajustes is { IsDisposed: false }) { _ajustes.Activate(); return; }
        var ini = EstadoConexao.Instancia.IniPath;
        _ajustes = new FormAjustes(ini, EstadoConexao.Instancia.Config);
        _ajustes.FormClosed += (_, _) => _ajustes = null;
        _ajustes.Show();
        _ajustes.Activate();
    }

    /// <summary>
    /// Sai do agente pela bandeja (pedido do dono). Confirma antes: sem o agente, este caixa
    /// não imprime — os cupons ficam guardados no servidor e saem quando o MSPrint voltar.
    /// </summary>
    private void Fechar()
    {
        var r = MessageBox.Show(
            "Fechar o MSPrint?\n\nEnquanto estiver fechado, os cupons deste caixa NAO saem na impressora " +
            "(ficam guardados no servidor e imprimem quando ele abrir de novo).\n\n" +
            "Para abrir de novo: abra o MSPrint.exe e clique em 'Iniciar MSPrint', ou reinicie o Windows.",
            "MSPrint", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (r != DialogResult.Yes) return;
        _icone.Visible = false;
        ExitThread();   // Program.RodarAgente para o host (conexão) e o processo termina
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

        // v1.9.0: mesmo caminho da atualização automática — troca o programa e sobe o novo sem pedir
        // permissão do Windows (a tarefa agendada já aponta para este exe; não precisa registrar de novo)
        var (ok, msg) = await Atualizador.AtualizarSemElevarAsync(() => EstadoConexao.Instancia.Imprimindo);
        _icone.ShowBalloonTip(6000, "MSPrint", msg, ok ? ToolTipIcon.Info : ToolTipIcon.Error);
        if (ok) { _icone.Visible = false; ExitThread(); }   // o agente novo está esperando este processo sair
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
