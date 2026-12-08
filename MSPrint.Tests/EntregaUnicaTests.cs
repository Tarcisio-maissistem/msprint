using MSPrintAgent;
using Xunit;

namespace MSPrint.Tests;

/// <summary>Agente: cada cupom entra na fila do Windows uma vez só.</summary>
public class EntregaUnicaTests
{
    private DateTime _agora = new(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
    private EntregaUnica Novo(string? arquivo = null) => new(arquivo, () => _agora);
    private void Passar(TimeSpan t) => _agora += t;

    [Fact]
    public void Cupom_novo_nao_esta_entregue()
        => Assert.False(Novo().JaEntregue("A.pdf"));

    [Fact]
    public void Reenvio_apos_queda_antes_do_OK_e_ignorado()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");      // foi para a fila do Windows...
        e.AoCairSessao();                 // ...e a conexão caiu antes do OK
        e.AoConectar();
        Assert.True(e.JaEntregue("A.pdf"));   // servidor reenvia -> não imprime de novo
    }

    [Fact]
    public void Reimpressao_legitima_depois_do_OK_imprime()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.MarcarOkEnviado("A.pdf");
        Passar(TimeSpan.FromSeconds(8));      // router + servidor levam >= 5 s para trazer a reimpressão
        Assert.False(e.JaEntregue("A.pdf"));  // mesmo nome de arquivo -> imprime
    }

    [Fact]
    public void OK_sem_PONG_depois_e_queda_de_conexao_nao_duplica()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.MarcarOkEnviado("A.pdf");
        Passar(TimeSpan.FromSeconds(50));     // rede morreu calada; agente só percebe depois
        e.AoCairSessao();                     // nenhum PONG provou que o servidor leu o OK
        e.AoConectar();
        Assert.True(e.JaEntregue("A.pdf"));
    }

    [Fact]
    public void PONG_de_PING_posterior_ao_OK_prova_a_entrega()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.MarcarOkEnviado("A.pdf");
        Passar(TimeSpan.FromSeconds(3));
        var ping = _agora;                    // PING enviado depois do OK
        Passar(TimeSpan.FromSeconds(1));
        e.AoReceberPong(ping);
        Assert.Equal(0, e.Total);
        e.AoCairSessao(); e.AoConectar();
        Assert.False(e.JaEntregue("A.pdf"));  // reimpressão posterior imprime
    }

    [Fact]
    public void PONG_de_PING_anterior_ao_OK_nao_prova_nada()
    {
        var e = Novo();
        var pingAntigo = _agora;              // PING saiu antes; o PONG dele ficou esperando a impressão
        Passar(TimeSpan.FromSeconds(10));
        e.MarcarEntregando("A.pdf");
        e.MarcarOkEnviado("A.pdf");
        e.AoReceberPong(pingAntigo);
        e.AoCairSessao(); e.AoConectar();
        Assert.True(e.JaEntregue("A.pdf"));
    }

    [Fact]
    public void Copia_repetida_que_ja_estava_a_caminho_e_ignorada()
    {
        // servidor antigo reenviou aos 120 s; a cópia é lida logo depois do OK da primeira
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.MarcarOkEnviado("A.pdf");
        Passar(TimeSpan.FromMilliseconds(50));
        Assert.True(e.JaEntregue("A.pdf"));
    }

    [Fact]
    public void Falha_antes_da_fila_libera_o_reenvio()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.Liberar("A.pdf");                   // sem impressora: nada chegou à fila
        e.AoCairSessao(); e.AoConectar();
        Assert.False(e.JaEntregue("A.pdf"));
    }

    [Fact]
    public void Pendente_expira_10_min_depois_de_reconectar()
    {
        var e = Novo();
        e.MarcarEntregando("A.pdf");
        e.AoCairSessao();
        Passar(TimeSpan.FromHours(6));        // sem conexão o prazo não corre
        e.AoConectar();
        Assert.True(e.JaEntregue("A.pdf"));
        Passar(TimeSpan.FromMinutes(11));
        Assert.False(e.JaEntregue("A.pdf"));  // reimpressão posterior não é engolida
    }

    [Fact]
    public void Sobrevive_ao_reinicio_do_agente()
    {
        var arq = Path.Combine(Path.GetTempPath(), "msprint-teste-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var e = Novo(arq);
            e.MarcarEntregando("A.pdf");      // agente cai no meio da entrega
            e.MarcarEntregando("B.pdf");
            e.MarcarOkEnviado("B.pdf");
            Passar(TimeSpan.FromSeconds(1));
            e.AoReceberPong(_agora);          // servidor provou que leu o OK de B
            Passar(TimeSpan.FromMinutes(5));

            var depois = Novo(arq);           // agente sobe de novo
            depois.AoConectar();
            Assert.True(depois.JaEntregue("A.pdf"));
            Assert.False(depois.JaEntregue("B.pdf"));
        }
        finally { File.Delete(arq); }
    }

    [Fact]
    public void Manha_do_Frango_Assado_14_cupons_uma_entrega_cada()
    {
        // 14 cupons chegam com a impressora offline; o servidor (versão antiga) insiste em reenviar.
        var e = Novo();
        var ids = Enumerable.Range(34516, 14).Select(n => $"NFe{n}.pdf").ToList();
        var entregasNaFila = 0;
        for (var rodada = 0; rodada < 50; rodada++)
        {
            foreach (var id in ids)
            {
                if (e.JaEntregue(id)) continue;       // reenvio ignorado
                e.MarcarEntregando(id); entregasNaFila++;
            }
            e.AoCairSessao(); e.AoConectar();          // conexão cai antes de qualquer OK
        }
        Assert.Equal(14, entregasNaFila);
    }
}
