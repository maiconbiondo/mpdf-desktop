using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using mPdf.Editing;
using Xunit;

namespace mPdf.App.Tests;

/// "Ir para a página": campo de acesso rápido na barra superior ("[ 12 ] de 340"). Aqui ficam as regras
/// PURAS (interpretar o que foi digitado, limitar a 1..N, saltar, primeira/anterior/próxima/última, a
/// página corrente no fim da rolagem e a escolha de layout responsivo da barra). A fiação da janela
/// (Ctrl+G, foco, guarda das teclas) é provada em `IrParaPaginaJanelaTests`.
public class IrParaPaginaTests
{
    private static DocumentViewModel Abrir30() =>
        new(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf")));

    // ───────────── Interpretar o texto digitado ─────────────

    [Theory]
    [InlineData("12", 30, 12)]
    [InlineData(" 7 ", 30, 7)]
    [InlineData("1", 30, 1)]
    [InlineData("30", 30, 30)]
    [InlineData("007", 30, 7)]
    [InlineData("0", 30, 1)]              // abaixo do intervalo -> primeira
    [InlineData("31", 30, 30)]            // acima do intervalo -> última
    [InlineData("999", 30, 30)]
    [InlineData("99999999999999", 30, 30)] // não cabe num int -> última, sem estourar
    public void Interpretar_NumeroValido_LimitaAoIntervalo(string texto, int total, int esperado)
        => Assert.Equal(esperado, NavegacaoDePagina.Interpretar(texto, total));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1a")]
    [InlineData("-3")]
    [InlineData("+3")]
    [InlineData("1 2")]
    [InlineData("2,5")]
    [InlineData("١٢")] // dígitos não-ASCII (árabe-índicos): char.IsDigit aceitaria; o campo não
    public void Interpretar_VazioOuInvalido_DevolveNulo(string? texto)
        => Assert.Null(NavegacaoDePagina.Interpretar(texto, 30));

    [Fact]
    public void Interpretar_DocumentoSemPaginas_DevolveNulo()
        => Assert.Null(NavegacaoDePagina.Interpretar("1", 0));

    // ───────────── Saltar (comando do campo) ─────────────

    [Fact]
    public void IrParaPagina_Digitada_MudaPaginaAtualEPedeRolagem()
    {
        using var doc = Abrir30();
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        doc.IrParaPaginaCommand.Execute("12");

        Assert.Equal(12, doc.CurrentPage);
        Assert.Equal(new[] { 11 }, pedidos); // evento é 0-based
        Assert.Equal("Página 12 de 30", doc.PageCountLabel);
        Assert.True(doc.Thumbnails[11].IsCurrent);
    }

    [Fact]
    public void IrParaPagina_ForaDoIntervalo_VaiParaALimite()
    {
        using var doc = Abrir30();
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        doc.IrParaPaginaCommand.Execute("500");
        Assert.Equal(30, doc.CurrentPage);

        doc.IrParaPaginaCommand.Execute("0");
        Assert.Equal(1, doc.CurrentPage);

        Assert.Equal(new[] { 29, 0 }, pedidos);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData(null)]
    public void IrParaPagina_Invalido_NaoMexeEmNada(string? texto)
    {
        using var doc = Abrir30();
        doc.IrParaPaginaCommand.Execute("8");
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        doc.IrParaPaginaCommand.Execute(texto);

        Assert.Equal(8, doc.CurrentPage);
        Assert.Empty(pedidos);
    }

    [Fact]
    public void IrParaPagina_MesmaPagina_AindaPedeRolagem()
    {
        // O usuário rolou pro meio da página 5 e digita "5": deve voltar ao TOPO dela (o evento sempre
        // dispara, mesma convenção do ScrollToPageRequested).
        using var doc = Abrir30();
        doc.IrParaPaginaCommand.Execute("5");
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        doc.IrParaPaginaCommand.Execute("5");

        Assert.Equal(new[] { 4 }, pedidos);
    }

    [Fact]
    public void IrParaPaginaNumero_DevolveAPaginaOndeParou()
    {
        using var doc = Abrir30();
        Assert.Equal(30, doc.IrParaPaginaNumero(77));
        Assert.Equal(1, doc.IrParaPaginaNumero(-4));
        Assert.Equal(13, doc.IrParaPaginaNumero(13));
    }

    // ───────────── Primeira / anterior / próxima / última ─────────────

    [Fact]
    public void Passos_NavegamELimitamNasPontas()
    {
        using var doc = Abrir30();
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        Assert.False(doc.PrimeiraPaginaCommand.CanExecute(null));
        Assert.False(doc.PaginaAnteriorCommand.CanExecute(null));
        Assert.True(doc.ProximaPaginaCommand.CanExecute(null));
        Assert.True(doc.UltimaPaginaCommand.CanExecute(null));

        doc.ProximaPaginaCommand.Execute(null);
        Assert.Equal(2, doc.CurrentPage);
        doc.UltimaPaginaCommand.Execute(null);
        Assert.Equal(30, doc.CurrentPage);

        Assert.False(doc.ProximaPaginaCommand.CanExecute(null));
        Assert.False(doc.UltimaPaginaCommand.CanExecute(null));
        Assert.True(doc.PaginaAnteriorCommand.CanExecute(null));

        doc.PaginaAnteriorCommand.Execute(null);
        Assert.Equal(29, doc.CurrentPage);
        doc.PrimeiraPaginaCommand.Execute(null);
        Assert.Equal(1, doc.CurrentPage);

        Assert.Equal(new[] { 1, 29, 28, 0 }, pedidos);
    }

    [Fact]
    public void Passos_CanExecuteAcompanhaARolagem()
    {
        using var doc = Abrir30();
        int avisos = 0;
        doc.ProximaPaginaCommand.CanExecuteChanged += (_, _) => avisos++;

        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        doc.UpdateCurrentPageFromScroll(alturaPagina * 40); // além do fim -> última

        Assert.Equal(30, doc.CurrentPage);
        Assert.True(avisos > 0, "CanExecuteChanged não disparou quando a página mudou pela rolagem");
        Assert.False(doc.ProximaPaginaCommand.CanExecute(null));
    }

    [Fact]
    public void DocumentoDeUmaPagina_TodosOsPassosDesabilitados()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf")));
        Assert.False(doc.PrimeiraPaginaCommand.CanExecute(null));
        Assert.False(doc.PaginaAnteriorCommand.CanExecute(null));
        Assert.False(doc.ProximaPaginaCommand.CanExecute(null));
        Assert.False(doc.UltimaPaginaCommand.CanExecute(null));
        Assert.Equal(1, doc.PageCount);
    }

