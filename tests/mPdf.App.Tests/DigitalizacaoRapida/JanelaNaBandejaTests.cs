using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Signing;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): fechar a janela com "Iniciar com o Windows" ligado ESCONDE (o mPDF fica no ícone);
/// desligado fecha; "Sair" fecha de verdade. A MainWindow real (XAML compilado) com um MainViewModel de fakes.
public sealed class JanelaNaBandejaTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-janela-bandeja-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class NenhumArquivo : IFileDialogService
    {
        public string? PickPdfToOpen() => null;
        public string? PickPdfToSaveAs(string currentPath) => null;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => null;
    }

    private sealed class Responde(CloseConfirmation resposta) : IConfirmCloseService
    {
        public int Perguntas;
        public CloseConfirmation Confirm(string documentTitle) { Perguntas++; return resposta; }
    }

    private MainViewModel Vm(IConfirmCloseService fechar, string sub) => new(
        new NenhumArquivo(), new RecentFilesStore(Path.Combine(_dir, sub, "recentes")), _ => { },
        new AppConfig(Path.Combine(_dir, sub, "config")), fechar,
        stampGallery: new StampGallery(Path.Combine(_dir, sub, "carimbos")), notifyInfo: _ => { },
        editor: new FakePdfEditor(), listSigningCertificates: () => Array.Empty<SigningCertificateInfo>());

    private static MainWindow Janela(MainViewModel vm) => new(vm)
    {
        WindowState = WindowState.Normal, Width = 900, Height = 600, Left = -10000, Top = -10000, ShowActivated = false,
        WindowStartupLocation = WindowStartupLocation.Manual,
    };

    private string Texto()
    {
        var p = Path.Combine(_dir, $"nota-{Guid.NewGuid():N}.txt");
        File.WriteAllText(p, "olá");
        return p;
    }

    [Fact]
    public async Task DescartarTodosDocumentos_FechaAsAbasSemPerguntar()
    {
        var fechar = new Responde(CloseConfirmation.Cancel);
        var vm = Vm(fechar, "descartar");
        await vm.OpenPath(Texto());
        await vm.OpenPath(Texto());
        Assert.Equal(2, vm.Documents.Count);

        vm.DescartarTodosDocumentos();

        Assert.Empty(vm.Documents);
        Assert.Null(vm.SelectedDocument);
        Assert.Equal(0, fechar.Perguntas);
    }

    [Fact]
    public void ComBandeja_FecharEsconde_SairFechaDeVerdade() => Sta(() =>
    {
        var janela = Janela(Vm(new Responde(CloseConfirmation.Discard), "esconde"));
        bool fechou = false;
        janela.Closed += (_, _) => fechou = true;
        janela.EsconderAoFechar = () => true;
        janela.Show();

        janela.Close();
        Escoar();
        Assert.False(fechou, "a janela fechou em vez de esconder");
        Assert.False(janela.IsVisible);

        janela.Show(); // "Abrir mPDF" do menu do ícone
        Assert.True(janela.IsVisible);

        Assert.True(janela.FecharDeVerdade());
        Assert.True(fechou);
    });

    [Fact]
    public void SemBandeja_FecharFecha() => Sta(() =>
    {
        var janela = Janela(Vm(new Responde(CloseConfirmation.Discard), "fecha"));
        bool fechou = false;
        janela.Closed += (_, _) => fechou = true;
        janela.EsconderAoFechar = () => false;
        janela.Show();
        janela.Close();
        Assert.True(fechou);
    });

    [Fact]
    public void ComBandeja_DocumentoPendenteECancelar_NaoEscondeNemFecha() => Sta(() =>
    {
        var fechar = new Responde(CloseConfirmation.Cancel);
        var vm = Vm(fechar, "cancelar");
        var janela = Janela(vm);
        bool fechou = false;
        janela.Closed += (_, _) => fechou = true;
        janela.EsconderAoFechar = () => true;
        janela.Show();
        Bombear(vm.OpenPath(Texto())); // aba convertida nunca salva: pergunta ao fechar
        Assert.Single(vm.Documents);

        janela.Close();
        Escoar();
        Assert.Equal(1, fechar.Perguntas);
        Assert.True(janela.IsVisible);
        Assert.Single(vm.Documents);

        Assert.False(janela.FecharDeVerdade()); // Sair com Cancelar: continua aberto
        Assert.False(fechou);
        Assert.True(janela.IsVisible);

        vm.DescartarTodosDocumentos();
        Assert.True(janela.FecharDeVerdade());
        Assert.True(fechou);
    });

    [Fact]
    public void ComBandeja_DocumentoPendenteEDescartar_FechaAsAbasEEsconde() => Sta(() =>
    {
        var vm = Vm(new Responde(CloseConfirmation.Discard), "descartar-esconde");
        var janela = Janela(vm);
        janela.EsconderAoFechar = () => true;
        janela.Show();
        Bombear(vm.OpenPath(Texto()));

        janela.Close();
        Escoar();
        Assert.False(janela.IsVisible);
        Assert.Empty(vm.Documents); // escondida sem documento: nada fica preso em memória
        janela.FecharDeVerdade();
    });

    // Revisão final I2/C1: quem já resolveu os documentos (SaidaDoApp) fecha sem perguntar de novo.
    [Fact]
    public void FecharDeVerdade_SemPerguntar_NaoPerguntaDeNovo_EFechaComBandejaLigada() => Sta(() =>
    {
        var fechar = new Responde(CloseConfirmation.Cancel);
        var vm = Vm(fechar, "sem-perguntar");
        var janela = Janela(vm);
        bool fechou = false;
        janela.Closed += (_, _) => fechou = true;
        janela.EsconderAoFechar = () => true;
        janela.Show();
        Bombear(vm.OpenPath(Texto()));
        Assert.True(vm.TemDocumentosPendentes);

        Assert.True(janela.FecharDeVerdade(semPerguntar: true));
        Assert.True(fechou);
        Assert.Equal(0, fechar.Perguntas);
    });

    [Fact]
    public void FecharDeVerdade_Normal_DepoisDeUmSemPerguntarCancelado_VoltaAPerguntar() => Sta(() =>
    {
        var fechar = new Responde(CloseConfirmation.Cancel);
        var vm = Vm(fechar, "volta-perguntar");
        var janela = Janela(vm);
        janela.EsconderAoFechar = () => true;
        janela.Show();
        Bombear(vm.OpenPath(Texto()));
        Assert.False(janela.FecharDeVerdade());
        Assert.Equal(1, fechar.Perguntas);
        vm.DescartarTodosDocumentos();
        Assert.False(vm.TemDocumentosPendentes);
        Assert.True(janela.FecharDeVerdade());
    });

    private sealed class ConfiguracoesCapturadas : IConfiguracoesDialogService
    {
        public ConfiguracoesViewModel? Vm;
        public void ShowConfiguracoesDialog(ConfiguracoesViewModel viewModel) => Vm = viewModel;
    }

    [Fact]
    public void MenuDaBandeja_AbreAsConfiguracoesNaAbaDigitalizacao_EOBotaoDaJanelaNaGeral()
    {
        var dialogo = new ConfiguracoesCapturadas();
        var vm = new MainViewModel(new NenhumArquivo(), new RecentFilesStore(Path.Combine(_dir, "cfg", "recentes")), _ => { },
            new AppConfig(Path.Combine(_dir, "cfg", "config")), new Responde(CloseConfirmation.Discard),
            stampGallery: new StampGallery(Path.Combine(_dir, "cfg", "carimbos")), notifyInfo: _ => { },
            editor: new FakePdfEditor(), listSigningCertificates: () => Array.Empty<SigningCertificateInfo>(),
            configuracoesDialog: dialogo);

        vm.AbrirConfiguracoes(ConfiguracoesViewModel.AbaDigitalizacao);
        Assert.Equal(ConfiguracoesViewModel.AbaDigitalizacao, dialogo.Vm!.AbaSelecionada);

        vm.ConfiguracoesCommand.Execute(null);
        Assert.Equal(ConfiguracoesViewModel.AbaGeral, dialogo.Vm!.AbaSelecionada);
    }

    private static void Escoar() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Bombear(Task t)
    {
        var frame = new DispatcherFrame();
        t.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var prazo = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Send, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        if (!t.IsCompleted) Dispatcher.PushFrame(frame);
        prazo.Stop();
        Assert.True(t.IsCompleted, "a abertura não terminou em 30 s");
        t.GetAwaiter().GetResult();
        Escoar();
    }

    private static void Sta(Action cenario)
    {
        Exception? erro = null;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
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
}
