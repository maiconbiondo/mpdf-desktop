using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests;

// feat/impressao-paginas: os paginadores aceitam uma LISTA ORDENADA de páginas (0-based) em vez de um
// PageRange único. GetPage(n) tem de cair na página-fonte certa — provado pelo mapeamento E pelo pixel
// (a folha n do paginador-subconjunto é idêntica à folha da página-fonte no paginador do documento todo).
public class PaginatorPaginasTests
{
    private static string Fixture => Path.Combine(Fixtures.Root, "fixture-30p.pdf"); // 30 páginas
    private static readonly Size A4 = new(794, 1123);

    [Fact]
    public void Simples_ListaArbitraria_MapeiaNaOrdem()
    {
        using var s = DocumentSession.Open(Fixture);
        var p = PdfPrintPaginator.ParaPaginas(s, 300, [4, 0, 2]);
        try
        {
            Assert.Equal(3, p.PageCount);
            Assert.Equal(4, p.PaginaFonte(0));
            Assert.Equal(0, p.PaginaFonte(1));
            Assert.Equal(2, p.PaginaFonte(2));
        }
        finally { p.Dispose(); }
    }

    [Fact] // índice fora do documento é descartado (defesa), a ordem do resto fica
    public void Simples_IndicesForaDoDocumento_Descartados()
    {
        using var s = DocumentSession.Open(Fixture);
        var p = PdfPrintPaginator.ParaPaginas(s, 300, [29, 30, -1, 3]);
        try { Assert.Equal(new[] { 29, 3 }, p.PaginasFonte); } finally { p.Dispose(); }
    }

    [Fact] // chamadores antigos (PageRange / null) seguem iguais — Explorer imprime tudo
    public void Simples_PageRangeENull_ContinuamIguais()
    {
        using var s = DocumentSession.Open(Fixture);
        var todas = new PdfPrintPaginator(s, 300, range: null);
        var faixa = new PdfPrintPaginator(s, 300, new System.Windows.Controls.PageRange(5, 7));
        try
        {
            Assert.Equal(Enumerable.Range(0, 30), todas.PaginasFonte);
            Assert.Equal(new[] { 4, 5, 6 }, faixa.PaginasFonte);
        }
        finally { todas.Dispose(); faixa.Dispose(); }
    }

    [Fact]
    public void Imposto_NUp2_FolhasComAsPaginasDaLista()
    {
        using var s = DocumentSession.Open(Fixture);
        var p = ImposedPrintPaginator.ParaPaginas(s, new LayoutImpressao { NUp = 2 }, 150, [4, 0, 2]);
        try
        {
            p.PageSize = A4;
            Assert.Equal(2, p.PageCount);                       // ceil(3/2)
            Assert.Equal(new[] { 4, 0 }, p.PaginasDaFolha(0));
            Assert.Equal(new[] { 2 }, p.PaginasDaFolha(1));
        }
        finally { p.Dispose(); }
    }

    [Fact] // DECISÃO: livreto impõe SÓ as páginas escolhidas (o subconjunto vira o livreto, completado com brancas)
    public void Imposto_Livreto_ImpoeSoOSubconjunto()
    {
        using var s = DocumentSession.Open(Fixture);
        // 3 páginas (11, 13, 15) -> livreto de 4 posições = 2 faces; a 4ª posição é branca (-1).
        var p = ImposedPrintPaginator.ParaPaginas(s, new LayoutImpressao { Livreto = true }, 150, [10, 12, 14]);
        try
        {
            p.PageSize = new Size(1123, 794);
            Assert.Equal(2, p.PageCount);
            Assert.Equal(new[] { -1, 10 }, p.PaginasDaFolha(0)); // frente: [4ª(branca), 1ª]
            Assert.Equal(new[] { 12, 14 }, p.PaginasDaFolha(1)); // verso:  [2ª, 3ª]
        }
        finally { p.Dispose(); }
    }

    [Fact]
    public void Imposto_PageRangeENull_ContinuamIguais()
    {
        using var s = DocumentSession.Open(Fixture);
        var faixa = new ImposedPrintPaginator(s, new LayoutImpressao { NUp = 4 }, 150, new System.Windows.Controls.PageRange(1, 8));
        try
        {
            faixa.PageSize = A4;
            Assert.Equal(2, faixa.PageCount);
            Assert.Equal(new[] { 4, 5, 6, 7 }, faixa.PaginasDaFolha(1));
        }
        finally { faixa.Dispose(); }
    }

    // ---- prova por pixel: GetPage(n) desenha a página-fonte certa ----
    [Fact]
    public void Simples_GetPage_DesenhaAPaginaFonteCerta() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture);
        var todas = PrintService.PreparePaginator(s, 72, null, A4);
        var sub = PdfPrintPaginator.ParaPaginas(s, 72, [6, 1]);
        sub.PageSize = A4;
        try
        {
            byte[] sub0 = Pixels(sub.GetPage(0)), sub1 = Pixels(sub.GetPage(1));
            Assert.Equal(Pixels(todas.GetPage(6)), sub0);
            Assert.Equal(Pixels(todas.GetPage(1)), sub1);
            Assert.NotEqual(Pixels(todas.GetPage(0)), sub0); // controle: as páginas da fixture diferem entre si
        }
        finally { todas.Dispose(); sub.Dispose(); }
    });

    [Fact]
    public void Imposto_GetPage_DesenhaAPaginaFonteCerta() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture);
        var layout = new LayoutImpressao { NUp = 1 };
        var todas = new ImposedPrintPaginator(s, layout, 72, range: null) { PageSize = A4 };
        var sub = ImposedPrintPaginator.ParaPaginas(s, layout, 72, [9, 3]);
        sub.PageSize = A4;
        try
        {
            byte[] sub0 = Pixels(sub.GetPage(0));
            Assert.Equal(Pixels(todas.GetPage(9)), sub0);
            Assert.Equal(Pixels(todas.GetPage(3)), Pixels(sub.GetPage(1)));
            Assert.NotEqual(Pixels(todas.GetPage(0)), sub0);
        }
        finally { todas.Dispose(); sub.Dispose(); }
    });

    private static byte[] Pixels(DocumentPage page)
    {
        int w = (int)Math.Ceiling(page.Size.Width), h = (int)Math.Ceiling(page.Size.Height);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(page.Visual);
        var px = new byte[w * h * 4];
        rtb.CopyPixels(px, w * 4, 0);
        return px;
    }

    private static void Sta(Action body)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { body(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "thread STA não terminou em 60s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