    // ───────────── Contagem de páginas muda (organizador / recarga) ─────────────

    [Fact]
    public void PageCount_AcompanhaARecargaDoDocumento()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf")));
        var mudou = new List<string?>();
        doc.PropertyChanged += (_, e) => mudou.Add(e.PropertyName);
        Assert.False(doc.ProximaPaginaCommand.CanExecute(null));

        doc.Session.Apply(Fixtures.ThirtyPages());

        Assert.Equal(30, doc.PageCount);
        Assert.Contains(nameof(DocumentViewModel.PageCount), mudou);
        Assert.True(doc.ProximaPaginaCommand.CanExecute(null));
        Assert.Equal(30, doc.IrParaPaginaNumero(30)); // o limite segue a contagem NOVA
    }

    [Fact]
    public void DocumentoEncolhe_LimiteSegueAContagemNova()
    {
        using var doc = Abrir30();
        doc.IrParaPaginaCommand.Execute("25");

        doc.Session.Apply(Fixtures.A4());

        Assert.Equal(1, doc.PageCount);
        Assert.Equal(1, doc.CurrentPage);
        doc.IrParaPaginaCommand.Execute("25");
        Assert.Equal(1, doc.CurrentPage);
    }

    // ───────────── Páginas giradas ─────────────

    [Fact]
    public void PaginasGiradas_SaltoEPaginaDaRolagemConcordam()
    {
        // 10 primeiras páginas giradas 90° (altura EXIBIDA diferente): o salto pede o topo da página 12 e a
        // rolagem até esse topo devolve 12 — o cálculo usa a altura exibida das giradas.
        using var doc = Abrir30();
        doc.Session.Apply(PdfEditorFactory.Create().RotatePages(Fixtures.ThirtyPages(), Enumerable.Range(0, 10).ToArray(), 90));
        Assert.NotEqual(doc.Pages[0].DisplayHeight, doc.Pages[20].DisplayHeight);
        var pedidos = new List<int>();
        doc.ScrollToPageRequested += pedidos.Add;

        doc.IrParaPaginaCommand.Execute("12");
        doc.EsquecerPaginaPedida();
        doc.UpdateCurrentPageFromScroll(doc.PageTopOffsetPx(pedidos.Single()));

        Assert.Equal(12, doc.CurrentPage);
    }

    // ───────────── Cada aba tem sua página ─────────────

    [Fact]
    public void DuasAbas_SaltoNumaNaoAfetaAOutra()
    {
        using var a = Abrir30();
        using var b = Abrir30();
        a.IrParaPaginaCommand.Execute("17");
        Assert.Equal(17, a.CurrentPage);
        Assert.Equal(1, b.CurrentPage);
    }

    // ───────────── Fim da rolagem: a página pedida vence ─────────────

    [Fact]
    public void FimDaRolagem_MantemAPaginaPedida()
    {
        // Saltar pra ÚLTIMA página: o ScrollViewer satura no fim e o topo da tela mostra a penúltima —
        // sem esta regra o campo mostraria "29" logo depois de o usuário digitar "30".
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5; // o fim da rolagem cai no meio da página 29

        doc.IrParaPaginaCommand.Execute("30");
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(30, doc.CurrentPage);
    }

    [Fact]
    public void FimDaRolagem_SemPedido_UsaAPaginaDoTopo()
    {
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;

        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(29, doc.CurrentPage);
    }

    [Fact]
    public void PassosIntermediariosDaRolagem_NaoEsquecemOPedido()
    {
        // O viewer converge pro alvo em vários ScrollChanged (virtualização ajusta o extent no caminho):
        // offsets intermediários fora do fim NÃO podem apagar o pedido antes de a rolagem chegar lá.
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;

        doc.IrParaPaginaCommand.Execute("30");
        doc.UpdateCurrentPageFromScroll(alturaPagina * 20 + 1, fim);
        Assert.Equal(21, doc.CurrentPage);
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(30, doc.CurrentPage);
    }

    [Fact]
    public void EntradaDoUsuario_EsqueceOPedido()
    {
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;

        doc.IrParaPaginaCommand.Execute("30");
        doc.UpdateCurrentPageFromScroll(fim, fim);
        Assert.Equal(30, doc.CurrentPage);

        doc.EsquecerPaginaPedida(); // o viewer chama isto na roda/clique/tecla do usuário
        doc.UpdateCurrentPageFromScroll(alturaPagina * 10 + 1, fim);
        Assert.Equal(11, doc.CurrentPage);
        doc.UpdateCurrentPageFromScroll(fim, fim); // voltou ao fim rolando: vale a página do topo
        Assert.Equal(29, doc.CurrentPage);
    }

    [Fact]
    public void Recarga_EsqueceOPedido()
    {
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;
        doc.IrParaPaginaCommand.Execute("30");

        doc.Session.Apply(Fixtures.ThirtyPages());
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(29, doc.CurrentPage);
    }

    [Fact]
    public void FimDaRolagem_PedidoAcimaDoTopo_NaoPuxaPraTras()
    {
        // Pediu a 3 (o salto nunca sobe pra lá se a 3 já está no topo); um fim de rolagem que mostra a
        // 29 no topo nunca pode virar "3".
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;

        doc.IrParaPaginaCommand.Execute("3");
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(29, doc.CurrentPage);
    }

    // ───────────── Navegação de fora do campo esquece o pedido (revisão I2) ─────────────

    [Fact]
    public void NavegacaoParaOutraPagina_EsqueceOPedido()
    {
        // Miniatura/sumário/campo/assinatura levam o leitor a OUTRA página: um pedido antigo do campo não pode
        // reaparecer depois no fim da rolagem (antes: miniatura 28 no fim mostrava "30").
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;
        doc.IrParaPaginaCommand.Execute("30");
        doc.UpdateCurrentPageFromScroll(fim, fim);
        Assert.Equal(30, doc.CurrentPage);

        doc.EsquecerPaginaPedidaSeDiferente(9);            // miniatura 10
        doc.UpdateCurrentPageFromScroll(alturaPagina * 9 + 1, fim);
        doc.EsquecerPaginaPedidaSeDiferente(27);           // miniatura 28 (alvo limitado ao fim da rolagem)
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(29, doc.CurrentPage);
    }

    [Fact]
    public void PedidoDeRolagemDoProprioSalto_MantemOPedido()
    {
        using var doc = Abrir30();
        double alturaPagina = doc.Pages[0].DisplayHeight + 12;
        double fim = alturaPagina * 28.5;
        doc.IrParaPaginaCommand.Execute("30");

        doc.EsquecerPaginaPedidaSeDiferente(29); // o viewer recebe o pedido do próprio salto
        doc.UpdateCurrentPageFromScroll(fim, fim);

        Assert.Equal(30, doc.CurrentPage);
    }

    // ───────────── Modo organizador (revisão I3) ─────────────

    [Fact]
    public void Organizador_SaltoSelecionaAPaginaEPedeRolagemDaGrade()
    {
        using var doc = Abrir30();
        doc.IsOrganizerOpen = true;
        Assert.NotNull(doc.Organizer);
        var pedidosGrade = new List<int>();
        doc.OrganizerPaginaPedida += pedidosGrade.Add;

        doc.IrParaPaginaCommand.Execute("12");

        Assert.Equal(new[] { 11 }, doc.Organizer!.SelectedIndexes);
        Assert.Equal(new[] { 11 }, pedidosGrade);
        Assert.Equal(12, doc.CurrentPage);

        doc.ProximaPaginaCommand.Execute(null);
        Assert.Equal(new[] { 12 }, doc.Organizer.SelectedIndexes);

        doc.IsOrganizerOpen = false; // "Concluir" cai na página pedida
        Assert.Equal(13, doc.CurrentPage);
    }

    [Fact]
    public void ForaDoOrganizador_SaltoNaoPedeRolagemDaGrade()
    {
        using var doc = Abrir30();
        var pedidosGrade = new List<int>();
        doc.OrganizerPaginaPedida += pedidosGrade.Add;
        doc.IrParaPaginaCommand.Execute("12");
        Assert.Empty(pedidosGrade);
    }

    // ───────────── Layout responsivo da barra ─────────────

    [Theory]
    // livre, completo, semExtremos, soCampo, rotuloLote -> nível, recolheRotulo
    [InlineData(400, 210, 150, 95, 92, NivelNavegador.Completo, false)]
    [InlineData(210, 210, 150, 95, 92, NivelNavegador.Completo, false)]
    [InlineData(200, 210, 150, 95, 92, NivelNavegador.SemExtremos, false)]
    [InlineData(100, 210, 150, 95, 92, NivelNavegador.SoCampo, false)]
    [InlineData(34, 210, 150, 95, 92, NivelNavegador.SoCampo, true)]   // 1200px: só cabe sem o rótulo
    [InlineData(60, 210, 150, 95, 92, NivelNavegador.SemExtremos, true)]
    [InlineData(-500, 210, 150, 95, 92, NivelNavegador.SoCampo, true)] // não cabe de jeito nenhum
    public void Layout_EscolheOMaiorNivelQueCabe(double livre, double completo, double semExtremos, double soCampo,
        double rotuloLote, NivelNavegador nivel, bool recolheRotulo)
    {
        var (n, r, cabe) = NavegadorPaginaLayout.Escolher(livre, completo, semExtremos, soCampo, rotuloLote);
        Assert.Equal(nivel, n);
        Assert.Equal(recolheRotulo, r);
        Assert.Equal(livre + rotuloLote >= soCampo, cabe);
    }
}
