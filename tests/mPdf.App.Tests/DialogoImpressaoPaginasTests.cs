using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests;

// feat/impressao-paginas: bloco "Páginas" do diálogo de Impressão avançada — fiação dos controles com a
// lógica pura (SelecaoPaginas), prévia só com as páginas escolhidas, botões desabilitados com entrada
// inválida, pré-preenchimento pela seleção do organizador e a sonda de render (bloco no topo, sem rolar
// numa área útil de 768 px; à vista também a 125%). Sem impressora (listarImpressoras: false) — nada é impresso.
public class DialogoImpressaoPaginasTests
{
    private static string Fixture30 => Path.Combine(Fixtures.Root, "fixture-30p.pdf");

    // Revisão M-16: todo diálogo criado numa thread STA é fechado no fim dela (Sta abaixo).
    [ThreadStatic] private static List<Window>? _abertas;

    private static DialogoImpressao Novo(DocumentSession s, int paginaAtual = 0, IReadOnlyList<int>? selecionadas = null)
    {
        var d = new DialogoImpressao(s, "teste", paginaAtual, selecionadas, listarImpressoras: false);
        (_abertas ??= []).Add(d);
        return d;
    }

    [Fact]
    public void Padrao_Todas_PreviaComTodas() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        Assert.True(d.RadTodas.IsChecked);
        Assert.True(d.RadAmbas.IsChecked);
        Assert.Equal(Visibility.Collapsed, d.TxtPaginas.Visibility);
        Assert.Equal(30, d.PaginasSelecionadas.Count);
        Assert.Equal("30 páginas", d.LblResumo.Text);
        Assert.True(d.BtnImprimir.IsEnabled);
        Assert.True(d.BtnSalvarPdf.IsEnabled);
        Assert.Equal(new[] { 0 }, d.PaginasDaPrevia);
    });

    [Fact]
    public void SelecaoDoOrganizador_PreencheOPersonalizado() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s, selecionadas: [1, 2, 3, 6]);
        Assert.True(d.RadPersonalizado.IsChecked);
        Assert.Equal(Visibility.Visible, d.TxtPaginas.Visibility);
        Assert.Equal("2-4, 7", d.TxtPaginas.Text);
        Assert.Equal(new[] { 1, 2, 3, 6 }, d.PaginasSelecionadas);
        Assert.Equal("4 páginas", d.LblResumo.Text);
        Assert.Equal(new[] { 1 }, d.PaginasDaPrevia); // 1ª folha da prévia = página 2
    });

    [Fact] // decisão: UMA página selecionada não pré-preenche
    public void SelecaoDeUmaPagina_FicaEmTodas() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s, selecionadas: [5]);
        Assert.True(d.RadTodas.IsChecked);
        Assert.Equal(30, d.PaginasSelecionadas.Count);
    });

    [Fact]
    public void PaginaAtual_ImprimeSoAPaginaDoLeitor() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s, paginaAtual: 6);
        d.RadAtual.IsChecked = true;
        d.AtualizarPreviaAgora();
        Assert.Equal(new[] { 6 }, d.PaginasSelecionadas);
        Assert.Equal("1 página", d.LblResumo.Text);
        Assert.Equal(new[] { 6 }, d.PaginasDaPrevia);
        Assert.Equal("Folha 1 de 1", d.LblFolha.Text);
    });

    [Fact]
    public void EntradaInvalida_MostraMensagem_EDesabilitaBotoes_EVoltaAoCorrigir() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "2, 45";
        Assert.Equal(Visibility.Visible, d.TxtErroPaginas.Visibility);
        Assert.Equal("A página 45 não existe — o documento tem 30 páginas.", d.TxtErroPaginas.Text);
        Assert.False(d.BtnImprimir.IsEnabled);
        Assert.False(d.BtnSalvarPdf.IsEnabled);
        Assert.Equal(Visibility.Collapsed, d.LblResumo.Visibility);

        d.TxtPaginas.Text = "abc";
        Assert.Equal("Use números e intervalos, como 1, 3, 5-8.", d.TxtErroPaginas.Text);

        d.TxtPaginas.Text = "2, 25";
        Assert.Equal(Visibility.Collapsed, d.TxtErroPaginas.Visibility);
        Assert.True(d.BtnImprimir.IsEnabled);
        Assert.True(d.BtnSalvarPdf.IsEnabled);
        Assert.Equal("2 páginas", d.LblResumo.Text);
    });

    [Fact] // Personalizado vazio: não dá pra imprimir até digitar
    public void PersonalizadoVazio_Desabilita() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        Assert.Equal("Digite as páginas, como 1, 3, 5-8.", d.TxtErroPaginas.Text);
        Assert.False(d.BtnImprimir.IsEnabled);
        d.RadTodas.IsChecked = true; // voltar pra Todas libera
        Assert.True(d.BtnImprimir.IsEnabled);
        Assert.Equal(Visibility.Collapsed, d.TxtErroPaginas.Visibility);
    });

    [Fact]
    public void Paridade_PeloNumeroReal_EPreviaComecaNaPrimeiraPar() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "3-9";
        d.RadPares.IsChecked = true;
        d.AtualizarPreviaAgora();
        Assert.Equal(new[] { 3, 5, 7 }, d.PaginasSelecionadas); // páginas 4, 6, 8
        Assert.Equal(new[] { 3 }, d.PaginasDaPrevia);
        Assert.Equal("3 páginas", d.LblResumo.Text);
    });

    [Fact]
    public void Paridade_QueEsvazia_DesabilitaComMensagem() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "3, 5";
        d.RadPares.IsChecked = true;
        Assert.Equal("Nenhuma página par na seleção.", d.TxtErroPaginas.Text);
        Assert.False(d.BtnImprimir.IsEnabled);
    });

    [Fact]
    public void Resumo_ComVariasPorFolha_ECopias() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "1-6";
        d.NUp2.IsChecked = true;
        Assert.Equal("6 páginas → 3 folhas", d.LblResumo.Text);
        d.TxtCopias.Text = "2";
        Assert.Equal("6 páginas → 3 folhas por cópia · 2 cópias", d.LblResumo.Text);
        d.AtualizarPreviaAgora();
        Assert.Equal("Folha 1 de 3", d.LblFolha.Text);
        Assert.Equal(new[] { 0, 1 }, d.PaginasDaPrevia);
    });

    [Fact] // ordem digitada chega na prévia
    public void OrdemDigitada_ChegaNaPrevia() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "9, 2";
        d.NUp2.IsChecked = true;
        d.AtualizarPreviaAgora();
        Assert.Equal(new[] { 8, 1 }, d.PaginasDaPrevia);
    });

    [Fact] // livreto do subconjunto: 3 páginas -> 2 faces, a 1ª com uma branca
    public void Livreto_DaSelecao() => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s);
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "11, 13, 15";
        d.ChkLivreto.IsChecked = true;
        d.AtualizarPreviaAgora();
        Assert.Equal("3 páginas → 1 folha de papel (2 lados)", d.LblResumo.Text);
        Assert.Equal("Lado 1 de 2", d.LblFolha.Text);
        Assert.Equal(new[] { -1, 10 }, d.PaginasDaPrevia);
    });

    // ---- contexto vindo do leitor/organizador ----
    [Fact]
    public void ContextoDoDocumento_PaginaAtualESelecaoDoOrganizador()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Fixture30));
        doc.CurrentPage = 8;
        var (atual, sel) = PrintService.ContextoDe(doc);
        Assert.Equal(7, atual);
        Assert.Null(sel); // organizador fechado: sem seleção

        doc.IsOrganizerOpen = true;
        doc.Organizer!.ToggleSelect(1, ctrl: false);
        doc.Organizer.ToggleSelect(2, ctrl: true);
        doc.Organizer.ToggleSelect(3, ctrl: true);
        doc.Organizer.ToggleSelect(6, ctrl: true);
        (atual, sel) = PrintService.ContextoDe(doc);
        Assert.Equal(7, atual);
        Assert.Equal(new[] { 1, 2, 3, 6 }, sel);
        Assert.Equal("2-4, 7", SelecaoPaginas.TextoDaSelecao(sel));
    }

    // ---- sonda de render: bloco Páginas no topo, visível sem rolar ----
    // alturaMax = teto da janela (área útil − 16, o clamp do próprio diálogo):
    // - 752: tela de 768 px de área útil (o pedido). Num notebook 1366x768 REAL a barra de tarefas deixa
    //   ~720-728 px (teto ~712) — 660 ainda cabe sem rolar.
    // - 564: 768 px a 125% de escala (~580 DIP de área útil). A coluna rola, mas o bloco Páginas está no
    //   topo e continua inteiro à vista.
    [Theory]
    [InlineData("Claro", 752)]
    [InlineData("Escuro", 752)]
    [InlineData("Claro", 564)]
    public void Render_BlocoPaginasNoTopo_SemRolar(string tema, int alturaMax) => Sta(() =>
    {
        using var s = DocumentSession.Open(Fixture30);
        var d = Novo(s, paginaAtual: 0, selecionadas: [1, 2, 3, 6]);
        d.NUp2.IsChecked = true;
        d.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml"),
        });
        d.MaxHeight = alturaMax;
        if (d.Height > d.MaxHeight) d.Height = d.MaxHeight;
        d.WindowStartupLocation = WindowStartupLocation.Manual;
        d.Left = -10000; d.Top = -10000;
        d.ShowActivated = false;
        try
        {
            d.Show();
            d.AtualizarPreviaAgora();
            d.UpdateLayout();

            var scroll = d.OpcoesScroll;
            Assert.Equal(0, scroll.VerticalOffset);
            // O bloco inteiro cabe na parte visível da coluna de opções, sem rolar...
            var topo = d.PainelPaginas.TransformToAncestor(scroll).Transform(new Point(0, 0));
            Assert.True(topo.Y >= 0 && topo.Y < 40, $"bloco Páginas não está no topo (y={topo.Y})");
            Assert.True(topo.Y + d.PainelPaginas.ActualHeight <= scroll.ViewportHeight,
                $"bloco Páginas corta ({topo.Y + d.PainelPaginas.ActualHeight} > {scroll.ViewportHeight})");
            // ...e, com a altura padrão inteira disponível, a coluna inteira também (nenhuma barra de rolagem).
            if (alturaMax >= 660)
                Assert.True(scroll.ScrollableHeight <= 0.5, $"coluna de opções rola {scroll.ScrollableHeight}px na altura padrão");
            else
                Assert.True(scroll.ScrollableHeight > 0, "controle: com 564 px a coluna deveria rolar (senão o teste não mede nada)");
            Assert.True(d.BtnImprimir.IsEnabled && d.BtnSalvarPdf.IsEnabled);

            var root = (FrameworkElement)d.Content;
            // O Border raiz tem Margin (sombra da janela sem moldura): o render inclui o deslocamento.
            int w = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right);
            int h = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(root);
            // PNG só quando pedido (MPDF_IMPRESSAO_SHOTS=<pasta>) — a suíte não espalha arquivos no %TEMP%.
            if (Environment.GetEnvironmentVariable("MPDF_IMPRESSAO_SHOTS") is not { Length: > 0 } dir) return;
            Directory.CreateDirectory(dir);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            string sufixo = alturaMax >= 660 ? "" : $"-{alturaMax}";
            using var fs = File.Create(Path.Combine(dir, $"impressao-paginas-{tema.ToLowerInvariant()}{sufixo}.png"));
            enc.Save(fs);
        }
        finally { d.Close(); }
    });

    private static void Sta(Action body)
    {
        Exception? erro = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { erro = ex; }
            finally { foreach (var w in _abertas ?? []) w.Close(); _abertas = null; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "thread STA não terminou em 60s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
