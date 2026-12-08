using System.Diagnostics;
using System.Windows.Forms;

namespace MSPrintAgent;

/// <summary>
/// Janela "Historico de impressao" aberta pelo icone da bandeja: mostra o que este terminal
/// imprimiu (hora, cupom, impressora, status) e deixa REIMPRIMIR o cupom selecionado -
/// e o pedido do balcao quando a via sai borrada ou o papel acaba no meio.
/// </summary>
public sealed class FormHistorico : Form
{
    private readonly ListView _lista = new();
    private readonly Button _btReimprimir = new() { Text = "Reimprimir", Width = 120, Height = 30 };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.DimGray };

    public FormHistorico()
    {
        Text = $"MSPrint {Versao.Atual} - Historico de impressao";
        try { Icon = Icon.ExtractAssociatedIcon(Instalacao.ExeAtual); } catch { }
        Font = new Font("Segoe UI", 9.5f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(720, 420);
        MinimumSize = new Size(560, 320);

        _lista.SetBounds(12, 12, 696, 340);
        _lista.View = View.Details;
        _lista.FullRowSelect = true;
        _lista.MultiSelect = false;
        _lista.GridLines = true;
        _lista.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _lista.Columns.Add("Quando", 140);
        _lista.Columns.Add("Cupom", 150);
        _lista.Columns.Add("Impressora", 220);
        _lista.Columns.Add("Status", 70);
        _lista.Columns.Add("Observacao", 110);
        _lista.SelectedIndexChanged += (_, _) => AtualizarBotao();
        Controls.Add(_lista);

        _btReimprimir.SetBounds(12, 364, 120, 30);
        _btReimprimir.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        _btReimprimir.Enabled = false;
        _btReimprimir.Click += async (_, _) => await ReimprimirAsync();
        Controls.Add(_btReimprimir);

        var btPasta = new Button { Text = "Abrir pasta", Left = 144, Top = 364, Width = 110, Height = 30,
                                   Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        btPasta.Click += (_, _) => { try { Process.Start("explorer.exe", HistoricoImpressao.Pasta); } catch { } };
        Controls.Add(btPasta);

        var btFechar = new Button { Text = "Fechar", Left = 598, Top = 364, Width = 110, Height = 30,
                                    Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        btFechar.Click += (_, _) => Close();
        Controls.Add(btFechar);

        _status.SetBounds(264, 371, 320, 20);
        _status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        Controls.Add(_status);

        Carregar();
        // impressao nova enquanto a janela esta aberta -> lista se atualiza sozinha
        HistoricoImpressao.Instancia.Mudou += AoMudar;
        FormClosed += (_, _) => HistoricoImpressao.Instancia.Mudou -= AoMudar;
    }

    private void AoMudar()
    {
        if (IsDisposed) return;
        try { BeginInvoke(new Action(Carregar)); } catch { }
    }

    private void Carregar()
    {
        _lista.BeginUpdate();
        _lista.Items.Clear();
        foreach (var i in HistoricoImpressao.Instancia.Ultimos())
        {
            var linha = new ListViewItem(i.Quando.ToString("dd/MM/yyyy HH:mm:ss")) { Tag = i };
            linha.SubItems.Add(i.CupomId);
            linha.SubItems.Add(i.Impressora);
            linha.SubItems.Add(i.Ok ? "OK" : "FALHA");
            linha.SubItems.Add(i.Motivo);
            if (!i.Ok) linha.ForeColor = Color.Firebrick;
            _lista.Items.Add(linha);
        }
        _lista.EndUpdate();
        _status.Text = _lista.Items.Count == 0
            ? "Nenhuma impressao registrada ainda."
            : $"{_lista.Items.Count} impressao(oes). So os cupons recentes podem ser reimpressos.";
        AtualizarBotao();
    }

    private HistoricoImpressao.Item? Selecionado()
        => _lista.SelectedItems.Count == 0 ? null : _lista.SelectedItems[0].Tag as HistoricoImpressao.Item;

    // so habilita se o PDF daquele cupom ainda esta guardado no disco
    private void AtualizarBotao()
    {
        var i = Selecionado();
        _btReimprimir.Enabled = i?.Pdf is not null && File.Exists(i.Pdf);
    }

    private async Task ReimprimirAsync()
    {
        var item = Selecionado();
        if (item?.Pdf is null || !File.Exists(item.Pdf)) return;

        _btReimprimir.Enabled = false;
        _status.ForeColor = Color.DimGray;
        _status.Text = $"reimprimindo {item.CupomId}...";
        try
        {
            var cfg = EstadoConexao.Instancia.Config ?? new AgentConfig();
            var impressora = new Impressora(cfg);
            var pdf = await File.ReadAllBytesAsync(item.Pdf);
            var (ok, motivo, _) = await impressora.ImprimirAsync(pdf, item.CupomId + "-re", CancellationToken.None);
            // a reimpressao entra no historico como qualquer outra (sem duplicar o PDF guardado)
            HistoricoImpressao.Instancia.Registrar(item.CupomId + " (2a via)", impressora.NomeEfetivo(), ok, motivo, null);
            _status.ForeColor = ok ? Color.SeaGreen : Color.Firebrick;
            _status.Text = ok ? (motivo.Length == 0 ? "reimpresso." : "enviado: " + motivo) : "falhou: " + motivo;
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "falhou: " + ex.Message;
        }
        finally { AtualizarBotao(); }
    }
}
