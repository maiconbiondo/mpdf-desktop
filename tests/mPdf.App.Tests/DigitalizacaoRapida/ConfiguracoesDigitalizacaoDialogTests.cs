using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): sondas STA da aba "Digitalização" no diálogo Configurações real, nos dois temas.
/// PNG só com MPDF_DIGITALIZAR_SHOTS=<pasta>. Nada de disco real (AppConfig temporário, verificador por delegate).
public sealed class ConfiguracoesDigitalizacaoDialogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-cfgdig-ui-{Guid.NewGuid():N}");

    public ConfiguracoesDigitalizacaoDialogTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FonteDeAtualizacaoNula : IUpdateSource
    {
        public Task<LatestRelease?> GetLatestAsync(CancellationToken ct) => Task.FromResult<LatestRelease?>(null);
    }

    private (ConfiguracoesDialog Dialogo, ConfiguracoesViewModel Vm) Criar(string tema, Func<string, string?>? verificar = null,
        int aba = ConfiguracoesViewModel.AbaDigitalizacao, Action? suspender = null, Action? retomar = null)
    {
        _ = Application.Current; // pack:// precisa do esquema registrado
        var config = new AppConfig(_dir);
        var catalogo = new CatalogoFake();
        catalogo.Dispositivos.Add(CatalogoFake.Cam());
        catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var servicos = new ServicosDaConfigDigitalizacao
        {
            Catalogo = catalogo,
            VerificarPasta = verificar ?? (_ => null),
            ConflitoAtual = () => null,
            SuspenderAtalho = suspender ?? (() => { }),
            RetomarAtalho = retomar ?? (() => { }),
        };
        var dig = new ConfiguracoesDigitalizacaoViewModel(config, servicos, () => new DateTime(2026, 12, 4, 14, 32, 0));
        var vm = new ConfiguracoesViewModel(() => true, _ => { }, () => { }, () => new FonteDeAtualizacaoNula(),
            logCrash: _ => { }, config: config, digitalizacao: dig, abaInicial: aba);
        var d = new ConfiguracoesDialog(vm);
        d.PerguntarAoFechar = () => CloseConfirmation.Discard; // nunca a MessageBox real numa sonda
        d.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml"),
        });
        d.WindowStartupLocation = WindowStartupLocation.Manual;
        d.Left = -10000; d.Top = -10000;
        d.ShowActivated = false;
        d.Show();
        Bombear(dig.Carregamento);
        d.UpdateLayout();
        return (d, vm);
    }

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void AbaDigitalizacao_RenderizaTodosOsCampos_NosDoisTemas(string tema) => Sta(() =>
    {
        var (d, vm) = Criar(tema);
        try
        {
            Assert.Equal(1, ((TabControl)d.FindName("Abas")).SelectedIndex);
            foreach (var nome in new[]
                     {
                         "CmbAparelhoRapido", "CmbModoRapido", "CmbPapelRapido", "CmbGiroRapido", "CmbResolucaoRapida", "CmbOrigemRapida",
                         "OcrRapidoCheckBox", "CmbResolucaoFinalRapida", "CmbCompressaoRapida", "CmbRealceRapido", "CmbNitidezRapida",
                         "PastaRapidaTextBox", "EscolherPastaButton", "PadraoNomeTextBox", "ExemploNomeText",
                         "CmbCliqueRapido", "AtalhoTextBox", "LimparAtalhoButton", "PadraoAtalhoButton", "IniciarComWindowsCheckBox",
                         "TestarAgoraButton", "DescartarButton", "SalvarDigitalizacaoButton",
                     })
            {
                var e = Assert.IsAssignableFrom<FrameworkElement>(d.FindName(nome));
                Assert.True(e.IsVisible, $"{nome} invisível");
            }
            Assert.Equal("Exemplo: Digitalização 2026-12-04 14h32.pdf", ((TextBlock)d.FindName("ExemploNomeText")).Text);
            Assert.Equal("Ctrl+Alt+D", ((TextBox)d.FindName("AtalhoTextBox")).Text);
            var aparelho = (ComboBox)d.FindName("CmbAparelhoRapido");
            Assert.Equal(3, aparelho.Items.Count);
            Assert.Equal(ConfiguracoesDigitalizacaoViewModel.RotuloAutomatico, ((OpcaoDoDigitalizar<string?>)aparelho.SelectedItem).Rotulo);
            Assert.False(((FrameworkElement)d.FindName("CmbSensibilidade")).IsVisible); // só no Lote
            Assert.False(((FrameworkElement)d.FindName("AvisoGiroText")).IsVisible);    // OCR ligado: sem aviso
            Assert.Equal("Automático (pelo texto — precisa do OCR)",
                ((OpcaoDoDigitalizar<GiroDaPagina>)((ComboBox)d.FindName("CmbGiroRapido")).SelectedItem).Rotulo);
            Assert.False(((Button)d.FindName("SalvarDigitalizacaoButton")).IsEnabled);   // nada alterado
            // "Qualidade da imagem": o padrão (Original / Alta / Suave / Suave) selecionado, com nome para o leitor de tela.
            Assert.Equal("Original (a da câmera)", ((OpcaoDoDigitalizar<int>)((ComboBox)d.FindName("CmbResolucaoFinalRapida")).SelectedItem).Rotulo);
            Assert.Equal("Alta (mais detalhe)", ((OpcaoDoDigitalizar<CompressaoDaPagina>)((ComboBox)d.FindName("CmbCompressaoRapida")).SelectedItem).Rotulo);
            Assert.Equal("Suave", ((OpcaoDoDigitalizar<RealceDaFolha>)((ComboBox)d.FindName("CmbRealceRapido")).SelectedItem).Rotulo);
            Assert.Equal("Suave", ((OpcaoDoDigitalizar<NitidezDaFolha>)((ComboBox)d.FindName("CmbNitidezRapida")).SelectedItem).Rotulo);
            foreach (var (nome, rotulo) in new[] { ("CmbResolucaoFinalRapida", "Resolução final"), ("CmbCompressaoRapida", "Compressão"),
                         ("CmbRealceRapido", "Realce"), ("CmbNitidezRapida", "Nitidez") })
                Assert.Equal(rotulo, AutomationProperties.GetName((ComboBox)d.FindName(nome)));
            ((ComboBox)d.FindName("CmbCompressaoRapida")).SelectedValue = CompressaoDaPagina.Economica;
            Assert.Equal(CompressaoDaPagina.Economica, vm.Digitalizacao.Compressao);
            Assert.True(((Button)d.FindName("SalvarDigitalizacaoButton")).IsEnabled);
            vm.Digitalizacao.Descartar();
            Escoar();

            // Botões da aba inteiros dentro da janela.
            var root = (FrameworkElement)d.Content;
            foreach (var nome in new[] { "TestarAgoraButton", "SalvarDigitalizacaoButton" })
            {
                var b = (FrameworkElement)d.FindName(nome);
                var p = b.TransformToAncestor(root).Transform(new Point(b.ActualWidth, b.ActualHeight));
                Assert.True(p.X <= root.ActualWidth + 0.5 && p.Y <= root.ActualHeight + 0.5, $"{nome} cortado em {p}");
            }
            Assert.True(d.ActualHeight <= 752.5, $"diálogo com {d.ActualHeight}px (área útil de 768)");
            Salvar(d, $"configuracoes-digitalizacao-{tema.ToLowerInvariant()}");

            // Lote: aparece a sensibilidade; o Salvar habilita.
            vm.Digitalizacao.Clique = ComportamentoDoClique.Lote;
            Escoar();
            Assert.True(((FrameworkElement)d.FindName("CmbSensibilidade")).IsVisible);
            Assert.True(((Button)d.FindName("SalvarDigitalizacaoButton")).IsEnabled);
            var rolagem = (ScrollViewer)d.FindName("RolagemDigitalizacao");
            rolagem.ScrollToEnd();
            Escoar();
            Salvar(d, $"configuracoes-digitalizacao-lote-{tema.ToLowerInvariant()}");
            vm.Digitalizacao.Descartar();
        }
        finally { d.Close(); }
    });

    // T7: "Girar a página" com o OCR desmarcado mostra o aviso perto do combo; o combo cabe na largura da aba.
    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void GiroAutomaticoSemOcr_MostraOAvisoPertoDoCombo(string tema) => Sta(() =>
    {
        var (d, vm) = Criar(tema);
        try
        {
            vm.Digitalizacao.Ocr = false;
            Escoar();
            var aviso = (TextBlock)d.FindName("AvisoGiroText");
            Assert.True(aviso.IsVisible);
            Assert.Equal(ConfiguracoesDigitalizacaoViewModel.DicaGiroSemOcr, aviso.Text);
            var combo = (FrameworkElement)d.FindName("CmbGiroRapido");
            var root = (FrameworkElement)d.Content;
            var p = combo.TransformToAncestor(root).Transform(new Point(combo.ActualWidth, combo.ActualHeight));
            Assert.True(p.X <= root.ActualWidth + 0.5, $"combo do giro cortado em {p}");
            Assert.True(d.ActualHeight <= 752.5, $"diálogo com {d.ActualHeight}px (área útil de 768)");
            Salvar(d, $"configuracoes-digitalizacao-giro-sem-ocr-{tema.ToLowerInvariant()}");
            // 1366×768 a 125 %: ≈ 574 px úteis — as abas encolhem e rolam (Minor 11); o "Testar agora" continua inteiro.
            d.AlturaDasAbas = ConfiguracoesDialog.AlturaDasAbasQueCabe(d.ActualHeight, d.AlturaDasAbas, 574);
            Escoar();
            Assert.True(d.ActualHeight <= 574.5, $"diálogo com {d.ActualHeight}px em 1366×768 a 125 %");
            var testar = (FrameworkElement)d.FindName("TestarAgoraButton");
            var pt = testar.TransformToAncestor(root).Transform(new Point(testar.ActualWidth, testar.ActualHeight));
            Assert.True(pt.Y <= root.ActualHeight + 0.5, $"Testar agora cortado em {pt}");
            Salvar(d, $"configuracoes-digitalizacao-125-{tema.ToLowerInvariant()}");
        }
        finally { d.Close(); }
    });

    [Fact]
    public void Geral_ContinuaComOsControlesDeAntes() => Sta(() =>
    {
        var (d, _) = Criar("Claro", aba: ConfiguracoesViewModel.AbaGeral);
        try
        {
            Assert.True(((FrameworkElement)d.FindName("NitidezExtraCheckBox")).IsVisible);
            Assert.True(((FrameworkElement)d.FindName("VerificarButton")).IsVisible);
            Salvar(d, "configuracoes-geral-claro");
        }
        finally { d.Close(); }
    });

    // Revisão final (Minor 10): fechar com alterações pergunta; "Salvar" com pasta recusada mostra o erro na aba e o
    // diálogo NÃO prende — fechar de novo e "Descartar" sai.
    [Fact]
    public void Fechar_Salvar_PastaSemGravacao_MostraOErro_EDescartarDepoisFecha() => Sta(() =>
    {
        const string erro = "Sem permissão de gravação em \"C:\\Windows\". Escolha outra pasta.";
        var (d, vm) = Criar("Escuro", verificar: _ => erro, aba: ConfiguracoesViewModel.AbaGeral);
        try
        {
            vm.Digitalizacao.Pasta = @"C:\Windows";
            int perguntas = 0;
            d.PerguntarAoFechar = () => { perguntas++; return CloseConfirmation.Save; };
            d.Close();
            Bombear(d.FechamentoEmCurso!);
            Assert.Equal(1, perguntas);
            Assert.True(d.IsVisible, "o diálogo fechou mesmo com a pasta recusada");
            Assert.Equal(ConfiguracoesViewModel.AbaDigitalizacao, vm.AbaSelecionada);
            d.UpdateLayout();
            var texto = (TextBlock)d.FindName("ErroDigitalizacaoText");
            Assert.True(texto.IsVisible);
            Assert.Equal(erro, texto.Text);
            Salvar(d, "configuracoes-digitalizacao-erro-pasta-escuro");
            d.PerguntarAoFechar = () => { perguntas++; return CloseConfirmation.Discard; };
            d.Close();
            Bombear(d.FechamentoEmCurso!);
            Assert.Equal(2, perguntas);
            Assert.False(d.IsVisible);
            Assert.Equal(new OpcoesDigitalizacaoRapida(), new AppConfig(_dir).DigitalizacaoRapida);
        }
        finally { d.PerguntarAoFechar = () => CloseConfirmation.Discard; d.Close(); }
        Assert.False(d.IsVisible);
    });

    [Fact]
    public void Fechar_ComAlteracoesValidas_Salvar_GravaEFecha() => Sta(() =>
    {
        var (d, vm) = Criar("Claro");
        vm.Digitalizacao.Ocr = false;
        d.PerguntarAoFechar = () => CloseConfirmation.Save;
        d.Close();
        Bombear(d.FechamentoEmCurso!);
        Assert.False(d.IsVisible);
        Assert.False(new AppConfig(_dir).DigitalizacaoRapida.Ocr);
    });

    [Fact]
    public void Fechar_ComAlteracoes_Cancelar_FicaAberto_SemGravar() => Sta(() =>
    {
        var (d, vm) = Criar("Claro", aba: ConfiguracoesViewModel.AbaGeral);
        try
        {
            vm.Digitalizacao.Ocr = false;
            d.PerguntarAoFechar = () => CloseConfirmation.Cancel;
            d.Close();
            Bombear(d.FechamentoEmCurso!);
            Assert.True(d.IsVisible);
            Assert.Equal(ConfiguracoesViewModel.AbaDigitalizacao, vm.AbaSelecionada);
            Assert.True(new AppConfig(_dir).DigitalizacaoRapida.Ocr);
        }
        finally { d.PerguntarAoFechar = () => CloseConfirmation.Discard; d.Close(); }
    });

    // Revisão final I12: foco na caixa do atalho suspende o atalho global; sair dela (ou fechar o diálogo) retoma.
    [Fact]
    public void CaixaDoAtalho_FocoSuspende_FecharRetoma() => Sta(() =>
    {
        var chamadas = new List<string>();
        var (d, _) = Criar("Claro", suspender: () => chamadas.Add("suspender"), retomar: () => chamadas.Add("retomar"));
        var caixa = (TextBox)d.FindName("AtalhoTextBox");
        // O evento roteado de verdade (prova a ligação no XAML) sem depender do foco do Windows na sessão de teste.
        caixa.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, null, caixa) { RoutedEvent = Keyboard.GotKeyboardFocusEvent });
        Escoar();
        Assert.Equal(["suspender"], chamadas);
        d.Close();
        Escoar();
        Assert.Equal(["suspender", "retomar"], chamadas);
    });

    [Fact]
    public void CaixaDoAtalho_TeclaSemModificador_MostraOAvisoPtBr() => Sta(() =>
    {
        var (d, vm) = Criar("Claro");
        try
        {
            var caixa = (TextBox)d.FindName("AtalhoTextBox");
            var fonte = PresentationSource.FromVisual(caixa)!;
            caixa.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, fonte, 0, Key.S) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Escoar();
            Assert.Equal(AtalhoTeclado.Padrao, vm.Digitalizacao.Atalho);
            var aviso = (TextBlock)d.FindName("AvisoAtalhoText");
            Assert.True(aviso.IsVisible);
            Assert.Equal(AtalhoTeclado.ErroSemModificador, aviso.Text);
            ((ScrollViewer)d.FindName("RolagemDigitalizacao")).ScrollToEnd();
            Escoar();
            Salvar(d, "configuracoes-digitalizacao-atalho-recusado-claro");
        }
        finally { d.Close(); }
    });

    // ---------------------------------------------------------------- utilitários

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
