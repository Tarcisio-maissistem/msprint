using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace MSPrintAgent;

/// <summary>
/// Atualizacao do proprio MSPrint pelo servidor fiscal.
///
/// Fonte: https://fiscal.maissistem.com.br/downloads/msprint-latest.json
///   { "version": "1.3.2", "file": "MSPrint-Setup-1.3.2.exe" }
/// O exe fica na MESMA pasta do json. Nome VERSIONADO por release fura cache de CDN/proxy
/// sozinho (mesma licao do AnaFood Print).
///
/// Troca do exe em uso: o Windows nao deixa SOBRESCREVER um exe rodando, mas deixa RENOMEAR.
/// Entao: baixa "MSPrint.novo.exe" -> renomeia o atual para ".old" -> move o novo para o nome
/// original -> re-registra a tarefa (sobe o agente novo). O ".old" e' apagado no proximo boot.
/// </summary>
public static class Atualizador
{
    /// <summary>Pasta publicada (do MSClient.ini, campo urlAtualizacao). Sempre termina em "/".</summary>
    public static string UrlBase =>
        EstadoConexao.Instancia.Config?.UrlAtualizacao ?? "https://fiscal.maissistem.com.br/downloads/";

    public static string UrlLatest => UrlBase + "msprint-latest.json";

    private const long TamanhoMinimo = 20 * 1024 * 1024;  // exe autocontido tem ~180 MB; menos que isso e' erro/pagina HTML

    public sealed record Disponivel(string Versao, string Arquivo);

    /// <summary>Pergunta ao servidor qual e' a versao publicada. Nao baixa nada.</summary>
    public static async Task<(Disponivel? info, string erro)> ConsultarAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = NovoHttp(TimeSpan.FromSeconds(20));
            var json = await http.GetStringAsync(UrlLatest, ct);
            using var doc = JsonDocument.Parse(json);
            var raiz = doc.RootElement;
            var versao  = raiz.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
            var arquivo = raiz.TryGetProperty("file",    out var f) ? f.GetString() ?? "" : "";
            if (versao.Length == 0 || arquivo.Length == 0) return (null, "resposta do servidor sem version/file");
            return (new Disponivel(versao, arquivo), "");
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// <summary>true = a versao publicada e' MAIOR que a que esta rodando.</summary>
    public static bool EhMaisNova(string publicada)
        => Version.TryParse(publicada, out var nova) && Version.TryParse(Versao.Atual, out var atual) && nova > atual;

    /// <summary>
    /// Baixa a versao publicada, troca o exe e re-registra a tarefa (eleva se preciso).
    /// Devolve (ok, mensagem para a tela).
    /// </summary>
    public static async Task<(bool ok, string msg)> AtualizarAsync(IProgress<string>? passo = null, CancellationToken ct = default)
    {
        var (info, erro) = await ConsultarAsync(ct);
        if (info is null) return (false, $"nao consegui consultar o servidor: {erro}");
        if (!EhMaisNova(info.Versao)) return (true, $"ja esta na versao mais nova ({Versao.Atual}).");

        var exe   = Instalacao.ExeAtual;
        var pasta = Path.GetDirectoryName(exe)!;
        var novo  = Path.Combine(pasta, "MSPrint.novo.exe");
        var velho = exe + ".old";

        try
        {
            passo?.Report($"baixando versao {info.Versao}...");
            using (var http = NovoHttp(TimeSpan.FromMinutes(10)))
            using (var resposta = await http.GetAsync(UrlBase + info.Arquivo, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resposta.EnsureSuccessStatusCode();
                if (File.Exists(novo)) File.Delete(novo);
                using (var origem = await resposta.Content.ReadAsStreamAsync(ct))
                using (var destino = File.Create(novo))
                    await origem.CopyToAsync(destino, ct);
            }

            // baixou pouca coisa = pagina de erro/HTML disfarcado de exe -> nao troca nada
            var tamanho = new FileInfo(novo).Length;
            if (tamanho < TamanhoMinimo)
            {
                File.Delete(novo);
                return (false, $"download invalido ({tamanho / 1024} KB). Nada foi alterado.");
            }

            passo?.Report("trocando o programa...");
            PararAgente();
            if (File.Exists(velho)) { try { File.Delete(velho); } catch { } }
            File.Move(exe, velho);   // renomear exe em uso: permitido pelo Windows
            File.Move(novo, exe);

            passo?.Report("registrando a tarefa e subindo o agente...");
            if (!Instalacao.RegistrarElevandoSePreciso())
            {
                // volta o exe antigo: melhor ficar na versao velha FUNCIONANDO do que quebrado
                try { File.Delete(exe); File.Move(velho, exe); Instalacao.RegistrarElevandoSePreciso(); } catch { }
                return (false, "falha ao registrar a tarefa. " + Instalacao.UltimoErro);
            }

            return (true, $"atualizado para {info.Versao}. O agente ja subiu na versao nova.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(novo)) File.Delete(novo); } catch { }
            return (false, "falha ao atualizar: " + ex.Message);
        }
    }

    /// <summary>Apaga o exe antigo deixado pela ultima atualizacao (roda no boot do app).</summary>
    public static void LimparSobras()
    {
        try
        {
            var pasta = Path.GetDirectoryName(Instalacao.ExeAtual)!;
            // so o ".old" exato do update - o padrao Win32 "*.old" casaria tambem com
            // "MSPrint.exe.anterior-..." (backup do instalador), que deve FICAR
            foreach (var f in Directory.GetFiles(pasta, "*.old"))
                if (f.EndsWith(".old", StringComparison.OrdinalIgnoreCase)) { try { File.Delete(f); } catch { } }
            var novo = Path.Combine(pasta, "MSPrint.novo.exe");
            if (File.Exists(novo)) { try { File.Delete(novo); } catch { } }
        }
        catch { }
    }

    /// <summary>Derruba o agente que esta rodando (o novo sobe pela tarefa logo em seguida).</summary>
    private static void PararAgente()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/End /TN \"{Instalacao.NomeTarefa}\"")
            { UseShellExecute = false, CreateNoWindow = true };
            Process.Start(psi)?.WaitForExit(8000);
        }
        catch { }
        foreach (var pr in Process.GetProcessesByName("MSPrint"))
            if (pr.Id != Environment.ProcessId) { try { pr.Kill(); pr.WaitForExit(5000); } catch { } }
    }

    private static HttpClient NovoHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MSPrint/{Versao.Atual}");
        return http;
    }
}
