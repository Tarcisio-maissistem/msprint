using Microsoft.Extensions.Logging;

namespace MSPrintAgent;

/// <summary>
/// Logger minimo que grava em arquivo (o agente nao tem console). Rotaciona por tamanho.
/// C:\MaisSistem\MSPrint\logs\agent.log
/// </summary>
public sealed class LogArquivoProvider : ILoggerProvider
{
    private readonly string _arquivo;
    private readonly object _lock = new();
    private const long MaxBytes = 2 * 1024 * 1024; // 2 MB -> rotaciona

    public LogArquivoProvider(string arquivo)
    {
        _arquivo = arquivo;
        Directory.CreateDirectory(Path.GetDirectoryName(arquivo)!);
    }

    public ILogger CreateLogger(string categoryName) => new LogArquivo(this, categoryName);
    public void Dispose() { }

    internal void Escrever(string nivel, string categoria, string msg)
    {
        var linha = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{nivel}] {msg}";
        lock (_lock)
        {
            try
            {
                if (File.Exists(_arquivo) && new FileInfo(_arquivo).Length > MaxBytes)
                {
                    var velho = _arquivo + ".1";
                    if (File.Exists(velho)) File.Delete(velho);
                    File.Move(_arquivo, velho);
                }
                File.AppendAllText(_arquivo, linha + Environment.NewLine);
            }
            catch { /* log nao pode derrubar o app */ }
        }
    }

    private sealed class LogArquivo : ILogger
    {
        private readonly LogArquivoProvider _p;
        private readonly string _cat;
        public LogArquivo(LogArquivoProvider p, string cat) { _p = p; _cat = cat; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? ex,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, ex);
            if (ex is not null) msg += " | " + ex.Message;
            _p.Escrever(logLevel.ToString(), _cat, msg);
        }
    }
}
