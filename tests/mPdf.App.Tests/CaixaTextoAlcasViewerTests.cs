using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using mPdf.Editing;
using Xunit;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace mPdf.App.Tests;

/// v2.23: as alças de largura da caixa de texto aparecem na árvore visual DE VERDADE (o XAML do PdfViewerControl),
/// sobre as bordas esquerda/direita do overlay de seleção, e somem ao desselecionar. Controle positivo e negativo na
/// mesma janela (mesmo padrão STA de ViewerIntegrationTests).
public class CaixaTextoAlcasViewerTests
{
    [Fact]
    public void Viewer_CaixaDeTextoSelecionada_MostraAlcasNasBordas()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try { Cenario(); }
            catch (Exception ex) { threadEx = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)), "thread STA não terminou dentro de 40s");
        if (threadEx is not null) ExceptionDispatchInfo.Capture(threadEx).Throw();
    }

    private static void Cenario()
    {
        var ed = PdfEditorFactory.Create();
        byte[] pdf = ed.AddAnnotation(ed.ExtractPages(Fixtures.ThirtyPages(), new[] { 0 }), new AnnotationData
        {
            Id = "ft", Kind = AnnotationKind.FreeText, PageIndex = 0, Content = "TESTE", FontSizePt = 12,
            LeftPt = 100, BottomPt = 700, RightPt = 220, TopPt = 720,
        });
        string path = Path.Combine(Path.GetTempPath(), $"mpdf-alcas-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, pdf);
        DocumentViewModel? doc = null;
        Window? window = null;
        try
        {
            doc = new DocumentViewModel(DocumentSession.Open(path), editor: ed);
            var control = new PdfViewerControl { DataContext = doc };
            window = new Window { Width = 1000, Height = 800, Content = control, ShowActivated = false };
            window.Show();
            Pump(() => doc.Pages[0].ImageSource is not null, TimeSpan.FromSeconds(20));

            var caixa = ed.ReadAnnotations(pdf).Single();
            doc.SelectedAnnotation = caixa;
            Pump(() => Alcas(window).Count == 2, TimeSpan.FromSeconds(5));
            var alcas = Alcas(window);
            Assert.Equal(2, alcas.Count);

            var page = doc.Pages[0];
            var overlay = page.AnnotationSelectionRect;
            var border = FindVisualChildren<Border>(window).First(b => b.Name == "PageBorder" && ReferenceEquals(b.DataContext, page));
            var centros = alcas
                .Select(r => r.TransformToAncestor(border).Transform(new Point(r.ActualWidth / 2, r.ActualHeight / 2)))
                .OrderBy(p => p.X).ToList();
            Assert.Equal(overlay.Left, centros[0].X, 1.0);
            Assert.Equal(overlay.Right, centros[1].X, 1.0);
            Assert.All(centros, c => Assert.Equal(overlay.Top + overlay.Height / 2, c.Y, 1.0));

            // desselecionar: as alças somem
            doc.SelectedAnnotation = null;
            Pump(() => Alcas(window).Count == 0, TimeSpan.FromSeconds(5));
            Assert.Empty(Alcas(window));
        }
        finally
        {
            window?.Close();
            doc?.Dispose();
            try { PendingDisposals.WaitAll(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            try { File.Delete(path); } catch (IOException) { }
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        }
    }

    /// Retângulos VISÍVEIS com a cara das alças (preenchimento branco, contorno azul da seleção, 8×16).
    private static List<Rectangle> Alcas(Window w) => FindVisualChildren<Rectangle>(w)
        .Where(r => r.IsVisible && r.Fill is SolidColorBrush { Color: var f } && f == Colors.White
                    && r.Stroke is SolidColorBrush { Color: var s } && s == Color.FromRgb(0x21, 0x96, 0xF3)
                    && Math.Abs(r.ActualWidth - PageViewModel.FreeTextHandleShortPx) < 0.1
                    && Math.Abs(r.ActualHeight - PageViewModel.FreeTextHandleLongPx) < 0.1)
        .ToList();

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var d in FindVisualChildren<T>(child)) yield return d;
        }
    }

    private static void Pump(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(50);
        }
    }
}
