using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// T7: sondas STA da janela de prévia do "Testar agora", nos dois temas, no tamanho do notebook (1366×768 a 125 % ≈
/// 1093×576 px úteis) e no mínimo. Quadros SINTÉTICOS (FolhaSintetica) — nenhuma câmera real. PNG só com
/// MPDF_DIGITALIZAR_SHOTS=&lt;pasta&gt;.
public sealed class DialogoTesteDigitalizacaoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-teste-dig-ui-{Guid.NewGuid():N}");

    public DialogoTesteDigitalizacaoTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Reserva : IReservaDoAparelho
    {
        public int Liberacoes;
        public ResultadoDoSalvamento Resultado { get; set; } = new(@"C:\Digitalizações\teste.pdf", null);
        public Task<ResultadoDoSalvamento> SalvarAsync(IReadOnlyList<PaginaParaMontar> paginas, ConfigRapida cfg, TipoDeFonte tipo) => Task.FromResult(Resultado);
        public void Dispose() => Liberacoes++;
    }

    private (DialogoTesteDigitalizacao D, ConfiguracoesDigitalizacaoViewModel Form) Criar(string tema, CatalogoFake catalogo,
        Func<IReservaDoAparelho?> reservar, Action<ConfiguracoesDigitalizacaoViewModel>? ajustar = null, double largura = 920, double altura = 568)
    {
        _ = Application.Current;
        var form = new ConfiguracoesDigitalizacaoViewModel(new AppConfig(_dir), new ServicosDaConfigDigitalizacao { Catalogo = new CatalogoFake() });
        Bombear(form.Carregamento);
        ajustar?.Invoke(form);
        var vm = new TesteDaDigitalizacaoViewModel(form, catalogo, new PintorDePrevia(Dispatcher.CurrentDispatcher), reservar,
            registrarFalha: _ => { });
        var d = new DialogoTesteDigitalizacao(vm, iniciarAoCarregar: false);
        d.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml"),
        });
        // 1366×768 a 125 %: ≈ 576 px úteis de altura (a janela se limita a área útil − 8).
        d.MaxHeight = double.PositiveInfinity;
        d.Width = largura;
        d.Height = altura;
        d.WindowStartupLocation = WindowStartupLocation.Manual;
        d.Left = -10000; d.Top = -10000;
        d.ShowActivated = false;
        d.Show();
        Escoar();
        return (d, form);
    }

    private static PaginaCapturada FotoDeFolha()
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: true, blocoPreto: true);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 1600, 1200, graus: 5);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_CameraAoVivo_ComContorno_ECapturaDeTeste(string tema) => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Cam("cam-1", "Logitech C925e (sintética)"));
        var foto = FotoDeFolha();
        catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam("cam-1")) { Foto = () => foto };
        var reserva = new Reserva();
        var (d, form) = Criar(tema, catalogo, () => reserva, f => { f.Ocr = false; f.Giro = GiroDaPagina.Direita; });
        try
        {
            var vm = d.ViewModel;
            Bombear(vm.IniciarAsync());
            Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
            var cam = catalogo.UltimaCamera;
            cam.Receptor!(foto.Imagem, foto.LarguraPx, foto.AlturaPx); // como o Media Foundation faria
            BombearAte(() => vm.CantosAoVivo is not null, "contorno da folha na prévia");
            Assert.Equal("Folha encontrada.", ((TextBlock)d.FindName("LblFolhaAoVivo")).Text);
            Assert.True(((FrameworkElement)d.FindName("PainelCameraTeste")).IsVisible);
            Assert.True(((FrameworkElement)d.FindName("LblSemResultado")).IsVisible);
            Salvar(d, $"teste-digitalizacao-ao-vivo-{tema.ToLowerInvariant()}");

            Bombear(vm.CapturarCommand.ExecuteAsync(null));
            Assert.NotNull(vm.Resultado);
            var img = (Image)d.FindName("ImgResultadoTeste");
            Assert.True(img.IsVisible);
            var bmp = Assert.IsAssignableFrom<BitmapSource>(img.Source);
            Assert.True(bmp.PixelWidth > bmp.PixelHeight, "A4 em pé girada 90° tem de sair deitada");
            Assert.Contains("girada 90° à direita", ((TextBlock)d.FindName("LblResultado")).Text);
            Assert.True(((Button)d.FindName("BtnSalvarTeste")).IsEnabled);
            ConferirLayout(d);
            Salvar(d, $"teste-digitalizacao-camera-{tema.ToLowerInvariant()}");

            // Ajuste fino: Cor na própria janela (ligada ao formulário) reprocessa sem nova foto.
            ((ComboBox)d.FindName("CmbModoTeste")).SelectedValue = ModoDeCor.Colorido;
            Assert.Equal(ModoDeCor.Colorido, form.Modo);
            Bombear(vm.Trabalho);
            Assert.Equal(1, cam.Fotos);
            Assert.Equal(PixelFormats.Bgr24, Assert.IsAssignableFrom<BitmapSource>(img.Source).Format);
            Assert.True(form.TemAlteracoes); // volta para a aba como alteração NÃO salva

            // v2.21.0: Qualidade da imagem na própria janela + tamanho estimado da página codificada.
            var tamanho = (TextBlock)d.FindName("LblTamanhoTeste");
            Assert.True(tamanho.IsVisible);
            Assert.Matches(@"^≈ \d+(,\d)? (KB|MB) por página \((JPEG|PNG)\)$", tamanho.Text);
            // Revisão M1: o leitor de tela ouve o VALOR (o nome vem do texto), não um rótulo fixo.
            Assert.Equal(tamanho.Text, System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(tamanho).GetName());
            // Revisão M7: a dica do ajuste volta com mensagem vazia e fica sempre no bloco de qualidade (dica de contexto).
            var dica = (TextBlock)d.FindName("LblDicaAjuste");
            vm.Mensagem = "Teste salvo";
            Escoar();
            Assert.False(dica.IsVisible);
            vm.Mensagem = "";
            Escoar();
            Assert.True(dica.IsVisible);
            vm.Mensagem = null;
            Escoar();
            Assert.True(dica.IsVisible);
            Assert.Equal(dica.Text, ((FrameworkElement)d.FindName("BlocoQualidade")).ToolTip);
            long antes = vm.Resultado!.TamanhoBytes;
            ((ComboBox)d.FindName("CmbCompressaoTeste")).SelectedValue = CompressaoDaPagina.SemPerdas;
            ((ComboBox)d.FindName("CmbResolucaoTeste")).SelectedValue = 300;
            Assert.Equal(CompressaoDaPagina.SemPerdas, form.Compressao);
            Assert.Equal(300, form.ResolucaoFinal);
            Bombear(vm.Trabalho);
            BombearAte(() => !vm.Ocupado, "reprocessar com a qualidade nova");
            Assert.Equal(1, cam.Fotos);
            Assert.EndsWith("(PNG)", tamanho.Text);
            Assert.True(vm.Resultado!.TamanhoBytes > antes, $"sem perdas a 300 dpi ({vm.Resultado.TamanhoBytes} B) devia pesar mais que antes ({antes} B)");
            Assert.Equal(300, vm.Resultado.Dpi, 0.5);
            foreach (var nome in new[] { "CmbResolucaoTeste", "CmbCompressaoTeste", "CmbRealceTeste", "CmbNitidezTeste" })
                Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName((ComboBox)d.FindName(nome))), nome);
            ConferirLayout(d);

            d.Close();
            Bombear(d.Encerramento!);
            Assert.True(cam.Liberada);
            Assert.Equal(1, reserva.Liberacoes);
            // Revisão I2: o próximo "Testar agora" espera ESTE encerramento antes de reservar.
            Assert.Same(d.Encerramento, DialogoTesteDigitalizacao.UltimoEncerramento);
        }
        finally { d.Close(); }
    });

    // Revisão M2/M8: seletores habilitados durante a foto (o foco do teclado não cai), foco inicial no 1º seletor,
    // "Tentar de novo" com nome para o leitor de tela, falha do rodapé na cor de erro do tema.
    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Acessibilidade_SeletoresLivresDuranteAFoto_FocoInicial_ECorDaFalha(string tema) => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var reserva = new Reserva { Resultado = new ResultadoDoSalvamento(null, "Sem permissão para gravar na pasta.") };
        var (d, _) = Criar(tema, catalogo, () => reserva, f => f.Ocr = false);
        try
        {
            var vm = d.ViewModel;
            Assert.Same(d.FindName("CmbModoTeste"), FocusManager.GetFocusedElement(d));
            Assert.Equal("Tentar de novo", AutomationProperties.GetName((Button)d.FindName("BtnTentarDeNovoTeste")));

            Bombear(vm.IniciarAsync());
            var cam = catalogo.UltimaCamera;
            cam.SeguraFoto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var capturando = vm.CapturarCommand.ExecuteAsync(null);
            Escoar();
            Assert.True(vm.Ocupado);
            foreach (var nome in new[] { "CmbModoTeste", "CmbPapelTeste", "CmbGiroTeste" })
                Assert.True(((ComboBox)d.FindName(nome)).IsEnabled, $"{nome} desabilitado durante a foto");
            cam.SeguraFoto.SetResult();
            Bombear(capturando);

            var lbl = (TextBlock)d.FindName("LblMensagem");
            Bombear(vm.SalvarTesteCommand.ExecuteAsync(null));
            Assert.True(vm.MensagemEhErro);
            Assert.Equal(((SolidColorBrush)d.FindResource("Cor.Erro")).Color, ((SolidColorBrush)lbl.Foreground).Color);
            Salvar(d, $"teste-digitalizacao-falha-ao-salvar-{tema.ToLowerInvariant()}");

            reserva.Resultado = new ResultadoDoSalvamento(@"C:\Digitalizações\teste.pdf", null);
            Bombear(vm.SalvarTesteCommand.ExecuteAsync(null));
            Assert.False(vm.MensagemEhErro);
            Assert.NotEqual(((SolidColorBrush)d.FindResource("Cor.Erro")).Color, ((SolidColorBrush)lbl.Foreground).Color);
        }
        finally { d.Close(); }
    });

    [Fact]
    public void Render_TamanhoMinimo_NadaCortado() => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (d, _) = Criar("Escuro", catalogo, () => new Reserva(), f => f.Ocr = false, largura: 760, altura: 500);
        try
        {
            Bombear(d.ViewModel.IniciarAsync());
            Bombear(d.ViewModel.CapturarCommand.ExecuteAsync(null));
            ConferirLayout(d);
            Salvar(d, "teste-digitalizacao-minimo-escuro");
        }
        finally { d.Close(); }
    });

    [Fact]
    public void Render_MotorOcupado_Erro_EAvisoDoGiroSemOcr() => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (d, _) = Criar("Claro", catalogo, () => null, f => { f.Ocr = false; f.Giro = GiroDaPagina.Automatico; });
        try
        {
            Bombear(d.ViewModel.IniciarAsync());
            Assert.True(((FrameworkElement)d.FindName("PainelErroTeste")).IsVisible);
            Assert.Equal(ServicoDigitalizacaoRapida.MensagemEmAndamento, ((TextBlock)d.FindName("LblErroTeste")).Text);
            Assert.True(((FrameworkElement)d.FindName("LblAvisoGiroTeste")).IsVisible);
            Assert.False(((Button)d.FindName("BtnSalvarTeste")).IsEnabled);
            Assert.Empty(catalogo.Abertas);
            Salvar(d, "teste-digitalizacao-erro-claro");
        }
        finally { d.Close(); }
    });

    [Fact]
    public void Render_Scanner_Pronto() => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var (d, _) = Criar("Escuro", catalogo, () => new Reserva(), f => f.Ocr = false);
        try
        {
            Bombear(d.ViewModel.IniciarAsync());
            Assert.True(((FrameworkElement)d.FindName("PainelScannerTeste")).IsVisible);
            Assert.True(((FrameworkElement)d.FindName("BtnDigitalizarTeste")).IsVisible);
            Assert.False(((FrameworkElement)d.FindName("PainelCameraTeste")).IsVisible);
            Salvar(d, "teste-digitalizacao-scanner-escuro");
        }
        finally { d.Close(); }
    });

    [Fact]
    public void Fechar_EEsc_SaoOBotaoDeCancelar() => Sta(() =>
    {
        var catalogo = new CatalogoFake();
        var (d, _) = Criar("Claro", catalogo, () => new Reserva());
        try { Assert.True(((Button)d.FindName("BtnFechar")).IsCancel); }
        finally { d.Close(); }
    });

    // ---------------------------------------------------------------- utilitários

    private static void ConferirLayout(DialogoTesteDigitalizacao d)
    {
        d.UpdateLayout();
        var root = (FrameworkElement)d.Content;
        foreach (var nome in new[] { "BtnSalvarTeste", "BtnFechar", "BtnCapturarTeste", "CmbModoTeste", "CmbPapelTeste", "CmbGiroTeste",
                     "CmbResolucaoTeste", "CmbCompressaoTeste", "CmbRealceTeste", "CmbNitidezTeste", "LblTamanhoTeste" })
        {
            var b = (FrameworkElement)d.FindName(nome);
            if (!b.IsVisible) continue;
            var p = b.TransformToAncestor(root).Transform(new Point(b.ActualWidth, b.ActualHeight));
            Assert.True(p.X <= root.ActualWidth + 0.5 && p.Y <= root.ActualHeight + 0.5, $"{nome} cortado em {p}");
            Assert.True(b.ActualWidth >= 40, $"{nome} espremido ({b.ActualWidth}px)");
        }
        var previa = (FrameworkElement)d.FindName("PreviaAoVivo");
        if (previa.IsVisible) Assert.True(previa.ActualHeight >= 120, $"prévia espremida ({previa.ActualHeight}px)");
        var moldura = (FrameworkElement)d.FindName("MolduraResultado");
        if (moldura.IsVisible) Assert.True(moldura.ActualHeight >= 100, $"resultado espremido ({moldura.ActualHeight}px)");
    }

    private static void Salvar(Window d, string nome)
    {
        d.UpdateLayout();
        var root = (FrameworkElement)d.Content;
        int w = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right);
        int h = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        if (Environment.GetEnvironmentVariable("MPDF_DIGITALIZAR_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(dir, nome + ".png"));
        enc.Save(fs);
    }

    private static void Escoar() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Bombear(Task t)
    {
        var frame = new DispatcherFrame();
        t.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var prazo = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Send, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        if (!t.IsCompleted) Dispatcher.PushFrame(frame);
        prazo.Stop();
        Assert.True(t.IsCompleted, "a tarefa não terminou em 30 s");
        t.GetAwaiter().GetResult();
        Escoar();
    }

    private static void BombearAte(Func<bool> condicao, string oQue)
    {
        var fim = DateTime.UtcNow.AddSeconds(30);
        while (!condicao() && DateTime.UtcNow < fim)
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (s, _) => { ((DispatcherTimer)s!).Stop(); frame.Continue = false; }, Dispatcher.CurrentDispatcher);
            Dispatcher.PushFrame(frame);
        }
        Assert.True(condicao(), "não aconteceu: " + oQue);
        Escoar();
    }

    private static void Sta(Action body)
    {
        Exception? erro = null;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { body(); }
            catch (Exception ex) { erro = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(90)), "thread STA não terminou em 90 s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
