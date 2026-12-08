using System.Text;

namespace MSPrintAgent;

/// <summary>
/// Lê e grava o MSClient.ini — MESMO formato do sistema antigo, para migração sem atrito.
/// Campos: ipServidor, port, cnpj, serie, modelo, impressora, margemTopo, margemEsq, margemDir,
/// larguraUtil, escala, urlAtualizacao. Margens e largura em MILÍMETROS (v1.6.0).
/// </summary>
public sealed class AgentConfig
{
    // ipServidor agora aceita NOME (fiscal.maissistem.com.br), não só IP — imune a troca de IP
    public string IpServidor { get; set; } = "fiscal.maissistem.com.br";
    public int    Port       { get; set; } = 3001;
    public string Cnpj       { get; set; } = "";
    // 001 e a serie padrao do caixa 1 - a esmagadora maioria dos terminais (pedido do dono)
    public string Serie      { get; set; } = "001";  // <- a identidade do terminal
    public string Modelo     { get; set; } = "65";
    public string Impressora { get; set; } = "";   // vazio = impressora padrão do Windows
    // Margens em mm (v1.6.0: passaram a valer — antes eram lidas e ignoradas pelo motor)
    public int    MargemTopo { get; set; } = 0;
    public int    MargemEsq  { get; set; } = 0;
    public int    MargemDir  { get; set; } = 0;
    // Largura que a cabeça realmente imprime, em mm. 0 = automático (driver, com teto de 72 mm).
    // Calibra impressora cujo driver "mente" a área útil (Epson TM-T88V cortava a direita).
    public int    LarguraUtil { get; set; } = 0;
    // Escala de impressão (%). O cupom vem 80mm colado na borda; a térmica não imprime
    // até a borda física -> o último dígito da direita cortava. 96% encaixa o conteúdo
    // na área imprimível (margem dos dois lados). 100 = sem redução (comportamento antigo).
    public int    Escala     { get; set; } = 96;
    // v1.9.2: engrossa o traço fino do cupom-imagem. 0 = como o Emissor desenha (1 ponto),
    // 1 = traço vertical com 2 pontos, 2 = vertical e horizontal. Térmica fraca apaga o traço de 1 ponto.
    // Padrão 2: aprovado pelo dono no papel (G250) em 12/11.
    public int    Reforco    { get; set; } = 2;
    // De onde o botao Atualizar busca a versao nova. Default = servidor fiscal; da para apontar
    // para outro host (homologacao/contingencia) so editando o .ini, sem recompilar.
    public string UrlAtualizacao { get; set; } = "https://fiscal.maissistem.com.br/downloads/";
    // v1.9.0: o agente se atualiza sozinho (consulta periódica + pedido do servidor). 0 no .ini desliga
    // (terminal de homologação, ou loja que precise ficar travada numa versão).
    public bool   AtualizacaoAutomatica { get; set; } = true;

    // A "trinca" que identifica o terminal para o servidor. É o que a chave da NF-e carrega.
    public string Trinca => $"{Cnpj}|{Modelo}|{Serie}";

    private const string Secao = "[Configuracoes]";

    /// <summary>Lê o .ini. Se não existir, devolve config padrão (o app de configuração preenche depois).</summary>
    public static AgentConfig Load(string caminho)
    {
        var cfg = new AgentConfig();
        if (!File.Exists(caminho)) return cfg;

        foreach (var linhaBruta in File.ReadAllLines(caminho, Encoding.UTF8))
        {
            var linha = linhaBruta.Trim();
            // ignora seção, vazias e comentários (; ou #)
            if (linha.Length == 0 || linha.StartsWith('[') || linha.StartsWith(';') || linha.StartsWith('#'))
                continue;

            var i = linha.IndexOf('=');
            if (i <= 0) continue;

            var chave = linha[..i].Trim().ToLowerInvariant();
            // remove comentário no fim do valor (ex.: "impressora=   ; padrão")
            var valor = linha[(i + 1)..];
            var pc = valor.IndexOf(';');
            if (pc >= 0) valor = valor[..pc];
            valor = valor.Trim();

            switch (chave)
            {
                case "ipservidor": cfg.IpServidor = valor; break;
                case "port":       if (int.TryParse(valor, out var p)) cfg.Port = p; break;
                case "cnpj":       cfg.Cnpj = valor; break;
                case "serie":      cfg.Serie = valor; break;
                case "modelo":     cfg.Modelo = valor; break;
                case "impressora": cfg.Impressora = valor; break;
                case "margemtopo": if (int.TryParse(valor, out var mt)) cfg.MargemTopo = Math.Clamp(mt, 0, 20); break;
                case "margemesq":  if (int.TryParse(valor, out var me)) cfg.MargemEsq = Math.Clamp(me, 0, 20); break;
                case "margemdir":  if (int.TryParse(valor, out var md)) cfg.MargemDir = Math.Clamp(md, 0, 20); break;
                case "largurautil": if (int.TryParse(valor, out var lu) && (lu == 0 || lu is >= 40 and <= 80)) cfg.LarguraUtil = lu; break;
                case "escala":     if (int.TryParse(valor, out var es) && es is >= 50 and <= 100) cfg.Escala = es; break;
                case "reforco":    if (int.TryParse(valor, out var rf)) cfg.Reforco = Math.Clamp(rf, 0, CupomImagem.ReforcoMax); break;
                case "urlatualizacao": if (valor.Length > 0) cfg.UrlAtualizacao = valor.EndsWith('/') ? valor : valor + "/"; break;
                case "atualizacaoautomatica": cfg.AtualizacaoAutomatica = valor != "0"; break;
            }
        }
        return cfg;
    }

