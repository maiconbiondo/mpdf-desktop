using System.IO;
using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

public class LinhaDeComandoNavegadoresTests
{
    [Theory]
    [InlineData("--navegadores=ligar", ComandoNavegadores.Ligar)]
    [InlineData("--NAVEGADORES=Desligar", ComandoNavegadores.Desligar)]
    [InlineData(" --navegadores=instalacao ", ComandoNavegadores.Instalacao)]
    [InlineData("--navegadores=talvez", ComandoNavegadores.Invalido)]
    [InlineData("--navegadores", ComandoNavegadores.Invalido)]
    [InlineData("--navegadores=", ComandoNavegadores.Invalido)]
    public void Ler_ReconheceOModo(string arg, ComandoNavegadores esperado) =>
        Assert.Equal(esperado, LinhaDeComandoNavegadores.Ler([arg]));

    [Fact] // em qualquer posição (o RMM pode pôr outro argumento antes)
    public void Ler_EmQualquerPosicao() =>
        Assert.Equal(ComandoNavegadores.Ligar, LinhaDeComandoNavegadores.Ler(["/x", "--navegadores=ligar"]));

    [Theory]
    [InlineData]
    [InlineData("C:\\pasta\\arquivo.pdf")]
    [InlineData("--bandeja")]
    [InlineData("/update")]
    [InlineData("--navegadoresx=ligar")]
    public void Ler_SemOArgumento_Nenhum(params string[] args) =>
        Assert.Equal(ComandoNavegadores.Nenhum, LinhaDeComandoNavegadores.Ler(args));

    [Fact]
    public void Executar_Ligar_Codigo0_ELinhaAscii()
    {
        var reg = new RegistroFalso();
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Ligar, new GravadorDePoliticas(reg));

        Assert.Equal(0, r.Codigo);
        Assert.False(r.Erro);
        Assert.StartsWith("mPDF --navegadores=ligar: ok", r.Linha);
        Assert.Contains("criados=Edge,Chrome,Brave,Firefox,FirefoxHandlers", r.Linha);
        Assert.All(r.Linha, c => Assert.True(c < 128, $"caractere não ASCII: {c}"));
        Assert.Equal(1, reg.Ler(@"SOFTWARE\Policies\Microsoft\Edge", "AlwaysOpenPdfExternally"));
    }

    [Fact] // sem admin: código 5 (ERROR_ACCESS_DENIED), mensagem de erro e nada gravado
    public void Executar_SemAdmin_Codigo5()
    {
        var reg = new RegistroFalso { NegarEscrita = true };
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Ligar, new GravadorDePoliticas(reg));

        Assert.Equal(LinhaDeComandoNavegadores.CodigoSemPermissao, r.Codigo);
        Assert.Equal(5, r.Codigo);
        Assert.True(r.Erro);
        Assert.Contains("administrador", r.Linha);
        Assert.Single(reg.Nomes); // só o registro do instalador
    }

    [Fact]
    public void Executar_SecurityException_TambemESemPermissao()
    {
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Desligar, new GravadorDePoliticas(new RegistroQueLanca(new System.Security.SecurityException("x"))));
        Assert.Equal(5, r.Codigo);
    }

    [Fact] // qualquer outra falha: código 1, mensagem, nunca exceção crua
    public void Executar_OutroErro_Codigo1()
    {
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Ligar, new GravadorDePoliticas(new RegistroQueLanca(new IOException("disco"))));
        Assert.Equal(1, r.Codigo);
        Assert.True(r.Erro);
        Assert.Contains("disco", r.Linha);
    }

    [Fact]
    public void Executar_Invalido_Codigo2_SemTocarNoRegistro()
    {
        var reg = new RegistroFalso();
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Invalido, new GravadorDePoliticas(reg));
        Assert.Equal(2, r.Codigo);
        Assert.True(r.Erro);
        Assert.Contains("ligar|desligar", r.Linha);
        Assert.Equal(0, reg.Gravacoes);
    }

    [Fact]
    public void Executar_InstalacaoDepoisDeDesligar_Codigo0_MantidoDesligado()
    {
        var reg = new RegistroFalso();
        var g = new GravadorDePoliticas(reg);
        g.Desligar();

        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Instalacao, g);

        Assert.Equal(0, r.Codigo);
        Assert.Contains("mantido desligado", r.Linha);
        Assert.Null(reg.Ler(@"SOFTWARE\Policies\Microsoft\Edge", "AlwaysOpenPdfExternally"));
    }

    [Fact]
    public void Executar_LigarComPoliticaDeOutroDono_MencionaNaLinha()
    {
        var reg = new RegistroFalso();
        reg.Definir(@"SOFTWARE\Policies\Google\Chrome", "AlwaysOpenPdfExternally", 0);
        var r = LinhaDeComandoNavegadores.Executar(ComandoNavegadores.Ligar, new GravadorDePoliticas(reg));
        Assert.Equal(0, r.Codigo);
        Assert.Contains("de-outro-dono=Chrome", r.Linha);
    }

    [Theory] // sem a task fileassoc: código 3, linha de erro, nada gravado (ligar e instalacao)
    [InlineData(ComandoNavegadores.Ligar)]
    [InlineData(ComandoNavegadores.Instalacao)]
    public void Executar_SemOMpdfRegistrado_Codigo3(ComandoNavegadores c)
    {
        var reg = new RegistroFalso(mpdfRegistrado: false);
        var r = LinhaDeComandoNavegadores.Executar(c, new GravadorDePoliticas(reg));
        Assert.Equal(3, r.Codigo);
        Assert.True(r.Erro);
        Assert.Contains("nao registrado", r.Linha);
        Assert.Equal(0, reg.Gravacoes);
        Assert.All(r.Linha, ch => Assert.True(ch < 128));
    }

    private sealed class RegistroQueLanca(Exception ex) : IRegistroDaMaquina
    {
        // o mPDF está registrado (instalador com fileassoc); só as gravações falham
        public object? Ler(string chave, string nome) =>
            chave == PoliticasDosNavegadores.ChaveAplicativosRegistrados ? @"Software\mPDF\Capabilities" : null;
        public void GravarDword(string chave, string nome, int valor) => throw ex;
        public void GravarMultiTexto(string chave, string nome, string[] valor) => throw ex;
        public void Apagar(string chave, string nome) => throw ex;
    }
}
