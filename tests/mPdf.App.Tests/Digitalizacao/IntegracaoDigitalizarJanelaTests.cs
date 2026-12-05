using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using mPdf.Signing;
using Xunit;

namespace mPdf.App.Tests.Digitalizacao;

/// Digitalizar (Tarefa 5): a fiação REAL das entradas — a `MainWindow` de produção (XAML compilado) com um
/// `MainViewModel` de fakes: botão da barra, botão da tela inicial e Ctrl+Shift+D disparam o MESMO comando (o
/// diálogo fake é chamado); o botão "Digitalizar…" do organizador dispara o Inserir digitalização. Sondas de render
/// nos dois temas (PNG só com MPDF_DIGITALIZAR_SHOTS=<pasta>, gravados em <pasta>\integracao). Sem câmera, sem
/// janela real de digitalização.
public sealed class IntegracaoDigitalizarJanelaTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-dig-janela-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static void RunSta(Action cenario)
    {
        Exception? erro = null;
        var t = new Thread(() =>
        {
            try { cenario(); }
            catch (Exception ex) { erro = ex; }
            finally
            {
                try { PendingDisposals.WaitAll(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "thread STA não terminou em 60 s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }

    private MainViewModel Vm(IDigitalizarDialogService digitalizar, string sub) => new(
        new NenhumArquivo(), new RecentFilesStore(Path.Combine(_dir, sub, "recentes")), _ => { },
        new AppConfig(Path.Combine(_dir, sub, "config")), new NuncaFecha(),
        stampGallery: new StampGallery(Path.Combine(_dir, sub, "carimbos")), notifyInfo: _ => { },
        editor: new FakePdfEditor(), listSigningCertificates: () => Array.Empty<SigningCertificateInfo>(),
        digitalizarDialog: digitalizar);

    private static void Tema(FrameworkElement alvo, string tema)
    {
        alvo.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml") });
        alvo.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/mPdfTheme.xaml") });
    }

    private static void Clicar(Button b)
    {
        Assert.True(b.IsEnabled, $"{b.Name} desabilitado");
        ((IInvokeProvider)new ButtonAutomationPeer(b).GetPattern(PatternInterface.Invoke)!).Invoke();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static T? Achar<T>(DependencyObject raiz) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(raiz); i++)
        {
            var c = VisualTreeHelper.GetChild(raiz, i);
            if (c is T t) return t;
            if (Achar<T>(c) is { } r) return r;
        }
        return null;
    }

    private static void Salvar(Visual v, int w, int h, string nome)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        if (Environment.GetEnvironmentVariable("MPDF_DIGITALIZAR_SHOTS") is not { Length: > 0 } raiz) return;
        var dir = Path.Combine(raiz, "integracao");
        Directory.CreateDirectory(dir);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(dir, nome + ".png"));
        enc.Save(fs);
    }

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void MainWindow_BarraTelaInicialEAtalho_DisparamOMesmoComando(string tema)
    {
        RunSta(() =>
        {
            var fake = new DigitalizarFixo(null);
            var vm = Vm(fake, tema);
            var janela = new MainWindow(vm) { WindowState = WindowState.Normal, Width = 1200, Height = 800, Left = -10000, Top = -10000, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual };
            Tema(janela, tema);
            try
            {
                janela.Show();
                janela.UpdateLayout();

                // 1) barra de comandos
                var barra = (Button)janela.FindName("BtnDigitalizar");
                Assert.Same(vm.DigitalizarCommand, barra.Command);
                Assert.Equal("Digitalizar", AutomationPeer(barra));
                Assert.Contains("Ctrl+Shift+D", (string)barra.ToolTip);
                Assert.True(barra.IsVisible);
                Clicar(barra);
                Assert.Equal(1, fake.Chamadas);

                // 2) tela inicial (sem documento aberto), ao lado do Abrir
                var inicio = Achar<WelcomeView>(janela)!;
                Assert.True(inicio.IsVisible);
                var botaoInicio = (Button)inicio.FindName("BtnDigitalizar");
                Assert.Same(vm.DigitalizarCommand, botaoInicio.Command);
                Assert.True(botaoInicio.IsVisible);
                var abrir = Achar<Button>((DependencyObject)VisualTreeHelper.GetParent(botaoInicio))!;
                Assert.Same(vm.OpenFileCommand, abrir.Command); // mesmo par: Abrir | Digitalizar
                Clicar(botaoInicio);
                Assert.Equal(2, fake.Chamadas);

                // 3) Ctrl+Shift+D: um único atalho com esse gesto, ligado ao MESMO comando
                var atalhos = janela.InputBindings.OfType<KeyBinding>()
                    .Where(k => k.Key == Key.D && k.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)).ToList();
                var atalho = Assert.Single(atalhos);
                Assert.Same(vm.DigitalizarCommand, atalho.Command);
                Assert.DoesNotContain(janela.InputBindings.OfType<KeyBinding>(), k => k.Key == Key.D && !ReferenceEquals(k, atalho));
                atalho.Command.Execute(atalho.CommandParameter);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(3, fake.Chamadas);
                Assert.Empty(vm.Documents); // fake cancelou as três: nada abriu

                // a barra continua cabendo em 1200 px com o botão novo
                var esq = (StackPanel)janela.FindName("CommandBarLeft");
                var dir = (StackPanel)janela.FindName("CommandBarRight");
                Assert.True(esq.ActualWidth + dir.ActualWidth <= ((Grid)esq.Parent).ActualWidth + 0.5, "command bar estourou 1200 px");

                Salvar(janela, 1200, (int)Math.Ceiling(janela.ActualHeight), $"janela-inicio-{tema.ToLowerInvariant()}");
            }
            finally
            {
                janela.Close();
            }
        });
    }

    private static string AutomationPeer(Button b) => System.Windows.Automation.AutomationProperties.GetName(b);

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Organizador_BotaoDigitalizar_DisparaOInserirDigitalizacao(string tema)
    {
        RunSta(() =>
        {
            var fake = new DigitalizarFixo(null);
            var editor = new FakePdfEditor();
            using var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
            using var org = new OrganizerViewModel(sessao, editor, _ => { }, () => true, new NenhumArquivo(), _ => { },
                digitalizarDialog: fake);
            var view = new PageOrganizerView { DataContext = new { Organizer = org } };
            // área do documento a 1200 px: janela − rail (58)
            var host = new Window { Content = view, Width = 1142, Height = 420, Left = -10000, Top = -10000, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, WindowStyle = WindowStyle.None };
            Tema(host, tema);
            try
            {
                host.Show();
                host.UpdateLayout();
                var botao = (Button)view.FindName("BtnInserirDigitalizacao");
                Assert.Same(org.InsertScanCommand, botao.Command);
                Assert.True(botao.IsVisible);
                // ao lado do Inserir de arquivo
                var acoes = (Panel)VisualTreeHelper.GetParent(botao);
                int i = acoes.Children.IndexOf(botao);
                Assert.Same(org.InsertCommand, ((Button)acoes.Children[i - 1]).Command);
                // a barra de ações cabe (nada cortado à direita)
                var fim = botao.TransformToAncestor(view).Transform(new Point(botao.ActualWidth, 0));
                Assert.True(fim.X <= view.ActualWidth, $"botão termina em {fim.X:0} de {view.ActualWidth:0}");
                var grade = (Grid)VisualTreeHelper.GetParent(acoes);
                double usada = grade.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) != 1).Sum(c => c.ActualWidth);
                Assert.True(usada <= grade.ActualWidth + 0.5, $"barra do organizador usa {usada:0} de {grade.ActualWidth:0}");

                Clicar(botao);
                Assert.Equal(1, fake.Chamadas);
                Assert.Equal(0, editor.InsertPagesCallCount); // cancelado: nada inserido

                Salvar(host, 1142, 120, $"organizador-barra-{tema.ToLowerInvariant()}");
            }
            finally { host.Close(); }
        });
    }

    /// Tarefa 6 (achado da T5): a 1200 px COM o painel de miniaturas aberto (238 px, continua visível no organizador),
    /// a área do organizador fica com 1142 − 238 = 904 px — a barra de ações inteira (até "Concluir") tem de caber.
    [Theory]
    [InlineData("Claro", 1142)]
    [InlineData("Escuro", 904)]
    [InlineData("Claro", 904)]
    public void Organizador_BarraCabe_ComOPainelDeMiniaturasAberto(string tema, int largura)
    {
        RunSta(() =>
        {
            using var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
            using var org = new OrganizerViewModel(sessao, new FakePdfEditor(), _ => { }, () => true, new NenhumArquivo(), _ => { },
                digitalizarDialog: new DigitalizarFixo(null));
            var view = new PageOrganizerView { DataContext = new { Organizer = org } };
            var host = new Window { Content = view, Width = largura, Height = 420, Left = -10000, Top = -10000, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize };
            Tema(host, tema);
            try
            {
                host.Show();
                host.UpdateLayout();
                var acoes = (Panel)VisualTreeHelper.GetParent((Button)view.FindName("BtnInserirDigitalizacao"));
                var grade = (Grid)VisualTreeHelper.GetParent(acoes);
                double usada = grade.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) != 1)
                    .Sum(c => c.DesiredSize.Width);
                Assert.True(usada <= grade.ActualWidth + 0.5, $"barra do organizador pede {usada:0} de {grade.ActualWidth:0} px");
                foreach (var b in acoes.Children.OfType<Button>().Append(Achar<Button>((DependencyObject)grade.Children[^1])!))
                {
                    var fim = b.TransformToAncestor(view).Transform(new Point(b.ActualWidth, 0));
                    Assert.True(fim.X <= view.ActualWidth + 0.5 && b.ActualWidth + b.Margin.Left + b.Margin.Right >= b.DesiredSize.Width - 0.5,
                        $"botão cortado: termina em {fim.X:0} de {view.ActualWidth:0}");
                }
                Salvar(host, largura, 120, $"organizador-barra-{largura}-{tema.ToLowerInvariant()}");
            }
            finally { host.Close(); }
        });
    }

    private sealed class NenhumArquivo : IFileDialogService
    {
        public string? PickPdfToOpen() => null;
        public string? PickPdfToSaveAs(string currentPath) => null;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => null;
    }

    private sealed class NuncaFecha : IConfirmCloseService
    {
        public CloseConfirmation Confirm(string documentTitle) => CloseConfirmation.Cancel;
    }
}
