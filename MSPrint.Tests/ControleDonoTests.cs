using System.Text;
using MSPrintAgent;
using MSPrintServer;
using Xunit;

namespace MSPrint.Tests;

/// <summary>
/// Agente 1.10.0 / servidor 1.4.0 — um CNPJ+série, um computador. O risco é recusar quem devia
/// imprimir (loja parada), então "quem NÃO é recusado" tem teste próprio.
/// </summary>
public class ControleDonoTests
{
    private const string T = "27644092000107|65|001";

    [Fact]
    public void Primeiro_computador_vira_dono_e_reconecta_sem_problema()
    {
        var c = new ControleDono();
        Assert.Equal(DecisaoDono.Aceita, c.Decidir(T, "PC-A~11111111", false, out _));
        Assert.Equal(DecisaoDono.Aceita, c.Decidir(T, "pc-a~11111111", false, out _));   // caixa não importa
        Assert.Equal("PC-A~11111111", c.Dono(T));
    }

    [Fact]
    public void Segundo_computador_e_recusado_e_fica_sabendo_quem_e_o_dono()
    {
        var c = new ControleDono();
        c.Decidir(T, "PC-A~11111111", false, out _);
        Assert.Equal(DecisaoDono.Recusa, c.Decidir(T, "PC-B~22222222", false, out var dono));
        Assert.Equal("PC-A", ControleDono.Nome(dono));
        Assert.Equal("PC-A~11111111", c.Dono(T));                                        // dono não muda
    }

    [Fact]
    public void Com_confirmacao_o_segundo_assume_e_o_primeiro_passa_a_ser_recusado()
    {
        var c = new ControleDono();
        c.Decidir(T, "PC-A~11111111", false, out _);
        Assert.Equal(DecisaoDono.Assume, c.Decidir(T, "PC-B~22222222", true, out var antigo));
        Assert.Equal("PC-A~11111111", antigo);
        Assert.Equal(DecisaoDono.Recusa, c.Decidir(T, "PC-A~11111111", false, out var dono));
        Assert.Equal("PC-B", ControleDono.Nome(dono));
    }

    [Fact]
    public void Agente_antigo_sem_computador_entra_sempre_e_nao_vira_dono()
    {
        var c = new ControleDono();
        Assert.Equal(DecisaoDono.Aceita, c.Decidir(T, null, false, out _));
        Assert.Null(c.Dono(T));
        c.Decidir(T, "PC-A~11111111", false, out _);
        Assert.Equal(DecisaoDono.Aceita, c.Decidir(T, "", false, out _));                // loja em versão antiga não para
    }

    [Theory]
    [InlineData(null, "PC-A~1", "PC-A~1", true)]      // dono conectado: o antigo espera
    [InlineData(null, "PC-A~1", null, false)]         // dono fora do ar: entra como antes
    [InlineData(null, null, null, false)]             // trinca sem dono (loja toda em versão antiga)
    [InlineData(null, "PC-A~1", "", false)]           // quem está conectado é outro antigo
    [InlineData("PC-B~2", "PC-A~1", "PC-A~1", false)] // agente novo segue a regra do EMUSO, não esta
    public void Agente_antigo_so_espera_com_o_dono_conectado(string? maquina, string? dono, string? conectado, bool esperado)
        => Assert.Equal(esperado, ControleDono.AntigoDeveEsperar(maquina, dono, conectado));

    [Fact]
    public void Outra_serie_do_mesmo_cnpj_e_outro_dono()
    {
        var c = new ControleDono();
        c.Decidir(T, "PC-A~11111111", false, out _);
        Assert.Equal(DecisaoDono.Aceita, c.Decidir("27644092000107|65|002", "PC-B~22222222", false, out _));
    }

    [Fact]
    public void Dono_sobrevive_ao_reinicio_do_servidor()
    {
        var arq = Path.Combine(Path.GetTempPath(), "donos-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new ControleDono(arq).Decidir(T, "PC-A~11111111", false, out _);
            Assert.Equal(DecisaoDono.Recusa, new ControleDono(arq).Decidir(T, "PC-B~22222222", false, out _));
        }
        finally { File.Delete(arq); File.Delete(arq + ".tmp"); }
    }

    [Fact]
    public void Ola_leva_o_computador_na_6a_posicao_e_assumir_na_7a()
    {
        var cfg = new AgentConfig { Cnpj = "27644092000107", Serie = "001", Modelo = "65" };
        string L(string? imp, string? maq, bool assumir) => Encoding.UTF8.GetString(Protocolo.LinhaOla(cfg, "1.10.0", imp, maq, assumir)).TrimEnd('\n');
        Assert.Equal("OLA 27644092000107 001 65 1.10.0 G250 PC-A~11111111", L("G250", "PC-A~11111111", false));
        Assert.Equal("OLA 27644092000107 001 65 1.10.0 - PC-A~11111111 ASSUMIR", L(null, "PC-A~11111111", true));
        Assert.Equal("OLA 27644092000107 001 65 1.10.0 G250", L("G250", null, true));     // sem computador não há o que assumir
    }
}
