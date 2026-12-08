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
///
/// v1.9.0 (11/11/2026) - ATUALIZACAO SEM NINGUEM NA FRENTE (<see cref="AtualizarSemElevarAsync"/>):
/// usada pelo vigia de versao e pelo "Buscar atualizacao" da bandeja. Diferencas para o caminho acima:
///   1) NAO re-registra a tarefa: ela ja aponta para este mesmo exe, entao nao ha pedido de permissao
///      do Windows (UAC) - que numa loja sem ninguem olhando ficaria esperando clique para sempre;
///   2) o exe baixado e' TESTADO antes da troca (roda com --versao e tem de responder a versao publicada);
///   3) confere o SHA-256 quando o servidor publica ("sha256" no json);
///   4) tenta o endereco do .ini e, se falhar, o mesmo na porta 8443 (loja so com IPv4);
///   5) espera o cupom em andamento terminar antes de trocar.
/// </summary>
public static class Atualizador
{
    /// <summary>Pasta publicada (do MSClient.ini, campo urlAtualizacao). Sempre termina em "/".</summary>
    public static string UrlBase =>
        EstadoConexao.Instancia.Config?.UrlAtualizacao ?? "https://fiscal.maissistem.com.br/downloads/";

    public static string UrlLatest => UrlBase + "msprint-latest.json";

    private const long TamanhoMinimo = 20 * 1024 * 1024;  // exe autocontido tem ~180 MB; menos que isso e' erro/pagina HTML

    /// <param name="Sha256">Hash publicado do instalador (opcional; json antigo nao tem).</param>
    /// <param name="UrlBase">Endereco que respondeu a consulta - o download sai do mesmo.</param>
    public sealed record Disponivel(string Versao, string Arquivo, string? Sha256 = null, string? UrlBase = null);

