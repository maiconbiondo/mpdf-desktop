using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using mPdf.App.Views;

namespace mPdf.App.Tests;

/// Validação 6b: na lista do Juntar o rótulo "(RTF)"/"(imagem)" vinha colado ao FIM do caminho completo, que era
/// cortado pela largura do diálogo — o rótulo nunca aparecia. Mede o layout REAL do diálogo (STA, fora da tela):
/// com um caminho muito longo, o nome do arquivo e o rótulo ficam inteiros dentro da linha; a pasta é que é cortada.
public class MergeFilesDialogRotuloTests
{
    private const string Longo =
        @"C:\Users\maria\Documentos\Departamento financeiro\Contratos e aditivos de 2026\Fornecedores de serviços\";

    [Fact]
    public void CaminhoLongo_NomeERotuloInteirosNaLinha_PastaEmbaixo()
    {
        NaSta(() =>
        {
            var d = new MergeFilesDialog();
            d.Files.Add(Longo + "carta2.rtf");
            d.Files.Add(Longo + "paginas.tif");
            d.Files.Add(Longo + "amostra.pdf");
            d.WindowStartupLocation = WindowStartupLocation.Manual;
            d.Left = -10000; d.Top = -10000;
            d.Show();
            try
            {
                d.UpdateLayout();
                var lista = (ListBox)d.FindName("FilesList")!;
                string[] esperados = ["(RTF)", "(imagem)", ""];
                string[] nomes = ["carta2.rtf", "paginas.tif", "amostra.pdf"];
                for (int i = 0; i < 3; i++)
                {
                    var item = (ListBoxItem)lista.ItemContainerGenerator.ContainerFromIndex(i);
                    var linha = (FrameworkElement)VisualTreeHelper.GetChild(item, 0);
                    var nome = Achar(item, "Nome");
                    var rotulo = Achar(item, "Rotulo");
                    var pasta = Achar(item, "Pasta");

                    Assert.Equal(nomes[i], nome.Text);
                    Assert.Equal(Longo.TrimEnd('\\'), pasta.Text);
                    Assert.Equal(esperados[i], rotulo.Text);

                    // nome inteiro (não cortado) e dentro da linha
                    Assert.True(Cabe(nome, linha), $"nome '{nome.Text}' sai da linha");
                    Assert.False(Cortado(nome), $"nome '{nome.Text}' cortado");
                    if (esperados[i].Length > 0)
                    {
                        Assert.Equal(Visibility.Visible, rotulo.Visibility);
                        Assert.True(rotulo.ActualWidth > 5, $"rótulo {esperados[i]} sem largura");
                        Assert.True(Cabe(rotulo, linha), $"rótulo {esperados[i]} sai da linha");
                        Assert.False(Cortado(rotulo), $"rótulo {esperados[i]} cortado");
                    }
                    else Assert.Equal(Visibility.Collapsed, rotulo.Visibility);
                    // a pasta (longa) é a parte que encolhe, com reticências, sem empurrar nada para fora
                    Assert.True(Cabe(pasta, linha), "pasta sai da linha");
                    Assert.Equal(TextTrimming.CharacterEllipsis, pasta.TextTrimming);
                    Assert.Equal(item.ToolTip, d.Files[i]); // caminho completo no tooltip
                }
            }
            finally { d.Close(); }
        });
    }

    private static TextBlock Achar(ListBoxItem item, string nome) =>
        (TextBlock)(item.Template.FindName(nome, item) ?? throw new InvalidOperationException($"'{nome}' não achado"));

    /// Retângulo do elemento, na coordenada da linha, inteiro dentro dela.
    private static bool Cabe(FrameworkElement el, FrameworkElement linha)
    {
        var r = el.TransformToAncestor(linha).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        return r.Left >= -0.5 && r.Right <= linha.ActualWidth + 0.5 && r.Width > 0;
    }

    /// O texto pediu mais largura do que recebeu (cortado/reticências).
    private static bool Cortado(TextBlock t)
    {
        t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return t.DesiredSize.Width - t.Margin.Left - t.Margin.Right > t.ActualWidth + 0.5; // DesiredSize inclui a margem
    }

    private static void NaSta(Action a)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(20)), "thread STA não terminou");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