    /// <summary>Grava o .ini no mesmo formato — usado pelo app de configuração.</summary>
    public void Save(string caminho)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Secao);
        sb.AppendLine($"ipServidor = {IpServidor}");
        sb.AppendLine($"port       = {Port}");
        sb.AppendLine($"cnpj       = {Cnpj}");
        sb.AppendLine($"serie      = {Serie}");
        sb.AppendLine($"modelo     = {Modelo}");
        sb.AppendLine($"impressora = {Impressora}");
        sb.AppendLine($"margemTopo = {MargemTopo}");
        sb.AppendLine($"margemEsq  = {MargemEsq}");
        sb.AppendLine($"margemDir  = {MargemDir}");
        sb.AppendLine($"larguraUtil = {LarguraUtil}");
        sb.AppendLine($"escala     = {Escala}");
        sb.AppendLine($"reforco    = {Reforco}");
        sb.AppendLine($"urlAtualizacao = {UrlAtualizacao}");
        sb.AppendLine($"atualizacaoAutomatica = {(AtualizacaoAutomatica ? 1 : 0)}");
        File.WriteAllText(caminho, sb.ToString(), new UTF8Encoding(false)); // sem BOM
    }

    // Data do .ini que já está aplicada nesta instância (para recarregar ajustes gravados por fora)
    private DateTime _iniLidoEm = DateTime.MinValue;

    /// <summary>
    /// Se o .ini mudou desde a última leitura (ex.: "Ajustes de impressão" salvo pelo instalador,
    /// que é outro processo), copia impressora/margens/largura/escala para ESTA instância — o
    /// próximo cupom já sai calibrado, sem reiniciar o agente. Identidade (cnpj/série) não muda aqui.
    /// </summary>
    public void RecarregarAjustesSeMudou(string caminho)
    {
        try
        {
            if (string.IsNullOrEmpty(caminho) || !File.Exists(caminho)) return;
            var quando = File.GetLastWriteTimeUtc(caminho);
            if (quando == _iniLidoEm) return;
            var novo = Load(caminho);
            Impressora = novo.Impressora;
            MargemTopo = novo.MargemTopo; MargemEsq = novo.MargemEsq; MargemDir = novo.MargemDir;
            LarguraUtil = novo.LarguraUtil; Escala = novo.Escala; Reforco = novo.Reforco;
            _iniLidoEm = quando;
        }
        catch { /* .ini em gravação: usa o que já tem e tenta no próximo cupom */ }
    }

    /// <summary>Valida o mínimo para operar. Série vazia = terminal sem identidade, não conecta.</summary>
    public bool EhValida(out string motivo)
    {
        if (string.IsNullOrWhiteSpace(IpServidor)) { motivo = "ipServidor vazio"; return false; }
        if (string.IsNullOrWhiteSpace(Cnpj))       { motivo = "cnpj vazio"; return false; }
        if (string.IsNullOrWhiteSpace(Serie))      { motivo = "serie vazia — o terminal precisa de uma série para receber cupons"; return false; }
        if (Port is <= 0 or > 65535)               { motivo = "port inválida"; return false; }
        motivo = "";
        return true;
    }
}
