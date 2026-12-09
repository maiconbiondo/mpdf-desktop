using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using mPdf.App.Services;
using mPdf.App.Services.Navegadores;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

file sealed class SemAtualizacao : IUpdateSource
{
    public Task<LatestRelease?> GetLatestAsync(CancellationToken ct) => Task.FromResult<LatestRelease?>(null);
}

/// A seção "Navegadores e leitor padrão" dentro das Configurações: VM ligado no diálogo, botão antigo do leitor padrão
/// roteado para a tela certa, e a renderização real (STA) mostrando a situação lida dos serviços falsos.
public class SecaoNavegadoresTests
{
    private static ConfiguracoesViewModel Configuracoes(NavegadoresViewModel? nav = null) => new(
        confirmCloseAllDocuments: () => true,
        startInstaller: _ => { },
        shutdown: () => { },
        createSource: () => new SemAtualizacao(),
        logCrash: _ => { },
        config: new mPdf.Documents.AppConfig(Path.Combine(Path.GetTempPath(), $"mpdf-secnav-{Guid.NewGuid():N}")),
        navegadores: nav);

    [Fact] // sem os serviços do App (testes/sondas) a seção é inerte: nada real é lido nem alterado
    public void SemServicosDoApp_SecaoInerte()
    {
        Assert.Null(ServicosDeNavegadores.Atual);
        var vm = Configuracoes();
        Assert.False(vm.Navegadores.NavegadoresLigados);
        Assert.False(vm.Navegadores.LeitorPadraoEhMpdf);
    }

    [Fact] // o botão "Tornar o mPDF o leitor padrão" (comando antigo) abre a tela do Windows pelo VM novo
    public void DefinirLeitorPadrao_AbreATelaCerta()
    {
        var f = new ServicosFalsos();
        var vm = Configuracoes(new NavegadoresViewModel(f.Criar(), _ => { }));
        vm.DefinirLeitorPadraoCommand.Execute(null);
        Assert.Equal(["ms-settings:defaultapps?registeredAppMachine=mPDF"], f.UrisAbertas);
    }

    [Fact]
    public void Dialogo_MostraASituacaoEAChave()
    {
        RunSta(() =>
        {
            var f = new ServicosFalsos { Leitor = SituacaoLeitorPadrao.Mpdf };
            f.Registro.Definir(@"SOFTWARE\Policies\Google\Chrome", "AlwaysOpenPdfExternally", 0);
            new GravadorDePoliticas(f.Registro).Ligar();
            var nav = new NavegadoresViewModel(f.Criar(), _ => { });
            var dialog = new ConfiguracoesDialog(Configuracoes(nav));
            try
            {
                dialog.Show();
                dialog.UpdateLayout();

                var situacao = (TextBlock)dialog.FindName("SituacaoLeitorPadraoText")!;
                Assert.Equal("O mPDF é o leitor padrão de PDF: Sim", situacao.Text);
                var chave = (CheckBox)dialog.FindName("NavegadoresCheckBox")!;
                Assert.True(chave.IsChecked);
                Assert.True(chave.IsEnabled);
                Assert.Equal("PDFs clicados no navegador abrem no mPDF", System.Windows.Automation.AutomationProperties.GetName(chave));
                var aviso = (TextBlock)dialog.FindName("AvisoBloqueioText")!;
                Assert.Equal(Visibility.Visible, aviso.Visibility);
                Assert.Contains("Chrome", aviso.Text);
                var mensagem = (TextBlock)dialog.FindName("MensagemNavegadoresText")!;
                Assert.Equal(Visibility.Collapsed, mensagem.Visibility);
                Assert.Empty(f.Elevados); // abrir o diálogo nunca pede UAC
                var naoRegistrado = (TextBlock)dialog.FindName("AvisoNaoRegistradoText")!;
                Assert.Equal(Visibility.Collapsed, naoRegistrado.Visibility);
                // revisão (I1): o hwnd do diálogo é o dono do prompt do UAC
                Assert.NotEqual(IntPtr.Zero, nav.JanelaDona());
                Assert.Equal(new System.Windows.Interop.WindowInteropHelper(dialog).Handle, nav.JanelaDona());
            }
            finally { dialog.Close(); }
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "thread STA não terminou dentro de 15s");
        if (threadEx is not null) ExceptionDispatchInfo.Capture(threadEx).Throw();
    }
}
