using System.Drawing.Printing;
using System.Text;
using System.Windows.Forms;

namespace MSPrintAgent;

/// <summary>
/// Janela do instalador do terminal. O tecnico digita o CNPJ, escolhe a impressora,
/// clica Instalar e pronto: grava o MSClient.ini, cria os atalhos NF-e e PDV,
/// registra a tarefa de logon do agente e o sobe.
/// </summary>
public sealed class FormConfig : Form
{
    private string _ini = "";

    private readonly TextBox _cnpj   = new();
    private readonly TextBox _serie  = new() { Text = "001" };   // caixa 1 e o padrao
    private readonly TextBox _modelo = new() { Text = "65" };
    private readonly TextBox _servidor = new() { Text = "fiscal.maissistem.com.br" };
    private readonly TextBox _porta  = new() { Text = "3011" };
    private readonly ComboBox _impressora = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _status = new();
    private readonly Button _btAtualizar = new() { Text = "Atualizar" };

    public FormConfig()
    {
        Text = "MSPrint - Instalar terminal";
        try { Icon = Icon.ExtractAssociatedIcon(Instalacao.ExeAtual); } catch { /* sem ícone, tudo bem */ }
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(450, 452);

        int x1 = 20, x2 = 155, w = 275, y = 20, h = 26, dy = 38;

        AddLabel("CNPJ da loja:", x1, y + 3);
        _cnpj.SetBounds(x2, y, w, h); _cnpj.MaxLength = 18; Controls.Add(_cnpj); y += dy;
        _cnpj.TextChanged += (_, _) => AplicarMascaraCnpj();   // v1.9.1: 00.000.000/0000-00 enquanto digita

        AddLabel("Serie (caixa):", x1, y + 3);
        _serie.SetBounds(x2, y, 80, h); _serie.MaxLength = 3; Controls.Add(_serie);
        AddLabel("Modelo:", x2 + 105, y + 3);
        _modelo.SetBounds(x2 + 170, y, 55, h); _modelo.MaxLength = 2; Controls.Add(_modelo); y += dy;

        AddLabel("Impressora:", x1, y + 3);
        _impressora.SetBounds(x2, y, w, h); Controls.Add(_impressora); y += dy;

        AddLabel("Servidor:", x1, y + 3);
        _servidor.SetBounds(x2, y, w, h); Controls.Add(_servidor); y += dy;

        AddLabel("Porta:", x1, y + 3);
        _porta.SetBounds(x2, y, 80, h); Controls.Add(_porta); y += dy + 6;

        var btTeste = new Button { Text = "Imprimir teste", Left = x1, Top = y, Width = 130, Height = 30 };
        btTeste.Click += (_, _) => ImprimirTeste();
        Controls.Add(btTeste);

        var btInstalar = new Button { Text = "Instalar", Left = x1 + 145, Top = y, Width = 140, Height = 32, Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
        btInstalar.Click += (_, _) => Instalar();
        Controls.Add(btInstalar);

        var btFechar = new Button { Text = "Fechar", Left = x1 + 300, Top = y, Width = 100, Height = 30 };
        btFechar.Click += (_, _) => Close();
        Controls.Add(btFechar);
        y += 42;

        // v1.6.0: calibrar margens daqui também, e religar o agente se alguém fechou pela bandeja
        var btAjustes = new Button { Text = "Ajustes de impressao", Left = x1, Top = y, Width = 185, Height = 30 };
        btAjustes.Click += (_, _) =>
        {
            if (!File.Exists(Instalacao.IniInstalado)) { Erro("Instale o terminal primeiro."); return; }
            using var f = new FormAjustes(Instalacao.IniInstalado);
            f.ShowDialog(this);
        };
        Controls.Add(btAjustes);

        var btIniciar = new Button { Text = "Iniciar MSPrint", Left = x1 + 200, Top = y, Width = 200, Height = 30 };
        btIniciar.Click += (_, _) =>
        {
            if (!File.Exists(Instalacao.ExeInstalado)) { Erro("Instale o terminal primeiro."); return; }
            Instalacao.IniciarAgora();   // roda a tarefa de logon: agente sobe na bandeja (instancia unica)
            Ok("MSPrint iniciado - confira a bolinha na bandeja (verde = conectado).");
        };
        Controls.Add(btIniciar);
        y += 46;

        _status.SetBounds(x1, y, 410, 46); _status.ForeColor = Color.DimGray;
        _status.Text = "Preencha o CNPJ, a serie e escolha a impressora. Depois clique Instalar.";
        Controls.Add(_status);
        y += 52;

        // ---- rodape: versao que esta instalada + botao de atualizar pelo servidor fiscal ----
        Controls.Add(new Label
        {
            Text = $"MSPrint {Versao.Atual}", Left = x1, Top = y + 7, AutoSize = true, ForeColor = Color.Gray
        });
        _btAtualizar.SetBounds(x1 + 300, y, 100, 28);
        _btAtualizar.Click += async (_, _) => await AtualizarAsync();
        Controls.Add(_btAtualizar);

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

    private void CarregarIniSeExistir()
    {
        // le a config JA INSTALADA (C:\MaisSistem\MSPrint), nao a da pasta do instalador
        _ini = Instalacao.IniInstalado;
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
                        _impressora.SelectedIndex = idx >= 0 ? idx : _impressora.Items.Add(v);
                    }
                    break;
            }
        }
    }

    private string ImpressoraEscolhida()
        => _impressora.SelectedIndex <= 0 ? "" : _impressora.SelectedItem!.ToString()!;

    private static string SoDigitos(string s) => MascaraCnpj.SoDigitos(s);

    private bool _mascarando;   // evita reentrar no TextChanged ao regravar o texto formatado

    /// <summary>v1.9.1: reescreve o campo no formato do CNPJ e devolve o cursor ao mesmo dígito.</summary>
    private void AplicarMascaraCnpj()
    {
        if (_mascarando) return;
        var atual = _cnpj.Text;
        var formatado = MascaraCnpj.Formatar(atual);
        if (formatado == atual) return;
        int cursor = Math.Min(_cnpj.SelectionStart, atual.Length);
        int digitosAntes = MascaraCnpj.SoDigitos(atual[..cursor]).Length;
        _mascarando = true;
        try
        {
            _cnpj.Text = formatado;
            _cnpj.SelectionStart = MascaraCnpj.PosicaoDoCursor(formatado, digitosAntes);
        }
        finally { _mascarando = false; }
    }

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

            // Avisa ANTES de "enviar com sucesso" para uma impressora que nao poe papel para fora
            // (Print to PDF, offline, sem papel) - senao o instalador da falso positivo.
            var efetiva = string.IsNullOrEmpty(alvo) ? doc.PrinterSettings.PrinterName : alvo;
            var info = StatusImpressora.Consultar(efetiva);
            if (info is not null)
            {
                if (info.EhVirtual())
                {
                    Erro($"'{info.Nome}' e uma impressora VIRTUAL (porta {info.Porta}) - o cupom vira arquivo, nao papel.\r\n"
                       + "Escolha a impressora termica no campo Impressora.");
                    return;
                }
                if (info.MotivoBloqueio() is { } motivo) { Erro($"A impressora nao esta pronta: {motivo}."); return; }
            }
            doc.PrintPage += (_, e) =>
            {
                using var f = new Font("Consolas", 10);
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
            Ok("Teste enviado. Confira se saiu o papel na impressora.");
        }
        catch (Exception ex) { Erro("Falha no teste: " + ex.Message); }
    }

    private void Instalar()
    {
        if (!Validar(out var cnpj)) return;
        try
        {
            // 0) o programa mora em C:\MaisSistem\MSPrint - copia o exe pra la (renomeando o antigo,
            //    se houver) e guarda o .ini anterior como .bak. O instalador pode ter sido aberto de
            //    qualquer pasta; nada fica onde ele foi executado.
            if (!Instalacao.CopiarParaPastaInstalacao()) { Erro(Instalacao.UltimoErro); return; }
            _ini = Instalacao.IniInstalado;
            if (File.Exists(_ini))
                File.Copy(_ini, _ini + $".bak-{DateTime.Now:yyyyMMdd-HHmm}", overwrite: true);

            // 1) grava o MSClient.ini com os valores da tela. Parte do .ini que já existe (se houver)
            //    para NÃO zerar a calibração de margens/escala nem a urlAtualizacao ao reinstalar.
            var cfg = AgentConfig.Load(_ini);
            cfg.IpServidor = _servidor.Text.Trim();
            cfg.Port = int.Parse(_porta.Text.Trim());
            cfg.Cnpj = cnpj;
            cfg.Serie = SoDigitos(_serie.Text).PadLeft(3, '0');
            cfg.Modelo = _modelo.Text.Trim().Length > 0 ? _modelo.Text.Trim() : "65";
            cfg.Impressora = ImpressoraEscolhida();
            cfg.Save(_ini);

            // 2) atalhos NF-e e PDV na area de trabalho
            Instalacao.CriarAtalhos();

            Info("Instalando... aceite a permissao de administrador se aparecer.");
            Application.DoEvents();

            // 3) registra a tarefa de logon + sobe o agente (eleva se preciso)
            bool ok = Instalacao.RegistrarElevandoSePreciso();

            if (ok)
                Ok($"Instalado em {Instalacao.PastaInstalacao}. O icone do MSPrint (bolinha) aparece na bandeja - verde = conectado.\nAtalhos NF-e e PDV criados na area de trabalho. Este instalador ja pode ser apagado.");
            else
                Erro("Falha ao registrar a tarefa. " + Instalacao.UltimoErro);
        }
        catch (UnauthorizedAccessException)
        {
            Erro($"Sem permissao para gravar em {Instalacao.PastaInstalacao}. Rode este instalador como Administrador.");
        }
        catch (Exception ex) { Erro("Falha ao instalar: " + ex.Message); }
    }

    /// <summary>
    /// Botao Atualizar do rodape: consulta o servidor fiscal, e se houver versao nova baixa,
    /// troca o exe e re-registra a tarefa. Sem versao nova, so avisa - nao mexe em nada.
    /// </summary>
    private async Task AtualizarAsync()
    {
        _btAtualizar.Enabled = false;
        try
        {
            Info("Procurando atualizacao no servidor...");
            var (info, erro) = await Atualizador.ConsultarAsync();
            if (info is null) { Erro("Nao consegui consultar o servidor: " + erro); return; }

            if (!Atualizador.EhMaisNova(info.Versao)) { Ok($"Ja esta na versao mais nova ({Versao.Atual})."); return; }

            var r = MessageBox.Show(
                $"Versao {info.Versao} disponivel (voce tem a {Versao.Atual}).\n\nAtualizar agora?",
                "MSPrint", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) { Info("Atualizacao cancelada."); return; }

            var progresso = new Progress<string>(txt => { Info(txt); Application.DoEvents(); });
            var (feito, msg) = await Atualizador.AtualizarAsync(progresso);
            if (feito)
            {
                Ok(msg + " Feche esta janela.");
                MessageBox.Show(msg, "MSPrint", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();   // este exe ja foi substituido; a janela nao continua na versao velha
            }
            else Erro(msg);
        }
        catch (Exception ex) { Erro("Falha ao atualizar: " + ex.Message); }
        finally { _btAtualizar.Enabled = true; }
    }

    private void Ok(string m)   { _status.ForeColor = Color.SeaGreen;  _status.Text = m; }
    private void Info(string m) { _status.ForeColor = Color.DimGray;   _status.Text = m; }
    private void Erro(string m) { _status.ForeColor = Color.Firebrick; _status.Text = m; }
}
