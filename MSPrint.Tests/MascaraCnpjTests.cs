using MSPrintAgent;
using Xunit;

namespace MSPrint.Tests;

/// <summary>v1.9.1 — máscara do CNPJ no instalador: formata enquanto digita e não perde o cursor.</summary>
public class MascaraCnpjTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("2", "2")]
    [InlineData("27", "27")]
    [InlineData("276", "27.6")]
    [InlineData("27644", "27.644")]
    [InlineData("276440", "27.644.0")]
    [InlineData("27644092", "27.644.092")]
    [InlineData("276440920", "27.644.092/0")]
    [InlineData("276440920001", "27.644.092/0001")]
    [InlineData("2764409200010", "27.644.092/0001-0")]
    [InlineData("27644092000107", "27.644.092/0001-07")]
    public void Formata_progressivamente_sem_separador_sobrando_no_fim(string digitado, string esperado)
        => Assert.Equal(esperado, MascaraCnpj.Formatar(digitado));

    [Theory]
    [InlineData("27.644.092/0001-07")]          // já formatado: não muda (o TextChanged para aqui)
    [InlineData("27644092000107")]
    [InlineData(" 27 644 092 0001 07 ")]
    [InlineData("CNPJ: 27.644.092/0001-07")]    // colado com rótulo
    public void Colar_com_ou_sem_pontuacao_da_no_mesmo(string colado)
        => Assert.Equal("27.644.092/0001-07", MascaraCnpj.Formatar(colado));

    [Fact]
    public void Digito_a_mais_e_cortado()
        => Assert.Equal("27.644.092/0001-07", MascaraCnpj.Formatar("2764409200010799"));

    [Fact]
    public void O_que_vai_para_o_ini_continua_sendo_so_os_14_digitos()
        => Assert.Equal("27644092000107", MascaraCnpj.SoDigitos(MascaraCnpj.Formatar("27644092000107")));

    [Theory]
    [InlineData("27.644", 0, 0)]
    [InlineData("27.644", 2, 2)]    // depois do 2º dígito: antes do ponto
    [InlineData("27.644", 3, 4)]    // depois do 3º dígito: pula o ponto
    [InlineData("27.644.092/0001-07", 14, 18)]
    [InlineData("27.644", 9, 6)]    // pediu mais dígitos do que há: fim do texto
    public void Cursor_volta_para_depois_do_mesmo_digito(string formatado, int digitosAntes, int esperado)
        => Assert.Equal(esperado, MascaraCnpj.PosicaoDoCursor(formatado, digitosAntes));
}
