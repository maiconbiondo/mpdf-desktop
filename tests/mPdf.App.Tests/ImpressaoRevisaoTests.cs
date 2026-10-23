using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests;

// Revisão crítica de feat/impressao-paginas (impressao-paginas-review.md): I-1 (documento muda com o diálogo
// aberto), I-2 (Página atual no organizador), I-3 (Salvar PDF = mesma imposição da impressão), I-4 (Cópias
// não refaz a prévia) e os menores baratos.
public class ImpressaoRevisaoTests
{
    private static string Fixture30 => Path.Combine(Fixtures.Root, "fixture-30p.pdf");
    private static string FixtureA4 => Path.Combine(Fixtures.Root, "fixture-a4.pdf");

    // ---- I-1: Imprimir / Impor em folhas bloqueados com edição em voo ----
    [Fact]
    public void ImporEmFolhas_DesabilitadoComEdicaoEmVoo()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Fixture30));
        Assert.True(doc.ImporEmFolhasCommand.CanExecute(null));
        int avisos = 0;
        doc.ImporEmFolhasCommand.CanExecuteChanged += (_, _) => avisos++;
        Assert.True(doc.Session.TryBeginEdit());
        try { Assert.False(doc.ImporEmFolhasCommand.CanExecute(null)); }
        finally { doc.Session.EndEdit(); }
        Assert.True(doc.ImporEmFolhasCommand.CanExecute(null));
        Assert.True(avisos >= 2); // armou e soltou: o botão reavalia
    }

    // ---- I-1: o diálogo trabalha sobre o snapshot da abertura ----
    [Fact]
    public void DocumentoMudaComDialogoAberto_ImpressaoESalvarPdfUsamOSnapshotDaAbertura() => Dialogo(Fixture30, null, [26, 27, 28, 29], (s, d) =>
    {
        var original = s.Snapshot;
        s.Apply(File.ReadAllBytes(FixtureA4)); // a sessão agora tem 1 página
        Assert.NotSame(original, s.Snapshot);

        d.AtualizarPreviaAgora();
        Assert.Same(original, d.SnapshotDoDialogo);
        Assert.Equal(new[] { 26, 27, 28, 29 }, d.PaginasSelecionadas);
        Assert.True(d.BtnImprimir.IsEnabled);
        Assert.Equal(new[] { 26 }, d.PaginasDaPrevia);

        var pag = d.CriarPaginador(72);
        try
        {
            Assert.Equal(4, pag.PageCount);
            Assert.Equal(new[] { 29 }, pag.PaginasDaFolha(3));
        }
        finally { pag.Dispose(); }

        var (col, _, _) = d.CalcularColocacoesPdf();
        Assert.Equal(new[] { 26, 27, 28, 29 }, col.Select(c => c.PaginaFonte));
    });

    [Fact] // "Todas" = todas as páginas do snapshot da abertura, mesmo que a sessão mude depois
    public void Todas_SaoAsDoSnapshotDaAbertura() => Dialogo(Fixture30, null, null, (s, d) =>
    {
        s.Apply(File.ReadAllBytes(FixtureA4));
        d.AtualizarPreviaAgora();
        Assert.Equal(30, d.PaginasSelecionadas.Count);
        var pag = d.CriarPaginador(72);
        try { Assert.Equal(30, pag.PageCount); } finally { pag.Dispose(); }
    });

    // ---- I-2: Página atual com o organizador aberto ----
    [Fact]
    public void ContextoDe_OrganizadorComUmaPagina_PaginaAtualEhEla()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Fixture30));
        doc.CurrentPage = 3;
        doc.IsOrganizerOpen = true;
        doc.Organizer!.ToggleSelect(14, ctrl: false); // clique simples na página 15

        var (atual, sel) = PrintService.ContextoDe(doc);
        Assert.Equal(14, atual);                       // não a página 3 do leitor
        Assert.Null(SelecaoPaginas.TextoDaSelecao(sel)); // e 1 página continua não pré-preenchendo
    }

    [Fact]
    public void ContextoDe_OrganizadorSemSelecaoOuVarias_CaiNaPaginaDoLeitor()
    {
        using var doc = new DocumentViewModel(DocumentSession.Open(Fixture30));
        doc.CurrentPage = 3;
        doc.IsOrganizerOpen = true;
        Assert.Equal(2, PrintService.ContextoDe(doc).paginaAtual);   // nada selecionado
        doc.Organizer!.ToggleSelect(5, ctrl: false);
        doc.Organizer.ToggleSelect(9, ctrl: true);
        Assert.Equal(2, PrintService.ContextoDe(doc).paginaAtual);   // várias: Personalizado cobre
    }

    // ---- M-2: Explorer (/printadv) não tem leitor -> "Página atual" desabilitada ----
    [Fact]
    public void SemPaginaAtual_SegmentoDesabilitado() => Dialogo(Fixture30, null, null, (_, d) =>
    {
        Assert.False(d.RadAtual.IsEnabled);
        Assert.True(d.RadTodas.IsChecked);
    });

    [Fact]
    public void ComPaginaAtual_SegmentoHabilitado() => Dialogo(Fixture30, 4, null, (_, d) => Assert.True(d.RadAtual.IsEnabled));

    // ---- M-3: Ímpares/Pares desligados em "Página atual" ----
    [Fact]
    public void PaginaAtual_DesligaParidade_EIgnoraOFiltro() => Dialogo(Fixture30, 2, null, (_, d) =>
    {
        d.RadPares.IsChecked = true;      // escolha anterior do usuário
        d.RadAtual.IsChecked = true;      // página 3 (ímpar)
        Assert.False(d.PainelParidade.IsEnabled);
        Assert.Equal(new[] { 2 }, d.PaginasSelecionadas);
        Assert.True(d.BtnImprimir.IsEnabled);
        d.RadTodas.IsChecked = true;      // volta: o filtro escolhido vale de novo
        Assert.True(d.PainelParidade.IsEnabled);
        Assert.Equal(15, d.PaginasSelecionadas.Count);
    });

    // ---- I-4: Cópias só atualiza o resumo ----
    [Fact]
    public void Copias_NaoRefazAPrevia_NemVoltaPraFolha1() => Dialogo(Fixture30, 0, null, (_, d) =>
    {
        d.AtualizarPreviaAgora();
        for (int i = 0; i < 3; i++) d.BtnProxima.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal("Folha 4 de 30", d.LblFolha.Text);
        var imagem = d.ImgPreview.Source;

        d.TxtCopias.Text = "3";
        Assert.Equal("30 páginas por cópia · 3 cópias", d.LblResumo.Text);
        Assert.False(d.PreviaAgendada);                 // nada de debounce/render novo
        Assert.Same(imagem, d.ImgPreview.Source);
        Assert.Equal("Folha 4 de 30", d.LblFolha.Text);
        Assert.Equal(new[] { 3 }, d.PaginasDaPrevia);
    });

    [Fact] // controle: mudar uma opção de layout agenda a prévia de novo (o sinal acima é real)
    public void OpcaoDeLayout_AgendaAPrevia() => Dialogo(Fixture30, 0, null, (_, d) =>
    {
        d.AtualizarPreviaAgora();
        Assert.False(d.PreviaAgendada);
        d.NUp2.IsChecked = true;
        Assert.True(d.PreviaAgendada);
    });

    // ---- M-4: sem vermelho antes de digitar ----
    [Fact]
    public void Personalizado_VazioMostraDicaNeutra_VermelhoSoDepoisDeEditarOuSairDaCaixa() => Dialogo(Fixture30, 0, null, (_, d) =>
    {
        d.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/Tokens.Claro.xaml") });
        var erro = d.FindResource("Cor.Erro");
        var neutro = d.FindResource("Cor.TextoSecundario");

        d.RadPersonalizado.IsChecked = true;
        Assert.Equal("Digite as páginas, como 1, 3, 5-8.", d.TxtErroPaginas.Text);
        Assert.Same(neutro, d.TxtErroPaginas.Foreground);   // dica, não erro
        Assert.False(d.BtnImprimir.IsEnabled);              // mas não dá pra imprimir vazio

        d.TxtPaginas.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)); // saiu da caixa sem digitar
        Assert.Same(erro, d.TxtErroPaginas.Foreground);
    });

    [Fact]
    public void Personalizado_DigitarInvalidoEhVermelho() => Dialogo(Fixture30, 0, null, (_, d) =>
    {
        d.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/Tokens.Claro.xaml") });
        d.RadPersonalizado.IsChecked = true;
        d.TxtPaginas.Text = "1-";
        Assert.Same(d.FindResource("Cor.Erro"), d.TxtErroPaginas.Foreground);
    });

    // ---- M-12: acessibilidade ----
    [Fact]
    public void CaixaEMensagem_TemNomeELiveRegion() => Dialogo(Fixture30, 0, null, (_, d) =>
    {
        Assert.Equal("Páginas a imprimir", System.Windows.Automation.AutomationProperties.GetName(d.TxtPaginas));
        Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite,
            System.Windows.Automation.AutomationProperties.GetLiveSetting(d.TxtErroPaginas));
        Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetHelpText(d.TxtPaginas)));
    });

    // ---- helpers ----
    internal static void Dialogo(string fixture, int? paginaAtual, IReadOnlyList<int>? selecionadas, Action<DocumentSession, DialogoImpressao> body) => Sta(() =>
    {
        using var s = DocumentSession.Open(fixture);
        var d = new DialogoImpressao(s, "teste", paginaAtual, selecionadas, listarImpressoras: false);
        try { body(s, d); }
        finally { d.Close(); }
    });

    internal static void Sta(Action body)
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