    /// <summary>Pergunta ao servidor qual e' a versao publicada. Nao baixa nada.</summary>
    public static async Task<(Disponivel? info, string erro)> ConsultarAsync(CancellationToken ct = default)
    {
        // v1.9.0: tenta cada endereco candidato (o do .ini e a reserva na 8443); o primeiro que responder vale
        string ultimoErro = "nenhum endereco de atualizacao configurado";
        foreach (var urlBase in PoliticaAtualizacao.UrlsCandidatas(UrlBase))
        {
            try
            {
                using var http = NovoHttp(TimeSpan.FromSeconds(20));
                var json = await http.GetStringAsync(urlBase + "msprint-latest.json", ct);
                using var doc = JsonDocument.Parse(json);
                var raiz = doc.RootElement;
                var versao  = raiz.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                var arquivo = raiz.TryGetProperty("file",    out var f) ? f.GetString() ?? "" : "";
                var sha     = raiz.TryGetProperty("sha256",  out var h) ? h.GetString() : null;
                if (versao.Length == 0 || arquivo.Length == 0) { ultimoErro = "resposta do servidor sem version/file"; continue; }
                return (new Disponivel(versao, arquivo, sha, urlBase), "");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { ultimoErro = ex.Message; }
        }
        return (null, ultimoErro);
    }

    /// <summary>true = a versao publicada e' MAIOR que a que esta rodando.</summary>
    public static bool EhMaisNova(string publicada) => PoliticaAtualizacao.EhMaisNova(publicada, Versao.Atual);

    /// <summary>
    /// v1.9.0: atualiza SEM janela e SEM pedir permissao do Windows. Baixa, confere, testa o exe novo,
    /// espera a impressao em curso terminar, troca o programa e sobe o novo (que espera este sair).
    /// Devolve (true, ...) quando a troca foi feita: o CHAMADOR deve encerrar este processo em seguida.
    /// Em qualquer falha nada e' trocado e o agente segue rodando na versao atual.
    /// </summary>
    /// <param name="ocupado">true enquanto um cupom esta entrando na fila do Windows.</param>
    public static async Task<(bool atualizou, string msg)> AtualizarSemElevarAsync(Func<bool> ocupado, CancellationToken ct = default)
    {
        var (info, erro) = await ConsultarAsync(ct);
        if (info is null) return (false, $"nao consegui consultar o servidor: {erro}");
        if (!EhMaisNova(info.Versao)) return (false, $"ja esta na versao mais nova ({Versao.Atual}).");

        var exe   = Instalacao.ExeAtual;
        var pasta = Path.GetDirectoryName(exe)!;
        var novo  = Path.Combine(pasta, "MSPrint.novo.exe");
        var velho = exe + ".old";
        var prova = Path.Combine(pasta, "MSPrint.novo.versao");
        try
        {
            // 1) baixa do mesmo endereco que respondeu a consulta
            using (var http = NovoHttp(TimeSpan.FromMinutes(20)))
            using (var resposta = await http.GetAsync((info.UrlBase ?? UrlBase) + info.Arquivo, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resposta.EnsureSuccessStatusCode();
                if (File.Exists(novo)) File.Delete(novo);
                using var origem = await resposta.Content.ReadAsStreamAsync(ct);
                using var destino = File.Create(novo);
                await origem.CopyToAsync(destino, ct);
            }

            // 2) tamanho e hash: pagina de erro, download cortado ou arquivo trocado no caminho param aqui
            var tamanho = new FileInfo(novo).Length;
            if (tamanho < TamanhoMinimo) { File.Delete(novo); return (false, $"download invalido ({tamanho / 1024} KB). Nada foi alterado."); }
            string hash;
            using (var fs = File.OpenRead(novo))
                hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct));
            if (!PoliticaAtualizacao.HashConfere(info.Sha256, hash)) { File.Delete(novo); return (false, "o instalador baixado nao confere com o publicado (hash). Nada foi alterado."); }

            // 3) o exe novo tem de ABRIR e dizer que e' a versao publicada - antes de mexer no que esta rodando
            try { if (File.Exists(prova)) File.Delete(prova); } catch { }
            using (var teste = Process.Start(new ProcessStartInfo(novo, $"--versao \"{prova}\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = pasta }))
            {
                // exe unico se descompacta na 1a execucao: da tempo (maquina de caixa e' lenta)
                if (teste is null || !teste.WaitForExit(120000)) { try { teste?.Kill(); } catch { } File.Delete(novo); return (false, "o programa novo nao respondeu ao teste. Nada foi alterado."); }
            }
            var respondeu = File.Exists(prova) ? File.ReadAllText(prova).Trim() : "";
            try { File.Delete(prova); } catch { }
            if (respondeu != info.Versao) { File.Delete(novo); return (false, $"o programa novo respondeu versao '{respondeu}', esperava {info.Versao}. Nada foi alterado."); }

            // 4) nao troca no meio de um cupom
            for (int i = 0; i < 120 && ocupado(); i++) await Task.Delay(500, ct);
            if (ocupado()) { File.Delete(novo); return (false, "impressora ocupada ha mais de 1 minuto; tento de novo depois."); }

            // 5) troca (renomear exe em uso e' permitido) e sobe o novo, que espera este processo sair
            if (File.Exists(velho)) { try { File.Delete(velho); } catch { } }
            File.Move(exe, velho);
            try
            {
                File.Move(novo, exe);
                using var filho = Process.Start(new ProcessStartInfo(exe, $"--agent --aguardar-pid {Environment.ProcessId}") { UseShellExecute = false, WorkingDirectory = pasta });
                if (filho is null) throw new InvalidOperationException("o Windows nao iniciou o programa novo");
            }
            catch
            {
                // volta o exe antigo: melhor ficar na versao velha FUNCIONANDO do que parado
                try { if (File.Exists(exe)) File.Delete(exe); File.Move(velho, exe); } catch { }
                throw;
            }
            return (true, $"atualizado de {Versao.Atual} para {info.Versao}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { try { if (File.Exists(novo)) File.Delete(novo); } catch { } throw; }
        catch (Exception ex)
        {
            try { if (File.Exists(novo)) File.Delete(novo); } catch { }
            return (false, "falha ao atualizar: " + ex.Message);
        }
    }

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
            using (var resposta = await http.GetAsync((info.UrlBase ?? UrlBase) + info.Arquivo, HttpCompletionOption.ResponseHeadersRead, ct))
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
            var prova = Path.Combine(pasta, "MSPrint.novo.versao");
            if (File.Exists(prova)) { try { File.Delete(prova); } catch { } }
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
