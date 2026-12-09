using System.IO;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// App.xaml.cs não roda headless (ver AppStartupUpdateRoutingTests). Varredura estrutural: `--navegadores=...` é o
/// PRIMEIRO roteamento do OnStartup — sai antes do /update, da impressão, da instância única, da janela e da bandeja —
/// e encerra com o código do comando. Os serviços reais do Windows (e o convite) só nascem no lançamento normal.
public class AppStartupNavegadoresRoutingTests
{
    private static string Src() => File.ReadAllText(Path.Combine(LeitorPadraoPdfTests.Raiz(), "src", "mPdf.App", "App.xaml.cs"));

    private static int Indice(string src, string trecho)
    {
        int i = src.IndexOf(trecho, StringComparison.Ordinal);
        Assert.True(i >= 0, $"trecho não encontrado: {trecho}");
        return i;
    }

    [Fact]
    public void RoteiaNavegadores_AntesDeTudo()
    {
        var src = Src();
        int iNav = Indice(src, "LinhaDeComandoNavegadores.Ler(e.Args)");
        Assert.True(iNav < Indice(src, "SilentUpdateRunner"), "antes do /update");
        Assert.True(iNav < Indice(src, "ImpressaoContextoService.Parse"), "antes da impressão");
        Assert.True(iNav < Indice(src, "ArgumentosDeInicio.Ler"), "antes da bandeja/toast");
        Assert.True(iNav < Indice(src, "new SingleInstanceService"), "antes da instância única");
        Assert.True(iNav < Indice(src, "new MainWindow()"), "antes da janela");
        Assert.True(iNav < Indice(src, "new DigitalizacaoRapidaNoApp"), "antes da bandeja");
    }

    [Fact] // executa com o registro REAL e sai com o código do comando, sem cair no resto do OnStartup
    public void ExecutaEEncerraComOCodigo()
    {
        var src = Src();
        int iNav = Indice(src, "LinhaDeComandoNavegadores.Ler(e.Args)");
        int iFim = Indice(src, "SilentUpdateRunner");
        var bloco = src[iNav..iFim];
        Assert.Contains("new RegistroDaMaquinaWindows()", bloco);
        Assert.Contains("LinhaDeComandoNavegadores.Executar(", bloco);
        Assert.Contains("Shutdown(", bloco);
        Assert.Contains("return;", bloco);
        Assert.Contains("ConsoleStatus.EscreverErro", bloco);
    }

    [Fact] // serviços reais e convite só depois da instância única (lançamento normal com janela)
    public void ServicosReaisEConvite_SoNoLancamentoNormal()
    {
        var src = Src();
        int iSingle = Indice(src, "new SingleInstanceService");
        Assert.True(Indice(src, "ServicosDeNavegadores.Atual = ServicosDeNavegadores.DoWindows()") > iSingle);
        int iConvite = Indice(src, "new ViewModels.ConviteLeitorPadraoViewModel(");
        Assert.True(iConvite > iSingle);
        // o convite depende da janela não ter nascido escondida (bandeja)
        Assert.True(iConvite > Indice(src, "bool escondida ="));
    }

    [Fact] // revisão (M10): o Shutdown com o código fica DENTRO do if do comando e antes de base.OnStartup
    public void ShutdownDentroDoIf_AntesDoBaseOnStartup()
    {
        var src = Src();
        int iIf = Indice(src, "if (cmdNavegadores != ComandoNavegadores.Nenhum)");
        int iAbre = src.IndexOf('{', iIf);
        // fecha do bloco do if: conta chaves a partir da abertura
        int prof = 0, iFecha = -1;
        for (int i = iAbre; i < src.Length; i++)
        {
            if (src[i] == '{') prof++;
            else if (src[i] == '}' && --prof == 0) { iFecha = i; break; }
        }
        var corpo = src[iAbre..iFecha];
        int iShutdown = corpo.IndexOf("Shutdown(r.Codigo);", StringComparison.Ordinal);
        Assert.True(iShutdown >= 0, "Shutdown(r.Codigo) fora do bloco do comando");
        Assert.True(corpo.IndexOf("return;", iShutdown, StringComparison.Ordinal) > iShutdown, "falta o return depois do Shutdown");
        Assert.True(iFecha < Indice(src, "base.OnStartup(e);"));
        Assert.DoesNotContain("//            Shutdown(r.Codigo)", corpo);
    }

    [Fact] // revisão (I4/M8): convite avaliado quando a janela fica visível (inclusive a da bandeja), nunca na automação
    public void Convite_AoMostrarAJanela_ForaDaAutomacao()
    {
        var src = Src();
        int iConvite = Indice(src, "new ViewModels.ConviteLeitorPadraoViewModel(");
        int iGuarda = Indice(src, "ConviteLeitorPadraoViewModel.PermitidoNesteProcesso(Environment.GetEnvironmentVariable)");
        Assert.True(iGuarda < iConvite);
        Assert.True(Indice(src, "convite.AoMostrarJanela") > iConvite);
        Assert.True(Indice(src, "janela.IsVisibleChanged +=") > iConvite);
        // não depende mais de a janela nascer visível
        var trecho = src[iGuarda..iConvite];
        Assert.DoesNotContain("escondida", trecho);
    }

    [Fact] // revisão (M4): só o erro da CLI vai para o erros.log
    public void CrashLog_SoNoErro()
    {
        var src = Src();
        Assert.Contains("if (r.Erro) { try { CrashLog.Append(new Exception(\"[navegadores-cli] \"", src);
    }
}
