using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using mPdf.App.Services.Navegadores;
using mPdf.App.ViewModels;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// A faixa do convite na janela de PRODUÇÃO (STA): colapsada sem convite (testes/sondas), aparece com o convite,
/// texto quebra em vez de cortar (janela estreita) e é região viva para o leitor de tela.
public class FaixaDoConviteTests
{
    [Fact]
    public void Faixa_SemConvite_Colapsada_ComConvite_Visivel_EAcessivel()
    {
        RunSta(() =>
        {
            var w = new MainWindow();
            w.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/Tokens.Escuro.xaml", UriKind.Absolute) });
            w.Width = 700; w.Height = 600;
            try
            {
                w.Show();
                w.UpdateLayout();
                var faixa = (FrameworkElement)w.FindName("ConviteLeitorPadraoBanner")!;
                Assert.Equal(Visibility.Collapsed, faixa.Visibility);

                var f = new ServicosFalsos();
                new GravadorDePoliticas(f.Registro).Ligar();
                var dir = Path.Combine(Path.GetTempPath(), $"mpdf-faixa-{Guid.NewGuid():N}");
                var convite = new ConviteLeitorPadraoViewModel(f.Criar(), new mPdf.Documents.AppConfig(dir), logCrash: _ => { });
                w.ViewModel.ConviteLeitorPadrao = convite;
                convite.AoMostrarJanela();
                w.UpdateLayout();

                Assert.Equal(Visibility.Visible, faixa.Visibility);
                var texto = (TextBlock)w.FindName("ConviteLeitorPadraoTexto")!;
                Assert.Equal(TextWrapping.Wrap, texto.TextWrapping);
                Assert.Equal(TextTrimming.None, texto.TextTrimming);
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(texto));
                Assert.Equal(ConviteLeitorPadraoViewModel.Texto, texto.Text);

                ((Button)w.FindName("ConviteAgoraNaoButton")!).Command.Execute(null);
                w.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, faixa.Visibility);
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
            finally
            {
                w.Close();
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
    }

    private static void RunSta(Action scenario)
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try { scenario(); }
            catch (Exception ex) { threadEx = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "thread STA não terminou dentro de 30s");
        if (threadEx is not null) ExceptionDispatchInfo.Capture(threadEx).Throw();
    }
}
