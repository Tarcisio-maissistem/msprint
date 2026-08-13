using System.Text;

namespace MSPrintServer;

/// <summary>
/// Configuração do servidor. Lê MSPrintServer.ini (ao lado do .exe).
/// A pasta de entrada é EXCLUSIVA do MSPrint (defesa F4): diferente da que o
/// EmissorFiscalSvc observa, para não haver disputa pelos PDFs.
/// </summary>
public sealed class ServidorConfig
{
    // Porta paralela na migração — NÃO usa a 3001 do MSServer antigo até o corte final
    public int Port { get; set; } = 3011;

    // Onde os PDFs de cupom chegam (o emissor grava aqui). Só o MSPrint mexe nesta pasta.
    public string PastaEntrada { get; set; } = @"C:\MaisSistem\MSPrint\Entrada";
    // Fila por terminal (subpasta por trinca). Sobrevive a reboot (defesa F5).
    public string PastaFila { get; set; } = @"C:\MaisSistem\MSPrint\Fila";
    // Cupons já impressos e confirmados (histórico).
    public string PastaArquivo { get; set; } = @"C:\MaisSistem\MSPrint\Arquivo";
    // Arquivos sem chave válida (defesa F7): não travam a fila.
    public string PastaRejeitados { get; set; } = @"C:\MaisSistem\MSPrint\Rejeitados";
    // Diagnóstico observável de fora (status.json).
    public string PastaDiag { get; set; } = @"C:\MaisSistem\MSPrint\Diag";

    // Quantas vezes reenviar um cupom que deu FALHA antes de desistir e logar.
    public int MaxTentativas { get; set; } = 10;

    public static ServidorConfig Load(string caminho)
    {
        var cfg = new ServidorConfig();
        if (!File.Exists(caminho)) { cfg.Save(caminho); return cfg; } // cria exemplo no 1º boot

        foreach (var bruta in File.ReadAllLines(caminho, Encoding.UTF8))
        {
            var linha = bruta.Trim();
            if (linha.Length == 0 || linha.StartsWith('[') || linha.StartsWith(';') || linha.StartsWith('#')) continue;
            var i = linha.IndexOf('=');
            if (i <= 0) continue;
            var chave = linha[..i].Trim().ToLowerInvariant();
            var valor = linha[(i + 1)..];
            var pc = valor.IndexOf(';'); if (pc >= 0) valor = valor[..pc];
            valor = valor.Trim();

            switch (chave)
            {
                case "port":            if (int.TryParse(valor, out var p)) cfg.Port = p; break;
                case "pastaentrada":    cfg.PastaEntrada = valor; break;
                case "pastafila":       cfg.PastaFila = valor; break;
                case "pastaarquivo":    cfg.PastaArquivo = valor; break;
                case "pastarejeitados": cfg.PastaRejeitados = valor; break;
                case "pastadiag":       cfg.PastaDiag = valor; break;
                case "maxtentativas":   if (int.TryParse(valor, out var mt)) cfg.MaxTentativas = mt; break;
            }
        }
        return cfg;
    }

    public void Save(string caminho)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[Configuracoes]");
        sb.AppendLine($"port            = {Port}");
        sb.AppendLine($"pastaEntrada    = {PastaEntrada}");
        sb.AppendLine($"pastaFila       = {PastaFila}");
        sb.AppendLine($"pastaArquivo    = {PastaArquivo}");
        sb.AppendLine($"pastaRejeitados = {PastaRejeitados}");
        sb.AppendLine($"pastaDiag       = {PastaDiag}");
        sb.AppendLine($"maxTentativas   = {MaxTentativas}");
        var dir = Path.GetDirectoryName(caminho);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(caminho, sb.ToString(), new UTF8Encoding(false));
    }

    /// <summary>Cria todas as pastas de trabalho se ainda não existirem.</summary>
    public void GarantirPastas()
    {
        foreach (var d in new[] { PastaEntrada, PastaFila, PastaArquivo, PastaRejeitados, PastaDiag })
            Directory.CreateDirectory(d);
    }
}
