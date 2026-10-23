using System.IO;
using System.Windows;
using mPdf.App.Services;
using mPdf.Editing;
using Xunit;

namespace mPdf.App.Tests;

// Revisão impressao-paginas I-3 / M-14 / M-15: o "Salvar PDF" e a impressão saem da MESMA imposição
// (ImposedPrintPaginator: mesma lista, mesmos tamanhos por posição, mesma rotação), provado lado a lado
// em vários layouts e seleções; páginas giradas/de tamanho diferente num subconjunto; casos de livreto.
public class ImpressaoMapeamentoTests
{
    private static string Fixture30 => Path.Combine(Fixtures.Root, "fixture-30p.pdf");
    private static readonly Size A4 = new(794, 1123);

    private static string Mapa(IEnumerable<ColocacaoFolha> col) =>
        string.Join(" ", col.Select(c => $"{c.Folha}:{c.PaginaFonte}@{c.Rotacao}"));

    [Theory]
    [InlineData("todas", "", "ambas", 1, false, false)]
    [InlineData("pers", "9, 2, 5", "impares", 2, false, false)]
    [InlineData("pers", "1-6", "ambas", 4, true, false)]
    [InlineData("pers", "8-3", "pares", 4, false, false)]
    [InlineData("pers", "3-7", "ambas", 1, false, true)]
    [InlineData("todas", "", "ambas", 1, false, true)]
    [InlineData("pers", "27-30", "ambas", 1, false, true)]
    public void SalvarPdf_EImpressao_MesmaImposicao(string modo, string texto, string paridade, int nUp, bool vertical, bool livreto) =>
        ImpressaoRevisaoTests.Dialogo(Fixture30, 0, null, (_, d) =>
        {
            if (modo == "pers") { d.RadPersonalizado.IsChecked = true; d.TxtPaginas.Text = texto; }
            if (paridade == "impares") d.RadImpares.IsChecked = true;
            if (paridade == "pares") d.RadPares.IsChecked = true;
            var nupRadio = nUp switch { 2 => d.NUp2, 4 => d.NUp4, _ => d.NUp1 };
            nupRadio.IsChecked = true;
            if (vertical) d.OrdemV.IsChecked = true;
            if (livreto) d.ChkLivreto.IsChecked = true;
            Assert.True(d.BtnImprimir.IsEnabled);

            var (pdf, _, _) = d.CalcularColocacoesPdf();
            var pag = d.CriarPaginador(72);
            try
            {
                Assert.NotEmpty(pdf);
                Assert.Equal(Mapa(pag.ColocacoesImpressao()), Mapa(pdf));
                Assert.Equal(pag.PageCount, pdf.Max(c => c.Folha) + 1);
                // exatamente as páginas escolhidas (cada uma uma vez) vão pro PDF, além das brancas do livreto
                Assert.Equal(d.PaginasSelecionadas.Order(), pdf.Where(c => c.PaginaFonte >= 0).Select(c => c.PaginaFonte).Order());
                if (!livreto) // fora do livreto, a ordem de leitura do PDF é a ordem da lista
                    Assert.Equal(d.PaginasSelecionadas, pdf.Select(c => c.PaginaFonte));
            }
            finally { pag.Dispose(); }
        });

    // ---- M-14: subconjunto com página girada (tamanho diferente das outras) ----
    [Fact]
    public void Subconjunto_ComPaginaGirada_TamanhoERotacaoPorPosicao()
    {
        byte[] girado = PdfEditorFactory.Create().RotatePages(File.ReadAllBytes(Fixture30), [2], 90); // pág. 3 paisagem
        // 1 por folha, folha retrato: a página 3 (paisagem) gira 90; a 1 (retrato) não.
        var p1 = ImposedPrintPaginator.ParaPaginas(girado, new LayoutImpressao { NUp = 1 }, 72, [2, 0]);
        // 2 por folha, folha retrato: células paisagem -> retratos giram, a paisagem não.
        var p2 = ImposedPrintPaginator.ParaPaginas(girado, new LayoutImpressao { NUp = 2 }, 72, [0, 2, 1]);
        try
        {
            p1.PageSize = A4; p2.PageSize = A4;
            Assert.Equal("0:2@90 1:0@0", Mapa(p1.ColocacoesImpressao()));
            Assert.Equal("0:2@90 1:0@0", Mapa(p1.ColocacoesPdf(595, 842)));
            Assert.Equal("0:0@90 0:2@0 1:1@90", Mapa(p2.ColocacoesImpressao()));
            Assert.Equal("0:0@90 0:2@0 1:1@90", Mapa(p2.ColocacoesPdf(595, 842)));
            // o retângulo da página girada tem a proporção DELA (não da página 1 da lista)
            var c = p2.ColocacoesImpressao()[1];
            Assert.True(c.LarguraPt > c.AlturaPt);
        }
        finally { p1.Dispose(); p2.Dispose(); }
    }

    // ---- M-15: livreto ----
    private static string Folhas(ImposedPrintPaginator p) =>
        string.Join(" | ", Enumerable.Range(0, p.PageCount).Select(f => string.Join(",", p.PaginasDaFolha(f))));

    [Theory]
    [InlineData(new[] { 0, 1, 2, 3, 4 }, "-1,0 | 1,-1 | -1,2 | 3,4")]   // 5 páginas: 3 brancas, 2 folhas de papel
    [InlineData(new[] { 7, 6, 5, 4 }, "4,7 | 6,5")]                     // "8-5" invertido: a ordem da lista manda
    [InlineData(new[] { 26, 27, 28, 29 }, "29,26 | 27,28")]             // inclui a ÚLTIMA página do documento
    [InlineData(new[] { 10, 12, 14 }, "-1,10 | 12,14")]
    public void Livreto_DoSubconjunto(int[] paginas, string esperado)
    {
        using var s = mPdf.Documents.DocumentSession.Open(Fixture30);
        var p = ImposedPrintPaginator.ParaPaginas(s, new LayoutImpressao { Livreto = true }, 72, paginas);
        try { p.PageSize = new Size(1123, 794); Assert.Equal(esperado, Folhas(p)); }
        finally { p.Dispose(); }
    }

    [Fact]
    public void ListaVazia_ZeroFolhas()
    {
        using var s = mPdf.Documents.DocumentSession.Open(Fixture30);
        var p = ImposedPrintPaginator.ParaPaginas(s, new LayoutImpressao { Livreto = true }, 72, []);
        try { p.PageSize = A4; Assert.Equal(0, p.PageCount); Assert.Empty(p.ColocacoesPdf(595, 842)); }
        finally { p.Dispose(); }
    }

    [Fact] // N-up em colunas com subconjunto: a 2ª da lista fica EMBAIXO da 1ª (mesma coluna)
    public void NUp4_OrdemVertical_Subconjunto()
    {
        using var s = mPdf.Documents.DocumentSession.Open(Fixture30);
        var p = ImposedPrintPaginator.ParaPaginas(s, new LayoutImpressao { NUp = 4, Ordem = OrdemNup.Vertical }, 72, [10, 11, 12, 13]);
        try
        {
            p.PageSize = A4;
            var c = p.ColocacoesImpressao();
            Assert.Equal("0:10@0 0:11@0 0:12@0 0:13@0", Mapa(c));
            Assert.Equal(c[0].XPt, c[1].XPt, 1);
            Assert.True(c[1].YPt > c[0].YPt);
            Assert.True(c[2].XPt > c[0].XPt);
        }
        finally { p.Dispose(); }
    }
}
