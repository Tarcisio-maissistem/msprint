using System.Diagnostics;
using System.Drawing.Printing;
using System.Text;
using System.Windows.Forms;

namespace MSPrintConfig;

/// <summary>
/// Instalador/configurador do terminal MSPrint com janela.
/// O tecnico digita o CNPJ, a serie e escolhe a impressora; clica Instalar e pronto:
/// grava o MSClient.ini e registra a tarefa de logon do agente.
/// </summary>
public sealed class FormConfig : Form
{
    private readonly string _dir  = AppContext.BaseDirectory;
    private readonly string _exe;
    private readonly string _ini;
    private readonly string _instalador;

    private readonly TextBox _cnpj   = new();
    private readonly TextBox _serie  = new();
    private readonly TextBox _modelo = new() { Text = "65" };
    private readonly TextBox _servidor = new() { Text = "fiscal.maissistem.com.br" };
    private readonly TextBox _porta  = new() { Text = "3011" };
    private readonly ComboBox _impressora = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _status = new();

    public FormConfig()
    {
        _exe        = Path.Combine(_dir, "MSPrintAgent.exe");
        _ini        = Path.Combine(_dir, "MSClient.ini");
        _instalador = Path.Combine(_dir, "instalar-agent.ps1");

        Text = "MSPrint - Instalar terminal";
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 360);

        int x1 = 20, x2 = 150, w = 270, y = 20, h = 26, dy = 38;

        AddLabel("CNPJ da loja:", x1, y + 3);
        _cnpj.SetBounds(x2, y, w, h); _cnpj.MaxLength = 18; Controls.Add(_cnpj); y += dy;

        AddLabel("Serie (caixa):", x1, y + 3);
        _serie.SetBounds(x2, y, 80, h); _serie.MaxLength = 3; Controls.Add(_serie);
        AddLabel("Modelo:", x2 + 100, y + 3);
        _modelo.SetBounds(x2 + 160, y, 60, h); _modelo.MaxLength = 2; Controls.Add(_modelo); y += dy;

        AddLabel("Impressora:", x1, y + 3);
        _impressora.SetBounds(x2, y, w, h); Controls.Add(_impressora); y += dy;

        AddLabel("Servidor:", x1, y + 3);
        _servidor.SetBounds(x2, y, w, h); Controls.Add(_servidor); y += dy;

        AddLabel("Porta:", x1, y + 3);
        _porta.SetBounds(x2, y, 80, h); Controls.Add(_porta); y += dy + 6;

        var btTeste = new Button { Text = "Imprimir teste", Left = x1, Top = y, Width = 130, Height = 30 };
        btTeste.Click += (_, _) => ImprimirTeste();
        Controls.Add(btTeste);

        var btInstalar = new Button { Text = "Instalar", Left = x1 + 150, Top = y, Width = 130, Height = 32, Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        btInstalar.Click += (_, _) => Instalar();
        Controls.Add(btInstalar);

        var btFechar = new Button { Text = "Fechar", Left = x1 + 300, Top = y, Width = 90, Height = 30 };
        btFechar.Click += (_, _) => Close();
        Controls.Add(btFechar);
        y += 46;

        _status.SetBounds(x1, y, 400, 40); _status.ForeColor = Color.DimGray;
        _status.Text = "Preencha o CNPJ, a serie e escolha a impressora.";
        Controls.Add(_status);

        CarregarImpressoras();
        CarregarIniSeExistir();
    }

    private void AddLabel(string txt, int left, int top)
        => Controls.Add(new Label { Text = txt, Left = left, Top = top, AutoSize = true });

    private void CarregarImpressoras()
    {
        _impressora.Items.Add("(Padrao do Windows)");
        foreach (string p in PrinterSettings.InstalledPrinters) _impressora.Items.Add(p);
        _impressora.SelectedIndex = 0;
    }

