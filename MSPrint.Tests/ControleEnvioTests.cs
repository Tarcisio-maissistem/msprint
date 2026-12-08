using MSPrintServer;
using Xunit;

namespace MSPrint.Tests;

/// <summary>Servidor: cada cupom vai uma vez por conexão; FALHA espera antes de tentar de novo.</summary>
public class ControleEnvioTests
{
    private DateTime _agora = new(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
    private ControleEnvio Novo() => new(() => _agora);

    [Fact]
    public void Enviado_sem_resposta_nunca_e_reenviado_na_mesma_conexao()
    {
        var c = Novo();
        Assert.True(c.PodeEnviar("A.pdf"));
        c.MarcarEnviado("A.pdf");
        _agora += TimeSpan.FromHours(3);      // antes reenviava após 120 s
        Assert.False(c.PodeEnviar("A.pdf"));
    }

    [Fact]
    public void Falha_espera_30s_antes_de_tentar_de_novo()
    {
        var c = Novo();
        c.MarcarEnviado("A.pdf");
        c.AoFalhar("A.pdf");
        _agora += TimeSpan.FromSeconds(29);
        Assert.False(c.PodeEnviar("A.pdf"));  // antes reenviava em 2 s
        _agora += TimeSpan.FromSeconds(2);
        Assert.True(c.PodeEnviar("A.pdf"));
    }

    [Fact]
    public void Reimpressao_com_o_mesmo_nome_vai_depois_do_OK()
    {
        var c = Novo();
        c.MarcarEnviado("A.pdf");
        c.AoConfirmar("A.pdf");               // sai da fila; emissor regrava o mesmo nome depois
        Assert.True(c.PodeEnviar("A.pdf"));
    }

    [Fact]
    public void Conexao_nova_reenvia_o_que_ficou_sem_resposta()
    {
        var antiga = Novo();
        antiga.MarcarEnviado("A.pdf");
        var nova = Novo();                    // terminal reconectou: controle zerado
        Assert.True(nova.PodeEnviar("A.pdf"));
    }
}
