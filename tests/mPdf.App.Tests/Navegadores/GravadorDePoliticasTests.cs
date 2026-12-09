using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

public class GravadorDePoliticasTests
{
    private const string Edge = @"SOFTWARE\Policies\Microsoft\Edge";
    private const string Chrome = @"SOFTWARE\Policies\Google\Chrome";
    private const string Brave = @"SOFTWARE\Policies\BraveSoftware\Brave";
    private const string Firefox = @"SOFTWARE\Policies\Mozilla\Firefox";
    private const string Posse = @"SOFTWARE\mPDF\Navegadores";

    private readonly RegistroFalso _reg = new();
    private GravadorDePoliticas Gravador() => new(_reg);

    [Fact] // os caminhos e nomes verificados nas docs oficiais (relatório): Chromium x3 + Firefox
    public void Ligar_CriaAsPoliticasCertasPorNavegador()
    {
        var r = Gravador().Ligar();

        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
        Assert.Equal(1, _reg.Ler(Chrome, "AlwaysOpenPdfExternally"));
        Assert.Equal(1, _reg.Ler(Brave, "AlwaysOpenPdfExternally"));
        Assert.Equal(1, _reg.Ler(Firefox, "DisableBuiltinPDFViewer"));
        var handlers = Assert.IsType<string[]>(_reg.Ler(Firefox, "Handlers"));
        var json = Assert.Single(handlers);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var pdf = doc.RootElement.GetProperty("mimeTypes").GetProperty("application/pdf");
        Assert.Equal("useSystemDefault", pdf.GetProperty("action").GetString());
        Assert.False(pdf.GetProperty("ask").GetBoolean());
        Assert.Equal("useSystemDefault", doc.RootElement.GetProperty("extensions").GetProperty("pdf").GetProperty("action").GetString());
        Assert.Equal(5, r.Criados.Count);
        Assert.Empty(r.DeOutroDono);
    }

    [Fact] // a posse fica registrada em HKLM\SOFTWARE\mPDF\Navegadores, um valor por política criada
    public void Ligar_RegistraAPosse()
    {
        Gravador().Ligar();
        foreach (var id in new[] { "Edge", "Chrome", "Brave", "Firefox", "FirefoxHandlers" })
            Assert.Equal(1, _reg.Ler(Posse, id));
    }

    [Fact]
    public void Ligar_DuasVezes_EIdempotente()
    {
        Gravador().Ligar();
        var depoisDaPrimeira = _reg.Gravacoes;
        var nomes = _reg.Nomes.Count;

        var r = Gravador().Ligar();

        Assert.Equal(depoisDaPrimeira, _reg.Gravacoes); // nenhuma gravação nova
        Assert.Equal(nomes, _reg.Nomes.Count);
        Assert.Empty(r.Criados);
        Assert.Equal(5, r.JaEramDoMpdf.Count);
    }

    [Fact] // política do administrador (=0) não é sobrescrita nem vira "nossa"
    public void Ligar_ValorDeOutroDono_NaoESobrescrito()
    {
        _reg.Definir(Chrome, "AlwaysOpenPdfExternally", 0);

        var r = Gravador().Ligar();

        Assert.Equal(0, _reg.Ler(Chrome, "AlwaysOpenPdfExternally"));
        Assert.Null(_reg.Ler(Posse, "Chrome"));
        Assert.Contains("Chrome", r.DeOutroDono);
        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally")); // os outros seguem
    }

    [Fact] // mesmo com o MESMO valor (1), um valor que já existia é do administrador: desligar não o apaga
    public void ValorIgualPreExistente_NaoVira_DoMpdf_EDesligarNaoApaga()
    {
        _reg.Definir(Edge, "AlwaysOpenPdfExternally", 1);

        Gravador().Ligar();
        Gravador().Desligar();

        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
        Assert.Null(_reg.Ler(Chrome, "AlwaysOpenPdfExternally"));
    }

    [Fact] // Handlers de outro administrador (qualquer tipo) fica intocado; o resto do Firefox segue
    public void Ligar_HandlersPreExistente_FicaIntocado()
    {
        var outro = new[] { "{\"mimeTypes\":{\"application/msword\":{\"action\":\"useSystemDefault\",\"ask\":true}}}" };
        _reg.Definir(Firefox, "Handlers", outro);

        var r = Gravador().Ligar();
        Gravador().Desligar();

        Assert.Same(outro, _reg.Ler(Firefox, "Handlers"));
        Assert.Contains("FirefoxHandlers", r.DeOutroDono);
        Assert.Null(_reg.Ler(Firefox, "DisableBuiltinPDFViewer")); // o nosso foi apagado no desligar
    }

