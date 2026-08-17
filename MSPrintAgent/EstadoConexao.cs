namespace MSPrintAgent;

/// <summary>Situacao do agente, refletida no icone da bandeja.</summary>
public enum StatusAgente
{
    Iniciando,        // subindo
    SemConfig,        // .ini incompleto (falta cnpj/serie)
    Desconectado,     // sem servidor (tentando reconectar)
    Conectado,        // no ar, pronto
    Imprimindo,       // recebendo/imprimindo um cupom
    ErroImpressao     // ultimo cupom falhou (papel/impressora)
}

/// <summary>
/// Estado compartilhado entre a conexao (thread de fundo) e o icone da bandeja (thread de UI).
/// Singleton simples e thread-safe. A UI escuta 'Mudou' para atualizar o icone.
/// </summary>
public sealed class EstadoConexao
{
    public static EstadoConexao Instancia { get; } = new();
    private EstadoConexao() { }

    private readonly object _lock = new();

    /// <summary>Config viva do agente (a mesma instancia que a Impressora le) - a bandeja
    /// troca a impressora aqui e a proxima impressao ja sai na nova, sem reiniciar.</summary>
    public AgentConfig? Config { get; set; }

    /// <summary>Caminho do MSClient.ini, para gravar o que muda pela bandeja.</summary>
    public string IniPath { get; set; } = "";

    public StatusAgente Status { get; private set; } = StatusAgente.Iniciando;
    public string Serie { get; set; } = "";
    public string Impressora { get; set; } = "";
    public string? UltimoCupom { get; private set; }
    public DateTime? UltimaAtividade { get; private set; }
    public string? UltimoErro { get; private set; }

    /// <summary>Disparado (em qualquer thread) quando algo muda.</summary>
    public event Action? Mudou;

    public void Definir(StatusAgente status, string? cupom = null, string? erro = null)
    {
        lock (_lock)
        {
            Status = status;
            if (cupom is not null) { UltimoCupom = cupom; UltimaAtividade = DateTime.Now; }
            if (erro is not null) UltimoErro = erro;
        }
        Mudou?.Invoke();
    }

    /// <summary>
    /// Troca a impressora pelo menu da bandeja: grava no MSClient.ini e aplica na config viva.
    /// Vazio = impressora padrao do Windows. Devolve (ok, erro) para a bandeja avisar o operador.
    /// </summary>
    public (bool ok, string erro) TrocarImpressora(string nome)
    {
        try
        {
            var cfg = Config;
            if (cfg is null || IniPath.Length == 0) return (false, "agente ainda carregando a configuracao");
            cfg.Impressora = nome;
            cfg.Save(IniPath);                       // persiste: sobrevive a reinicio do terminal
            Impressora = string.IsNullOrWhiteSpace(nome) ? ImpressoraPadraoDoWindows() : nome;
            Mudou?.Invoke();
            return (true, "");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string ImpressoraPadraoDoWindows()
    {
        try { using var doc = new System.Drawing.Printing.PrintDocument(); return doc.PrinterSettings.PrinterName; }
        catch { return ""; }
    }

    /// <summary>Texto curto pro tooltip do icone.</summary>
    public string Resumo()
    {
        lock (_lock)
        {
            var linha1 = Status switch
            {
                StatusAgente.Conectado    => "MSPrint: conectado",
                StatusAgente.Imprimindo   => "MSPrint: imprimindo",
                StatusAgente.Desconectado => "MSPrint: SEM conexao",
                StatusAgente.SemConfig     => "MSPrint: falta configurar",
                StatusAgente.ErroImpressao => "MSPrint: erro na impressao",
                _                          => "MSPrint: iniciando"
            };
            var linha2 = string.IsNullOrEmpty(Serie) ? "" : $"\nSerie {Serie}" + (string.IsNullOrEmpty(Impressora) ? "" : $" -> {Impressora}");
            var linha3 = UltimaAtividade is null ? "" : $"\nUltimo: {UltimaAtividade:HH:mm:ss}";
            // tooltip do NotifyIcon tem limite de ~127 chars
            var txt = linha1 + linha2 + linha3;
            return txt.Length > 120 ? txt[..120] : txt;
        }
    }
}
