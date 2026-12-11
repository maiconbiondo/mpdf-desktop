using System.IO;
using System.Linq;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Editing;
using Xunit;

namespace mPdf.App.Tests;

/// Caixa de texto v2.23 pelo caminho REAL do App (diálogo fake → VM → motor real): a caixa nova abraça o texto com o
/// canto sup.-esq. no clique, o alinhamento vai do diálogo ao PDF e volta, e as alças de largura redimensionam ao vivo
/// e gravam num passo de desfazer, com a altura recalculada (página 0/90/180/270, CropBox e conteúdo girado).
public class CaixaTextoAjusteVmTests
{
    private static AnnotationTextResult Texto(string t, AlinhamentoTexto al = AlinhamentoTexto.Esquerda) =>
        new(t, 12, false, false, "Helvetica", 0xFF000000, al);

    private static byte[] Pagina(int rot = 0, bool crop = false)
    {
        var ed = PdfEditorFactory.Create();
        if (!crop)
        {
            byte[] pdf = ed.ExtractPages(Fixtures.ThirtyPages(), new[] { 0 });
            return rot == 0 ? pdf : ed.RotatePages(pdf, new[] { 0 }, rot);
        }
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var page = doc.AddNewPage(PageSize.A4);
            page.SetCropBox(new Rectangle(30, 40, 500, 720));
            if (rot != 0) page.SetRotation(rot);
        }
        return ms.ToArray();
    }

    private static async Task<AnnotationData> Criar(VmTemporaria vm, double x, double y)
    {
        var d = vm.D;
        d.ToggleFreeTextToolCommand.Execute(null);
        await d.PlaceAnnotationAtAsync(0, x, y);
        Assert.Empty(vm.Errors);
        await d.RefreshAnnotationsByPageAsync();
        return Assert.Single(d.AnnotationsByPage[0]);
    }

    public static IEnumerable<object[]> Frames() => new[]
    {
        new object[] { 0, false }, new object[] { 90, false }, new object[] { 180, false }, new object[] { 270, false },
        new object[] { 0, true }, new object[] { 90, true },
    };

    // ---------------------------------------------------------------- criar: a caixa abraça o texto

    [Theory, MemberData(nameof(Frames))]
    public async Task Criar_CaixaAbracaOTexto_CantoSupEsqNoClique(int rot, bool crop)
    {
        using var vm = VmTemporaria.Abrir(Pagina(rot, crop), "ft-encaixe",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        double y = vm.D.Pages[0].HeightPt - 150;
        var criada = await Criar(vm, 60, y);
        string ctx = $"rot {rot} crop {crop}";
        Assert.Equal(60, criada.LeftPt, 0.5);
        Assert.Equal(y, criada.TopPt, 0.5);
        double natural = PdfEditorFactory.Create().LarguraDaLinhaMaisLonga(criada);
        Assert.True(Math.Abs(criada.RightPt - criada.LeftPt - (natural + 1)) < 0.5, $"{ctx}: largura {criada.RightPt - criada.LeftPt:F1}");
        Assert.InRange(criada.TopPt - criada.BottomPt, 12, 20);
    }

    [Fact] // "TESTE" arrastado até a margem direita: o texto fica a poucos pt da borda da página (o aceite da spec)
    public async Task Criar_EArrastarAteAMargemDireita_TextoEncostaNaBorda()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-margem",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        var criada = await Criar(vm, 60, 600);
        var d = vm.D;
        d.SelectedAnnotation = criada;
        await d.MoveSelectedAnnotationAsync(10_000, criada.BottomPt); // arrastado para além da borda: clampa
        await d.RefreshAnnotationsByPageAsync();
        var movida = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(d.Pages[0].WidthPt, movida.RightPt, 0.5);
        Assert.True(movida.RightPt - movida.LeftPt < 50, "a caixa devia continuar abraçando o texto");
    }

    [Fact] // o VM pede ao motor: canto sup.-esq. no clique + EncaixarNoTexto + o alinhamento do diálogo
    public async Task Criar_PedidoAoMotor()
    {
        var fake = new FakePdfEditor();
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-pedido", editor: fake,
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("x", AlinhamentoTexto.Direita) });
        vm.D.ToggleFreeTextToolCommand.Execute(null);
        await vm.D.PlaceAnnotationAtAsync(0, 50, 500);
        var sent = fake.LastAnnotation!;
        Assert.Equal(50, sent.LeftPt, 0.01);
        Assert.Equal(500, sent.TopPt, 0.01);
        Assert.True(sent.EncaixarNoTexto);
        Assert.False(sent.AjustarLarguraAoTexto);
        Assert.Equal(AlinhamentoTexto.Direita, sent.Alinhamento);
    }

    // ---------------------------------------------------------------- alinhamento: diálogo ↔ PDF

    [Fact]
    public async Task Alinhamento_DoDialogo_AoPdf_EDeVoltaAoDialogo()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alinh",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE", AlinhamentoTexto.Direita) });
        var criada = await Criar(vm, 60, 600);
        Assert.Equal(AlinhamentoTexto.Direita, criada.Alinhamento);

        // editar: o diálogo abre com o alinhamento da caixa; trocar para Centro grava Centro
        vm.Dialog.FormatResult = Texto("TESTE", AlinhamentoTexto.Centro);
        vm.D.SelectedAnnotation = criada;
        await vm.D.EditSelectedAnnotationCommand.ExecuteAsync(null);
        Assert.Equal(AlinhamentoTexto.Direita, vm.Dialog.LastInitialFormat!.Alinhamento);
        await vm.D.RefreshAnnotationsByPageAsync();
        Assert.Equal(AlinhamentoTexto.Centro, Assert.Single(vm.D.AnnotationsByPage[0]).Alinhamento);
    }

    // ---------------------------------------------------------------- alças de largura

    [Fact] // geometria das alças: bordas esquerda/direita (ou topo/base com o conteúdo deitado), centradas
    public void AlcasGeometria()
    {
        var overlay = new System.Windows.Rect(100, 200, 80, 20);
        var (a, b) = PageViewModel.FreeTextHandleRects(overlay, vertical: false);
        Assert.Equal(100, a.X + a.Width / 2, 0.01); Assert.Equal(210, a.Y + a.Height / 2, 0.01);
        Assert.Equal(180, b.X + b.Width / 2, 0.01); Assert.Equal(210, b.Y + b.Height / 2, 0.01);
        var (c, e) = PageViewModel.FreeTextHandleRects(overlay, vertical: true);
        Assert.Equal(140, c.X + c.Width / 2, 0.01); Assert.Equal(200, c.Y + c.Height / 2, 0.01);
        Assert.Equal(140, e.X + e.Width / 2, 0.01); Assert.Equal(220, e.Y + e.Height / 2, 0.01);
    }

    [Theory, MemberData(nameof(Frames))]
    public async Task Alca_Direita_RedimensionaAoVivo_GravaAoSoltar_UmDesfazer(int rot, bool crop)
    {
        using var vm = VmTemporaria.Abrir(Pagina(rot, crop), "ft-alca",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("Uma linha media de teste") });
        var d = vm.D;
        var criada = await Criar(vm, 60, d.Pages[0].HeightPt - 150);
        string ctx = $"rot {rot} crop {crop}";
        d.SelectedAnnotation = criada;
        var page = d.Pages[0];
        Assert.True(page.HasFreeTextHandles, ctx);
        Assert.False(page.FreeTextHandlesVertical, ctx);

        double meioY = (criada.TopPt + criada.BottomPt) / 2;
        Assert.Equal(FreeTextHandle.Right, d.HitTestFreeTextHandle(0, criada.RightPt, meioY));
        Assert.Equal(FreeTextHandle.Left, d.HitTestFreeTextHandle(0, criada.LeftPt, meioY));
        Assert.Null(d.HitTestFreeTextHandle(0, (criada.LeftPt + criada.RightPt) / 2, meioY)); // o meio move

        // estreitar pela alça direita: ao vivo o overlay estreita; ao soltar, quebra e a altura cresce
        double larguraOverlay = page.AnnotationSelectionRect.Width;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right), ctx);
        d.UpdateFreeTextResize(criada.LeftPt + 60, meioY);
        Assert.True(page.AnnotationSelectionRect.Width < larguraOverlay - 10, $"{ctx}: o overlay não estreitou ao vivo");
        Assert.True(await d.EndFreeTextResizeAsync(), ctx);
        Assert.Empty(vm.Errors);
        await d.RefreshAnnotationsByPageAsync();
        var estreita = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(criada.LeftPt, estreita.LeftPt, 0.5);
        Assert.Equal(criada.LeftPt + 60, estreita.RightPt, 0.5);
        Assert.Equal(criada.TopPt, estreita.TopPt, 0.5);
        Assert.True(estreita.TopPt - estreita.BottomPt > 30, $"{ctx}: a altura devia crescer ({estreita.TopPt - estreita.BottomPt:F1})");

        // alargar de novo pela alça: a altura ENCOLHE para uma linha
        d.SelectedAnnotation = estreita;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right));
        d.UpdateFreeTextResize(estreita.LeftPt + 300, meioY);
        Assert.True(await d.EndFreeTextResizeAsync());
        await d.RefreshAnnotationsByPageAsync();
        var larga = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(estreita.LeftPt + 300, larga.RightPt, 0.5);
        Assert.InRange(larga.TopPt - larga.BottomPt, 12, 20);

        // Ctrl+Z desfaz em UM passo
        d.UndoCommand.Execute(null);
        await d.RefreshAnnotationsByPageAsync();
        var desfeita = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(estreita.RightPt, desfeita.RightPt, 0.5);
        Assert.Equal(estreita.BottomPt, desfeita.BottomPt, 0.5);
    }

    [Fact] // alça esquerda: a borda direita fica; nunca sai da página nem fica mais estreita que o mínimo
    public async Task Alca_Esquerda_ClampaNaPaginaENoMinimo()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-esq",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        var d = vm.D;
        var criada = await Criar(vm, 60, 600);
        d.SelectedAnnotation = criada;
        double meioY = (criada.TopPt + criada.BottomPt) / 2;

        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Left));
        d.UpdateFreeTextResize(-500, meioY);
        Assert.True(await d.EndFreeTextResizeAsync());
        await d.RefreshAnnotationsByPageAsync();
        var larga = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(0, larga.LeftPt, 0.5);
        Assert.Equal(criada.RightPt, larga.RightPt, 0.5);

        d.SelectedAnnotation = larga;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Left));
        d.UpdateFreeTextResize(larga.RightPt + 50, meioY); // cruzou a outra borda: para no mínimo
        Assert.True(await d.EndFreeTextResizeAsync());
        await d.RefreshAnnotationsByPageAsync();
        var minima = Assert.Single(d.AnnotationsByPage[0]);
        double w = minima.RightPt - minima.LeftPt;
        Assert.InRange(w, 8, 20);
        Assert.Equal(larga.RightPt, minima.RightPt, 0.5);
    }

    [Fact] // soltar sem mexer: nada é gravado (nenhum passo de desfazer)
    public async Task Alca_SoltarSemMexer_NaoGrava()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-nada",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        var d = vm.D;
        var criada = await Criar(vm, 60, 600);
        var antes = d.Session.Snapshot;
        d.SelectedAnnotation = criada;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right));
        Assert.False(await d.EndFreeTextResizeAsync());
        Assert.Same(antes, d.Session.Snapshot);
    }

    [Fact] // conteúdo girado 90° (página girada DEPOIS de anotar): a largura do texto é vertical na tela — alças topo/base
    public async Task ConteudoGirado90_AlcasTopoEBase()
    {
        var ed = PdfEditorFactory.Create();
        var pdf = ed.AddAnnotation(Pagina(), new AnnotationData
        {
            Id = "ft", Kind = AnnotationKind.FreeText, PageIndex = 0, Content = "Uma linha media de teste", FontSizePt = 12,
            LeftPt = 300, BottomPt = 400, RightPt = 320, TopPt = 600, ConteudoRotacaoGraus = 90,
        });
        using var vm = VmTemporaria.Abrir(pdf, "ft-alca-giro");
        var d = vm.D;
        await d.RefreshAnnotationsByPageAsync();
        var caixa = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(90, caixa.ConteudoRotacaoGraus);
        d.SelectedAnnotation = caixa;
        Assert.True(d.Pages[0].FreeTextHandlesVertical);
        double meioX = (caixa.LeftPt + caixa.RightPt) / 2;
        Assert.Equal(FreeTextHandle.Bottom, d.HitTestFreeTextHandle(0, meioX, caixa.BottomPt));
        Assert.Equal(FreeTextHandle.Top, d.HitTestFreeTextHandle(0, meioX, caixa.TopPt));

        // subir a base (estreitar o texto): quebra, e a "altura" do conteúdo cresce para a ESQUERDA na tela
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Bottom));
        d.UpdateFreeTextResize(meioX, caixa.TopPt - 60);
        Assert.True(await d.EndFreeTextResizeAsync());
        Assert.Empty(vm.Errors);
        await d.RefreshAnnotationsByPageAsync();
        var r = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(caixa.TopPt - 60, r.BottomPt, 0.5);
        Assert.Equal(caixa.TopPt, r.TopPt, 0.5);
        Assert.Equal(caixa.RightPt, r.RightPt, 0.5);
        Assert.True(r.RightPt - r.LeftPt > 30, $"largura exibida {r.RightPt - r.LeftPt:F1}");
    }

    [Fact] // só a caixa de texto ganha alças; sem edição possível, nada
    public async Task SoCaixaDeTexto_TemAlcas()
    {
        var ed = PdfEditorFactory.Create();
        var pdf = ed.AddAnnotation(Pagina(), new AnnotationData
        {
            Id = "rc", Kind = AnnotationKind.Rectangle, PageIndex = 0, LeftPt = 100, BottomPt = 100, RightPt = 200, TopPt = 200, ColorArgb = 0xFFFF0000,
        });
        using var vm = VmTemporaria.Abrir(pdf, "ft-alca-ret");
        await vm.D.RefreshAnnotationsByPageAsync();
        vm.D.SelectedAnnotation = Assert.Single(vm.D.AnnotationsByPage[0]);
        Assert.False(vm.D.Pages[0].HasFreeTextHandles);
        Assert.Null(vm.D.HitTestFreeTextHandle(0, 200, 150));
        Assert.False(vm.D.BeginFreeTextResize(FreeTextHandle.Right));
    }

    // ---------------------------------------------------------------- revisão independente

    [Fact] // item 2: caixa pequena ("X") com zoom 75%: o meio continua sendo corpo (mover/duplo clique), não alça
    public async Task CaixaPequena_Zoom75_MeioNaoEAlca_BordaPorFora_E()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-x",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("X") });
        var d = vm.D;
        var caixa = await Criar(vm, 100, 600);
        d.Zoom = 0.75;
        d.SelectedAnnotation = caixa;
        double cx = (caixa.LeftPt + caixa.RightPt) / 2, cy = (caixa.TopPt + caixa.BottomPt) / 2;
        Assert.Null(d.HitTestFreeTextHandle(0, cx, cy));
        // a alça fica alcançável por FORA da borda (4 pt ≈ 4 px a 75%)
        Assert.Equal(FreeTextHandle.Right, d.HitTestFreeTextHandle(0, caixa.RightPt + 4, cy));
        Assert.Equal(FreeTextHandle.Left, d.HitTestFreeTextHandle(0, caixa.LeftPt - 4, cy));
        // e por dentro só um pouco: a 1/3 da largura a partir da borda já é corpo
        double terco = (caixa.RightPt - caixa.LeftPt) / 3;
        Assert.Null(d.HitTestFreeTextHandle(0, caixa.RightPt - terco, cy));
    }

    [Fact] // item 2: o 2º clique de um duplo clique na borda nunca começa um redimensionar — vai para editar o texto
    public async Task DuploCliqueNaBorda_NaoRedimensiona_AbreOTexto()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-dupla",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("X") });
        var d = vm.D;
        var caixa = await Criar(vm, 100, 600);
        d.SelectedAnnotation = caixa;
        double cy = (caixa.TopPt + caixa.BottomPt) / 2;
        Assert.True(d.TryBeginFreeTextResizeAt(0, caixa.RightPt, cy, clickCount: 1)); // controle: clique simples pega
        d.CancelFreeTextResize();
        Assert.False(d.TryBeginFreeTextResizeAt(0, caixa.RightPt, cy, clickCount: 2));
        Assert.NotNull(d.HitTestAnnotation(0, caixa.RightPt - 0.5, cy)); // a View cai no ramo da anotação...
        int antes = vm.Dialog.CallCount;
        Assert.True(d.EditSelectedAnnotationCommand.CanExecute(null)); // ...que, com ClickCount 2, edita o texto
        await d.EditSelectedAnnotationCommand.ExecuteAsync(null);
        Assert.Equal(antes + 1, vm.Dialog.CallCount);
    }

    [Fact] // item 7: as alças acompanham CanEdit (documento passa a assinado e volta)
    public async Task Alcas_AcompanhamCanEdit()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-canedit",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        var d = vm.D;
        d.SelectedAnnotation = await Criar(vm, 100, 600);
        Assert.True(d.Pages[0].HasFreeTextHandles);
        d.IsSignedDocument = true;
        Assert.False(d.Pages[0].HasFreeTextHandles);
        d.IsSignedDocument = false;
        Assert.True(d.Pages[0].HasFreeTextHandles);
    }

    [Fact] // item 8: zoom no meio do arrasto mantém a prévia (não volta para a caixa original)
    public async Task ZoomNoMeioDoArrasto_MantemAPrevia()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-zoom",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("Uma linha media de teste") });
        var d = vm.D;
        var caixa = await Criar(vm, 100, 600);
        d.SelectedAnnotation = caixa;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right));
        d.UpdateFreeTextResize(caixa.LeftPt + 60, 0);
        d.Zoom = 2.0;
        Assert.Equal(60 * 2.0 * PageViewModel.PtToPx, d.Pages[0].AnnotationSelectionRect.Width, 0.5);
        Assert.True(await d.EndFreeTextResizeAsync());
    }

    [Fact] // item 9: depois de redimensionar, a caixa continua selecionada (com as alças) para o ajuste fino
    public async Task DepoisDeRedimensionar_ContinuaSelecionada()
    {
        using var vm = VmTemporaria.Abrir(Pagina(), "ft-alca-resel",
            annotationDialog: new FakeAnnotationTextDialogService { FormatResult = Texto("TESTE") });
        var d = vm.D;
        var caixa = await Criar(vm, 100, 600);
        d.SelectedAnnotation = caixa;
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right));
        d.UpdateFreeTextResize(caixa.LeftPt + 150, 0);
        Assert.True(await d.EndFreeTextResizeAsync());
        var sel = Assert.IsType<AnnotationData>(d.SelectedAnnotation);
        Assert.Equal(AnnotationKind.FreeText, sel.Kind);
        Assert.Equal(caixa.LeftPt + 150, sel.RightPt, 0.5);
        Assert.True(d.Pages[0].HasFreeTextHandles);
        Assert.NotNull(d.HitTestFreeTextHandle(0, sel.RightPt, (sel.TopPt + sel.BottomPt) / 2));
    }

    [Fact] // item 5: caixa NoRotate (outro programa) em página girada: a alça grava e a altura encolhe ao texto
    public async Task NoRotate_PaginaGirada_AlcaAjustaAltura()
    {
        const int f28 = 4 | 8 | 16; // Print | NoZoom | NoRotate
        var ed = PdfEditorFactory.Create();
        var pdf = ed.AddAnnotation(Pagina(90), new AnnotationData
        {
            Id = "ft", Kind = AnnotationKind.FreeText, PageIndex = 0, Content = "TESTE", FontSizePt = 12, Flags = f28,
            LeftPt = 100, BottomPt = 200, RightPt = 300, TopPt = 400,
        });
        using var vm = VmTemporaria.Abrir(pdf, "ft-alca-norot");
        var d = vm.D;
        await d.RefreshAnnotationsByPageAsync();
        var caixa = Assert.Single(d.AnnotationsByPage[0]);
        d.SelectedAnnotation = caixa;
        Assert.True(d.Pages[0].HasFreeTextHandles);
        Assert.True(d.BeginFreeTextResize(FreeTextHandle.Right));
        d.UpdateFreeTextResize(250, 0);
        Assert.True(await d.EndFreeTextResizeAsync());
        Assert.Empty(vm.Errors);
        await d.RefreshAnnotationsByPageAsync();
        var r = Assert.Single(d.AnnotationsByPage[0]);
        Assert.Equal(250, r.RightPt, 0.5);
        Assert.Equal(caixa.TopPt, r.TopPt, 0.5);
        Assert.InRange(r.TopPt - r.BottomPt, 12, 20);
    }

    // ---------------------------------------------------------------- diálogo real (STA)

    private static void NaSta(Action a)
    {
        Exception? erro = null;
        var t = new System.Threading.Thread(() => { try { a(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(System.Threading.ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(25)));
        if (erro is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(erro).Throw();
    }

    private static void Ok(mPdf.App.Views.AnnotationTextDialog dlg)
    {
        try
        {
            typeof(mPdf.App.Views.AnnotationTextDialog).GetMethod("Ok_Click", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(dlg, new object?[] { null, null });
        }
        catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { } // DialogResult sem ShowDialog
    }

    [Fact] // criar: começa em Esquerda; escolher Direita devolve Direita e a prévia acompanha
    public void Dialogo_Criar_ComecaEsquerda_EscolherDireita() => NaSta(() =>
    {
        var dlg = new mPdf.App.Views.AnnotationTextDialog("Nova", null, showFormatting: true);
        Assert.True(dlg.AlignLeftToggle.IsChecked);
        Assert.Equal(System.Windows.TextAlignment.Left, dlg.ContentTextBox.TextAlignment);
        dlg.AlignRightToggle.IsChecked = true;
        Assert.False(dlg.AlignLeftToggle.IsChecked == true);
        Assert.Equal(System.Windows.TextAlignment.Right, dlg.ContentTextBox.TextAlignment);
        Ok(dlg);
        Assert.Equal(AlinhamentoTexto.Direita, dlg.ResultFormat!.Alinhamento);
    });

    [Fact] // editar: abre no alinhamento da caixa (Centro) e o devolve intacto
    public void Dialogo_Editar_AbreNoAlinhamentoDaCaixa() => NaSta(() =>
    {
        var fmt = Texto("abc", AlinhamentoTexto.Centro);
        var dlg = new mPdf.App.Views.AnnotationTextDialog("Editar", "abc", showFormatting: true, fmt);
        Assert.True(dlg.AlignCenterToggle.IsChecked);
        Assert.Equal(System.Windows.TextAlignment.Center, dlg.ContentTextBox.TextAlignment);
        Ok(dlg);
        Assert.Equal(fmt, dlg.ResultFormat);
    });
}
