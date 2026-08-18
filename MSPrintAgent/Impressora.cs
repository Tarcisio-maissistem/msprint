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
    /// Grava o PDF em arquivo temporário e imprime. Devolve (sucesso, motivo).
    /// Falha = impressora inexistente, virtual, offline, sem papel, ou erro no spool.
    /// </summary>
    public async Task<(bool ok, string motivo)> ImprimirAsync(byte[] pdf, string cupomId, CancellationToken ct)
    {
        // Barreira ANTES de gastar o cupom: se não vai sair papel, é FALHA (servidor reenvia).
        if (MotivoNaoImprimir() is { } impedimento)
        {
            _log?.LogWarning("Cupom {Id} NÃO impresso: {Motivo}.", cupomId, impedimento);
            return (false, impedimento);
        }

        try
        {
            var alvo = NomeEfetivo();

            // Motor v2 (PDFium + GDI) roda numa thread própria com teto de tempo: se o driver
            // travar, não segura a conexão para sempre — vira FALHA e o servidor reenvia.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeoutImpressao);
            var trabalho = Task.Run(() => MotorImpressao.Imprimir(pdf, alvo, _cfg.Escala, _log), cts.Token);
            var paginas = await trabalho.WaitAsync(cts.Token);
            _log?.LogInformation("Cupom {Id}: {Pag} página(s) enviada(s) ao spool de {Imp} (escala {Esc}%).", cupomId, paginas, alvo, _cfg.Escala);

            // O spool aceitou — mas a impressora pode ter caído no meio do caminho. Pergunta de novo:
            // se ela está offline/sem papel AGORA, o job ficou preso na fila e nada saiu.
            if (StatusImpressora.Consultar(alvo)?.MotivoBloqueio() is { } depois)
            {
                _log?.LogWarning("Cupom {Id} entregue ao spool, mas a impressora está: {Motivo}. Tratando como FALHA.", cupomId, depois);
                return (false, $"job preso na fila — {depois}");
            }

            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "cancelado (serviço encerrando)");
        }
        catch (OperationCanceledException)
        {
            return (false, $"impressão não concluiu em {TimeoutImpressao.TotalSeconds:0}s (driver/impressora travados)");
        }
        catch (Exception ex)
        {
            // qualquer erro de spool/driver/papel cai aqui -> vira FALHA -> reenvio pelo servidor
            return (false, $"erro ao imprimir: {ex.Message}");
        }
    }
}