    /// <summary>Se ja existe MSClient.ini, pre-carrega os campos (reconfiguracao).</summary>
    private void CarregarIniSeExistir()
    {
        if (!File.Exists(_ini)) return;
        foreach (var bruta in File.ReadAllLines(_ini, Encoding.UTF8))
        {
            var l = bruta.Trim();
            var i = l.IndexOf('=');
            if (l.StartsWith('[') || i <= 0) continue;
            var k = l[..i].Trim().ToLowerInvariant();
            var v = l[(i + 1)..]; var pc = v.IndexOf(';'); if (pc >= 0) v = v[..pc]; v = v.Trim();
            switch (k)
            {
                case "cnpj": _cnpj.Text = v; break;
                case "serie": _serie.Text = v; break;
                case "modelo": if (v.Length > 0) _modelo.Text = v; break;
                case "ipservidor": if (v.Length > 0) _servidor.Text = v; break;
                case "port": if (v.Length > 0) _porta.Text = v; break;
                case "impressora":
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        var idx = _impressora.Items.IndexOf(v);
                        _impressora.SelectedIndex = idx >= 0 ? idx : (_impressora.Items.Add(v));
                    }
                    break;
            }
        }
    }

    private string ImpressoraEscolhida()
        => _impressora.SelectedIndex <= 0 ? "" : _impressora.SelectedItem!.ToString()!;

    private static string SoDigitos(string s)
        => new(s.Where(char.IsDigit).ToArray());

    private bool Validar(out string cnpj)
    {
        cnpj = SoDigitos(_cnpj.Text);
        if (cnpj.Length != 14) { Erro("CNPJ invalido - precisa de 14 digitos."); return false; }
        if (SoDigitos(_serie.Text).Length == 0) { Erro("Informe a serie do caixa (ex.: 001)."); return false; }
        if (!int.TryParse(_porta.Text.Trim(), out _)) { Erro("Porta invalida."); return false; }
        if (string.IsNullOrWhiteSpace(_servidor.Text)) { Erro("Informe o servidor."); return false; }
        return true;
    }

    private void ImprimirTeste()
    {
        var alvo = ImpressoraEscolhida();
        try
        {
            using var doc = new PrintDocument();
            if (!string.IsNullOrEmpty(alvo)) doc.PrinterSettings.PrinterName = alvo;
            if (!doc.PrinterSettings.IsValid) { Erro("Impressora invalida."); return; }
            doc.PrintPage += (_, e) =>
            {
                var f = new Font("Consolas", 10);
                var g = e.Graphics!;
                float yy = 6;
                void Linha(string t) { g.DrawString(t, f, Brushes.Black, 4, yy); yy += 18; }
                Linha("*** TESTE MSPRINT ***");
                Linha("Impressora: " + (string.IsNullOrEmpty(alvo) ? "padrao" : alvo));
                Linha("CNPJ: " + SoDigitos(_cnpj.Text));
                Linha("Serie: " + _serie.Text.Trim());
                Linha(DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));
                Linha("Se voce leu isso, imprimiu OK.");
                e.HasMorePages = false;
            };
            doc.Print();
            Ok("Teste enviado para a impressora. Confira se saiu o papel.");
        }
        catch (Exception ex) { Erro("Falha no teste: " + ex.Message); }
    }

    private void Instalar()
    {
        if (!Validar(out var cnpj)) return;
        if (!File.Exists(_exe)) { Erro("MSPrintAgent.exe nao esta nesta pasta."); return; }
        if (!File.Exists(_instalador)) { Erro("instalar-agent.ps1 nao esta nesta pasta."); return; }

        try
        {
            // 1) grava o MSClient.ini com os valores da tela
            var sb = new StringBuilder();
            sb.AppendLine("[Configuracoes]");
            sb.AppendLine($"ipServidor = {_servidor.Text.Trim()}");
            sb.AppendLine($"port       = {_porta.Text.Trim()}");
            sb.AppendLine($"cnpj       = {cnpj}");
            sb.AppendLine($"serie      = {SoDigitos(_serie.Text).PadLeft(3, '0')}");
            sb.AppendLine($"modelo     = {(_modelo.Text.Trim().Length > 0 ? _modelo.Text.Trim() : "65")}");
            sb.AppendLine($"impressora = {ImpressoraEscolhida()}");
            sb.AppendLine("margemTopo = 0");
            sb.AppendLine("margemEsq  = 0");
            File.WriteAllText(_ini, sb.ToString(), new UTF8Encoding(false));

            Info("Instalando...");
            Application.DoEvents();

            // 2) roda o instalador (registra a tarefa de logon + sobe o agente), sem janela
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{_instalador}\"",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = _dir
            };
            using var p = Process.Start(psi)!;
            var saida = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit();

            if (p.ExitCode == 0)
                Ok("Instalado! O icone do MSPrint (bola colorida) vai aparecer perto do relogio.\nVerde = conectado. Pode fechar.");
            else
                Erro("O instalador retornou erro. Detalhe: " + Resumir(saida));
        }
        catch (Exception ex) { Erro("Falha ao instalar: " + ex.Message); }
    }

    private static string Resumir(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 160 ? s[..160] : s;
    }

    private void Ok(string m)   { _status.ForeColor = Color.SeaGreen;  _status.Text = m; }
    private void Info(string m) { _status.ForeColor = Color.DimGray;   _status.Text = m; }
    private void Erro(string m) { _status.ForeColor = Color.Firebrick; _status.Text = m; }
}
