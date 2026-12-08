namespace MSPrintServer;

/// <summary>
/// v1.3.0 (11/11/2026) — ATUALIZAÇÃO GERAL DISPARADA PELO SERVIDOR.
///
/// Quem publica uma versão nova grava o número dela em Diag\versao-alvo.txt. Todo terminal
/// conectado (ou que conectar depois) com versão menor recebe a linha "ATUALIZAR versão" e se
/// atualiza sozinho. Arquivo vazio/ausente = nada é disparado.
///
/// Só avisa agente 1.9.0 ou mais novo: os anteriores não conhecem o comando (ignoram a linha) e
/// só se atualizam com alguém clicando em "Buscar atualização" na loja.
///
/// Lógica pura, testada fora do Windows.
/// </summary>
public static class ControleAtualizacao
{
    public const string NomeArquivoAlvo = "versao-alvo.txt";

    /// <summary>Primeira versão do agente que entende a linha ATUALIZAR.</summary>
    public static readonly Version PrimeiraQueEntende = new(1, 9, 0);

    /// <summary>Terminal que continua desatualizado é avisado de novo neste intervalo.</summary>
    public static readonly TimeSpan IntervaloReaviso = TimeSpan.FromMinutes(30);

    /// <summary>De quanto em quanto tempo o arquivo de versão-alvo é relido do disco.</summary>
    public static readonly TimeSpan ValidadeLeitura = TimeSpan.FromSeconds(30);

    /// <summary>true = este terminal deve receber a linha ATUALIZAR agora.</summary>
    public static bool DeveAvisar(string? versaoAgente, string? versaoAlvo, DateTime? ultimoAvisoUtc, DateTime agoraUtc)
    {
        if (!Version.TryParse(versaoAlvo?.Trim(), out var alvo)) return false;        // nada publicado
        if (!Version.TryParse(versaoAgente?.Trim(), out var agente)) return false;   // agente antigo não informa
        if (agente < PrimeiraQueEntende) return false;                                // não entende o comando
        if (agente >= alvo) return false;                                             // já está em dia
        return ultimoAvisoUtc is null || agoraUtc - ultimoAvisoUtc.Value >= IntervaloReaviso;
    }

    /// <summary>Primeira linha útil do arquivo de versão-alvo; null se não existir, vazio ou inválido.</summary>
    public static string? LerAlvo(string caminho)
    {
        try
        {
            if (!File.Exists(caminho)) return null;
            foreach (var bruta in File.ReadLines(caminho))
            {
                var linha = bruta.Trim();
                if (linha.Length == 0 || linha.StartsWith('#')) continue;
                return Version.TryParse(linha, out _) ? linha : null;
            }
        }
        catch { /* arquivo em gravação: tenta na próxima leitura */ }
        return null;
    }
}
