using MSPrintAgent;
using MSPrintServer;
using Xunit;

namespace MSPrint.Tests;

/// <summary>
/// v1.9.0 / servidor 1.3.0 — o terminal se atualiza sozinho e o servidor dispara a atualização geral.
/// O risco aqui é derrubar a impressão de todas as lojas de uma vez, então as regras de "quando NÃO
/// atualizar" e "quem NÃO avisar" têm teste próprio.
/// </summary>
public class AtualizacaoTests
{
    // ---------- agente: é mais nova? ----------
    [Theory]
    [InlineData("1.9.0", "1.8.0", true)]
    [InlineData("1.10.0", "1.9.0", true)]     // comparação numérica, não de texto
    [InlineData("1.9.0", "1.9.0", false)]
    [InlineData("1.8.0", "1.9.0", false)]     // nunca volta de versão sozinho
    [InlineData("", "1.9.0", false)]
    [InlineData("abc", "1.9.0", false)]
    [InlineData(null, "1.9.0", false)]
    [InlineData("1.9.0", "lixo", false)]
    public void So_e_mais_nova_quando_o_numero_e_maior(string? publicada, string? atual, bool esperado)
        => Assert.Equal(esperado, PoliticaAtualizacao.EhMaisNova(publicada, atual));

    // ---------- agente: de onde baixar ----------
    [Fact]
    public void Endereco_https_padrao_ganha_a_reserva_na_8443()
    {
        var urls = PoliticaAtualizacao.UrlsCandidatas("https://fiscal.maissistem.com.br/downloads/");
        Assert.Equal(new[] { "https://fiscal.maissistem.com.br/downloads/", "https://fiscal.maissistem.com.br:8443/downloads/" }, urls);
    }

    [Fact]
    public void Endereco_sem_barra_no_fim_e_completado()
        => Assert.Equal("https://fiscal.maissistem.com.br/downloads/", PoliticaAtualizacao.UrlsCandidatas("https://fiscal.maissistem.com.br/downloads")[0]);

    [Theory]
    [InlineData("https://fiscal.maissistem.com.br:8443/downloads/")]   // já tem porta: não inventa outra
    [InlineData("http://192.168.0.10/downloads/")]                      // homologação em http
    public void Endereco_com_porta_propria_ou_http_fica_so_ele(string url)
        => Assert.Equal(new[] { url }, PoliticaAtualizacao.UrlsCandidatas(url));

    [Fact]
    public void Endereco_vazio_nao_tem_candidato()
        => Assert.Empty(PoliticaAtualizacao.UrlsCandidatas("  "));

    // ---------- agente: integridade ----------
    [Fact]
    public void Hash_publicado_tem_de_bater_sem_ligar_para_maiusculas()
    {
        Assert.True(PoliticaAtualizacao.HashConfere("17DC91", "17dc91"));
        Assert.False(PoliticaAtualizacao.HashConfere("17DC91", "17DC92"));
        Assert.False(PoliticaAtualizacao.HashConfere("17DC91", null));
    }

    [Fact]
    public void Sem_hash_publicado_nao_ha_o_que_conferir()
        => Assert.True(PoliticaAtualizacao.HashConfere(null, "qualquer"));

    // ---------- agente: horários com sorteio ----------
    [Fact]
    public void Esperas_ficam_dentro_das_faixas()
    {
        var r = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            Assert.InRange(PoliticaAtualizacao.PrimeiraEspera(r), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(8));
            Assert.InRange(PoliticaAtualizacao.ProximaEspera(r), TimeSpan.FromMinutes(330), TimeSpan.FromMinutes(390));
            Assert.InRange(PoliticaAtualizacao.EsperaAposPedidoDoServidor(r), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2));
        }
    }

    // ---------- servidor: quem avisar ----------
    private static readonly DateTime Agora = new(2026, 11, 11, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Terminal_abaixo_do_alvo_e_avisado_na_primeira_vez()
        => Assert.True(ControleAtualizacao.DeveAvisar("1.9.0", "1.9.1", null, Agora));

    [Theory]
    [InlineData("1.9.1", "1.9.1")]   // em dia
    [InlineData("1.10.0", "1.9.1")]  // à frente (homologação): servidor não manda voltar
    public void Terminal_em_dia_ou_a_frente_nao_e_avisado(string agente, string alvo)
        => Assert.False(ControleAtualizacao.DeveAvisar(agente, alvo, null, Agora));

    [Theory]
    [InlineData("1.8.0")]   // não conhece o comando ATUALIZAR
    [InlineData("1.3.0")]
    [InlineData(null)]      // agente antigo nem informa a versão
    [InlineData("?")]
    public void Agente_que_nao_entende_o_comando_nao_e_avisado(string? agente)
        => Assert.False(ControleAtualizacao.DeveAvisar(agente, "1.9.1", null, Agora));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("em breve")]
    public void Sem_versao_alvo_valida_ninguem_e_avisado(string? alvo)
        => Assert.False(ControleAtualizacao.DeveAvisar("1.9.0", alvo, null, Agora));

    [Fact]
    public void Reaviso_so_depois_do_intervalo()
    {
        Assert.False(ControleAtualizacao.DeveAvisar("1.9.0", "1.9.1", Agora.AddMinutes(-29), Agora));
        Assert.True(ControleAtualizacao.DeveAvisar("1.9.0", "1.9.1", Agora.AddMinutes(-30), Agora));
    }

    [Fact]
    public void Arquivo_de_versao_alvo_aceita_comentario_e_recusa_lixo()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "msprint-alvo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pasta);
        try
        {
            var arq = Path.Combine(pasta, ControleAtualizacao.NomeArquivoAlvo);
            Assert.Null(ControleAtualizacao.LerAlvo(arq));                       // não existe

            File.WriteAllText(arq, "# publicado em 11/11\n\n  1.9.1  \n1.9.0\n");
            Assert.Equal("1.9.1", ControleAtualizacao.LerAlvo(arq));            // 1ª linha útil

            File.WriteAllText(arq, "ultima\n");
            Assert.Null(ControleAtualizacao.LerAlvo(arq));                       // lixo = nada disparado

            File.WriteAllText(arq, "");
            Assert.Null(ControleAtualizacao.LerAlvo(arq));                       // vazio = desligado
        }
        finally { Directory.Delete(pasta, true); }
    }
}
