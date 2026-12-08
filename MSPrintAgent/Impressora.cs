using System.Drawing.Printing;
using Microsoft.Extensions.Logging;

namespace MSPrintAgent;

/// <summary>
/// Imprime o PDF do cupom na impressora configurada (ou na padrão do Windows se em branco).
/// Regra de ouro (defesa F6): só devolve sucesso se a impressão REALMENTE foi aceita pelo spool.
/// Papel acabou / impressora offline => devolve falha => o servidor reenvia. Nunca "some em silêncio".
///
/// v1.4.0 (16/08/2026): "o spool aceitou" NÃO era prova de papel. Antes de imprimir, agora a
/// gente pergunta ao Windows (StatusImpressora) se a impressora efetiva é de verdade e está apta —
/// impressora virtual (Print to PDF), offline, sem papel ou fila pausada viram FALHA com motivo,
/// e o servidor reenvia quando o terminal se resolver, em vez de o cupom sumir com um OK falso.
///
/// v1.5.2 (18/08/2026): motor de impressão trocado. O PDFtoPrinter_m.exe externo abria diálogo
/// ("PDF corrupted?") num Windows lite e o agente dava OK sem papel. Agora é PDFium embutido +
/// GDI (MotorImpressao) dentro do processo: erro vira exceção -> FALHA -> reenvio.
///
/// v1.7.0 (02/10/2026): ENTREGA ÚNICA. Impressora offline/sem papel deixou de ser FALHA: o cupom
/// entra na fila do Windows uma vez e o servidor não reenvia mais (no Frango Assado o reenvio
/// rodou ~2.140 vezes por cupom numa manhã). FALHA sobra só para "não existe fila para receber".
/// </summary>
public sealed class Impressora
{
    private readonly AgentConfig _cfg;
    private readonly ILogger? _log;
    // Teto para render+spool: cobre fila/USB lenta da térmica; acima disso é travamento -> FALHA
    private static readonly TimeSpan TimeoutImpressao = TimeSpan.FromMinutes(2);

    public Impressora(AgentConfig cfg, ILogger? log = null) { _cfg = cfg; _log = log; }

    /// <summary>Nome efetivo: o configurado, ou a impressora padrão do Windows quando em branco.</summary>
    public string NomeEfetivo()
        => string.IsNullOrWhiteSpace(_cfg.Impressora) ? ImpressoraPadrao() : _cfg.Impressora;

    private static string ImpressoraPadrao()
    {
        using var doc = new PrintDocument();
        return doc.PrinterSettings.PrinterName;
    }