    [Fact]
    public void Desligar_ApagaSoOsNossos_ELimpaAPosse()
    {
        _reg.Definir(Brave, "AlwaysOpenPdfExternally", 0);
        _reg.Definir(Chrome, "OutraPolitica", 7);
        Gravador().Ligar();

        var r = Gravador().Desligar();

        Assert.Null(_reg.Ler(Edge, "AlwaysOpenPdfExternally"));
        Assert.Null(_reg.Ler(Chrome, "AlwaysOpenPdfExternally"));
        Assert.Null(_reg.Ler(Firefox, "DisableBuiltinPDFViewer"));
        Assert.Null(_reg.Ler(Firefox, "Handlers"));
        Assert.Equal(0, _reg.Ler(Brave, "AlwaysOpenPdfExternally"));
        Assert.Equal(7, _reg.Ler(Chrome, "OutraPolitica"));
        foreach (var id in new[] { "Edge", "Chrome", "Brave", "Firefox", "FirefoxHandlers" })
            Assert.Null(_reg.Ler(Posse, id));
        Assert.Equal(4, r.Removidos.Count);
    }

    [Fact] // alguém trocou o nosso valor depois: desligar não apaga o valor dele, só esquece a posse
    public void Desligar_ValorNossoAlteradoPorOutro_NaoApaga()
    {
        Gravador().Ligar();
        _reg.Definir(Edge, "AlwaysOpenPdfExternally", 0);

        Gravador().Desligar();

        Assert.Equal(0, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
        Assert.Null(_reg.Ler(Posse, "Edge"));
    }

    [Fact] // a escolha de desligar (app ou RMM) sobrevive à próxima atualização silenciosa
    public void AplicarNaInstalacao_RespeitaDesligadoPeloUsuario()
    {
        Gravador().Ligar();
        Gravador().Desligar();

        var r = Gravador().AplicarNaInstalacao();

        Assert.True(r.Ignorado);
        Assert.Null(_reg.Ler(Edge, "AlwaysOpenPdfExternally"));
    }

    [Fact]
    public void AplicarNaInstalacao_SemEscolhaAnterior_Liga()
    {
        var r = Gravador().AplicarNaInstalacao();

        Assert.False(r.Ignorado);
        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
    }

    [Fact] // ligar explicitamente (app/RMM) apaga a marca de "desligado pelo usuário"
    public void Ligar_DepoisDeDesligar_LimpaAMarca()
    {
        Gravador().Desligar();
        Assert.Equal(1, _reg.Ler(Posse, "DesligadoPeloUsuario"));

        Gravador().Ligar();

        Assert.Null(_reg.Ler(Posse, "DesligadoPeloUsuario"));
        Assert.False(Gravador().Ler().DesligadoPeloUsuario);
    }

    [Fact] // sem admin: lança ANTES de mexer em qualquer política (a primeira gravação é a da posse)
    public void Ligar_SemPermissao_LancaSemDeixarNadaPelaMetade()
    {
        _reg.NegarEscrita = true;

        Assert.Throws<UnauthorizedAccessException>(() => Gravador().Ligar());
        Assert.Single(_reg.Nomes); // só o registro do instalador
    }

    [Fact]
    public void Desligar_SemPermissao_Lanca()
    {
        Gravador().Ligar();
        _reg.NegarEscrita = true;

        Assert.Throws<UnauthorizedAccessException>(() => Gravador().Desligar());
        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
    }

    [Fact]
    public void Ler_Vazio_Desligado()
    {
        var e = Gravador().Ler();
        Assert.False(e.Ligado);
        Assert.Empty(e.NavegadoresBloqueados);
    }

    [Fact]
    public void Ler_DepoisDeLigar_Ligado()
    {
        Gravador().Ligar();
        Assert.True(Gravador().Ler().Ligado);
    }

    [Fact] // política do administrador com o valor certo também conta como "ligado" (é o efeito que importa)
    public void Ler_PoliticaDoAdministradorComOValorCerto_Ligado()
    {
        _reg.Definir(Edge, "AlwaysOpenPdfExternally", 1);
        Assert.True(Gravador().Ler().Ligado);
    }

    [Fact] // política contrária de outro dono aparece pelo nome do navegador
    public void Ler_PoliticaContraria_ApareceComoBloqueada()
    {
        _reg.Definir(Chrome, "AlwaysOpenPdfExternally", 0);
        Gravador().Ligar();

        var e = Gravador().Ler();

        Assert.True(e.Ligado);
        Assert.Equal(new[] { "Chrome" }, e.NavegadoresBloqueados);
    }

    [Fact] // o registro real devolve DWORD como int; um long (ex.: QWORD posto à mão) com o mesmo número também vale
    public void Ler_DwordComoLong_TambemVale()
    {
        _reg.Definir(Edge, "AlwaysOpenPdfExternally", 1L);
        Assert.True(Gravador().Ler().Ligado);
    }

    // ---- revisão: I3 (mPDF não registrado), M1 (falha no meio), M2 (REG_SZ numérico) ----

    [Fact] // sem a task fileassoc o mPDF nem aparece como leitor: ligar recusa sem gravar nada
    public void Ligar_SemOMpdfRegistrado_RecusaSemGravar()
    {
        var reg = new RegistroFalso(mpdfRegistrado: false);
        var r = new GravadorDePoliticas(reg).Ligar();

        Assert.True(r.NaoRegistrado);
        Assert.Equal(0, reg.Gravacoes);
        Assert.Empty(reg.Nomes);
        Assert.False(new GravadorDePoliticas(reg).Ler().MpdfRegistrado);
    }

    [Fact]
    public void AplicarNaInstalacao_SemOMpdfRegistrado_Recusa()
    {
        var reg = new RegistroFalso(mpdfRegistrado: false);
        Assert.True(new GravadorDePoliticas(reg).AplicarNaInstalacao().NaoRegistrado);
        Assert.Equal(0, reg.Gravacoes);
    }

    [Fact] // desligar sempre pode (limpa o que é nosso mesmo se o registro do leitor sumiu)
    public void Desligar_SemOMpdfRegistrado_ApagaOsNossos()
    {
        Gravador().Ligar();
        _reg.Apagar(PoliticasDosNavegadores.ChaveAplicativosRegistrados, "mPDF");

        Gravador().Desligar();

        Assert.Null(_reg.Ler(Edge, "AlwaysOpenPdfExternally"));
    }

    [Fact]
    public void Ler_ComOMpdfRegistrado_Verdadeiro() => Assert.True(Gravador().Ler().MpdfRegistrado);

    [Fact] // uma gravação falha no meio: as políticas já ligadas não ficam escondidas atrás da marca de desligado
    public void Ligar_FalhaNoMeio_NaoDeixaAMarcaDeDesligado()
    {
        Gravador().Desligar();
        _reg.NegarChave = Brave;

        Assert.Throws<UnauthorizedAccessException>(() => Gravador().Ligar());

        Assert.Equal(1, _reg.Ler(Edge, "AlwaysOpenPdfExternally"));
        var estado = Gravador().Ler();
        Assert.True(estado.Ligado);
        Assert.False(estado.DesligadoPeloUsuario);
        _reg.NegarChave = null;
        Assert.False(Gravador().AplicarNaInstalacao().Ignorado); // a próxima atualização termina o serviço
    }

    [Fact] // REG_SZ "1" de outro administrador: o Chromium lê como ligado, o mPDF também
    public void Ler_TextoNumerico1_Ligado_SemBloqueio()
    {
        _reg.Definir(Chrome, "AlwaysOpenPdfExternally", "1");
        var e = Gravador().Ler();
        Assert.True(e.Ligado);
        Assert.Empty(e.NavegadoresBloqueados);
    }

    [Fact] // REG_SZ "0" é o contrário; um tipo ilegível (binário, texto) não vira acusação
    public void Ler_TextoNumerico0_Bloqueia_TipoDesconhecidoNao()
    {
        _reg.Definir(Chrome, "AlwaysOpenPdfExternally", "0");
        _reg.Definir(Edge, "AlwaysOpenPdfExternally", new byte[] { 1 });
        _reg.Definir(Brave, "AlwaysOpenPdfExternally", "talvez");

        var e = Gravador().Ler();

        Assert.False(e.Ligado);
        Assert.Equal(new[] { "Chrome" }, e.NavegadoresBloqueados);
    }
}