    /// <summary>true = a lista de impressoras do Windows contém a configurada (ou o campo está vazio).</summary>
    public bool ImpressoraExiste()
    {
        if (string.IsNullOrWhiteSpace(_cfg.Impressora)) return true; // usa a padrão
        foreach (string nome in PrinterSettings.InstalledPrinters)
            if (string.Equals(nome, _cfg.Impressora, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// Descrição da impressora efetiva para log e para o servidor (vai no OLA -> status.json).
    /// Assim dá para diagnosticar "não saiu papel" daqui, sem depender do cliente abrir o log.
    /// </summary>
    public string DescricaoEfetiva()
    {
        var nome = NomeEfetivo();
        var info = StatusImpressora.Consultar(nome);
        if (info is null) return nome;
        var alerta = info.EhVirtual() ? " VIRTUAL!" : (info.MotivoBloqueio() is { } m ? $" ({m})" : "");
        return info.Resumo() + alerta;
    }

    /// <summary>
    /// Impedimento REAL de sair papel — ou null se a impressora está apta.
    /// Separado do ImprimirAsync porque a janela de configuração também usa (botão "Imprimir teste").
    /// </summary>
    public string? MotivoNaoImprimir()
    {
        if (!ImpressoraExiste())
            return $"impressora '{_cfg.Impressora}' não encontrada no Windows";

        var nome = NomeEfetivo();
        if (string.IsNullOrWhiteSpace(nome))
            return "nenhuma impressora configurada e o Windows não tem impressora padrão";

        var info = StatusImpressora.Consultar(nome);
        if (info is null) return null;   // não deu para consultar -> não bloqueia, tenta imprimir

        // Causa nº 1 do "recebeu o cupom e não saiu nada": a padrão do Windows é virtual.
        if (info.EhVirtual())
            return $"a impressora em uso é VIRTUAL ('{info.Nome}', porta {info.Porta}) — o cupom vira arquivo, não papel. "
                 + "Configure a térmica no campo 'impressora' do MSClient.ini";

        return info.MotivoBloqueio();
    }

    /// <summary>
    /// Impedimento de CONFIGURAÇÃO: não existe impressora para receber o cupom (ou ela é virtual).
    /// Diferente de offline/sem papel — ali a fila do Windows aceita e segura o cupom.
    /// </summary>
    public string? MotivoSemFila()
    {
        if (!ImpressoraExiste())
            return $"impressora '{_cfg.Impressora}' não encontrada no Windows";

        var nome = NomeEfetivo();
        if (string.IsNullOrWhiteSpace(nome))
            return "nenhuma impressora configurada e o Windows não tem impressora padrão";

        var info = StatusImpressora.Consultar(nome);
        if (info is not null && info.EhVirtual())
            return $"a impressora em uso é VIRTUAL ('{info.Nome}', porta {info.Porta}) — o cupom vira arquivo, não papel. "
                 + "Configure a térmica no campo 'impressora' do MSClient.ini";
        return null;
    }

    /// <summary>
    /// Entrega o PDF à fila de impressão do Windows. Devolve (ok, motivo, reenviar).
    ///
    /// v1.7.0 — ENTREGA ÚNICA (regra do dono, 02/10/2026): o cupom vai para a fila do Windows UMA
    /// vez. Impressora offline/sem papel NÃO é mais falha: a fila do Windows segura o cupom e
    /// imprime quando ela voltar (ok = true, com o aviso em 'motivo').
    ///   reenviar = true  -> nada chegou à fila (sem impressora, PDF ilegível, driver recusou):
    ///                       o servidor pode mandar de novo.
    ///   reenviar = false -> entregue, ou incerto (travou no meio): NÃO pedir de novo, senão duplica.
    /// </summary>
    public async Task<(bool ok, string motivo, bool reenviar)> ImprimirAsync(byte[] pdf, string cupomId, CancellationToken ct)
    {
        // Ajustes salvos pela tela de margens (mesmo processo ou instalador) valem já neste cupom
        _cfg.RecarregarAjustesSeMudou(EstadoConexao.Instancia.IniPath);

        // Só barra quando não há fila real para receber o cupom (nada é entregue -> pode reenviar).
        if (MotivoSemFila() is { } impedimento)
        {
            _log?.LogWarning("Cupom {Id} NÃO impresso: {Motivo}.", cupomId, impedimento);
            return (false, impedimento, true);
        }

        try
        {
            var alvo = NomeEfetivo();
            var ajustes = MotorImpressao.Ajustes.De(_cfg);   // margens/largura/escala calibradas (mm)

            // Motor v2 (PDFium + GDI) roda numa thread própria com teto de tempo: se o driver
            // travar, não segura a conexão para sempre — vira FALHA e o servidor reenvia.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeoutImpressao);
            var trabalho = Task.Run(() => MotorImpressao.Imprimir(pdf, alvo, ajustes, _log), cts.Token);
            var paginas = await trabalho.WaitAsync(cts.Token);
            _log?.LogInformation("Cupom {Id}: {Pag} folha(s) enviada(s) ao spool de {Imp} (largura {Lu}, margens E{E}/D{D}/T{T} mm, escala {Esc}%).",
                cupomId, paginas, alvo, ajustes.LarguraUtilMm == 0 ? "auto" : ajustes.LarguraUtilMm + "mm",
                ajustes.MargemEsqMm, ajustes.MargemDirMm, ajustes.MargemTopoMm, ajustes.EscalaPercent);

            // O spool aceitou. Se a impressora está parada, o cupom fica na fila do Windows e sai
            // quando ela voltar — é ENTREGUE (antes virava FALHA, o servidor reenviava e cada
            // reenvio podia empilhar mais uma cópia na fila).
            if (StatusImpressora.Consultar(alvo)?.MotivoBloqueio() is { } parada)
            {
                _log?.LogWarning("Cupom {Id} está na fila do Windows aguardando a impressora: {Motivo}.", cupomId, parada);
                return (true, $"na fila do Windows — {parada}", false);
            }

            return (true, "", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // encerrando no meio: não dá para saber se entrou na fila -> não pede reenvio
            return (false, "cancelado (serviço encerrando)", false);
        }
        catch (OperationCanceledException)
        {
            // travou: o job pode estar na fila (ou entrar depois) -> não pede reenvio para não duplicar
            return (false, $"entrega à fila não concluiu em {TimeoutImpressao.TotalSeconds:0}s (driver/impressora travados) — confira e reimprima pelo histórico se não saiu", false);
        }
        catch (Exception ex)
        {
            // o driver/spooler recusou: nada ficou na fila -> o servidor pode mandar de novo
            return (false, $"erro ao imprimir: {ex.Message}", true);
        }
    }
}
