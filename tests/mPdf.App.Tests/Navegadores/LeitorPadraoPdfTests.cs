using System.IO;
using System.Text.RegularExpressions;
using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

public class LeitorPadraoPdfTests
{
    private sealed class FonteFalsa(string? progId) : IFonteDaAssociacaoPdf
    {
        public string? ProgIdDoPdf() => progId;
    }

    [Theory]
    [InlineData("mPDF.Document", SituacaoLeitorPadrao.Mpdf)]
    [InlineData("mpdf.document", SituacaoLeitorPadrao.Mpdf)]
    [InlineData("MSEdgePDF", SituacaoLeitorPadrao.Outro)]
    [InlineData("AcroExch.Document.DC", SituacaoLeitorPadrao.Outro)]
    [InlineData(null, SituacaoLeitorPadrao.SemAssociacao)]
    [InlineData("", SituacaoLeitorPadrao.SemAssociacao)]
    public void Situacao_ComparaComOProgIdDoMpdf(string? progId, SituacaoLeitorPadrao esperado) =>
        Assert.Equal(esperado, LeitorPadraoPdf.Situacao(new FonteFalsa(progId)));

    [Fact] // a fonte que lança (shell indisponível) não derruba nada: vira "sem associação"
    public void Situacao_FonteQueLanca_SemAssociacao() =>
        Assert.Equal(SituacaoLeitorPadrao.SemAssociacao, LeitorPadraoPdf.Situacao(new FonteQueLanca()));

    private sealed class FonteQueLanca : IFonteDaAssociacaoPdf
    {
        public string? ProgIdDoPdf() => throw new InvalidOperationException("x");
    }

    [Theory] // Windows 11 (build 22000+) cai direto na página do mPDF; Windows 10 abre a lista geral
    [InlineData(22000, "ms-settings:defaultapps?registeredAppMachine=mPDF")]
    [InlineData(26100, "ms-settings:defaultapps?registeredAppMachine=mPDF")]
    [InlineData(19045, "ms-settings:defaultapps")]
    public void UriDaTelaDePadroes_PorBuild(int build, string esperado) =>
        Assert.Equal(esperado, LeitorPadraoPdf.UriDaTelaDePadroes(new Version(10, 0, build)));

    [Fact] // o ProgId e o nome registrado batem com o que o instalador grava (task fileassoc)
    public void ConstantesCasamComOInstalador()
    {
        var iss = File.ReadAllText(Path.Combine(Raiz(), "tools", "installer", "mpdf.iss"));
        Assert.Contains($@"Software\Classes\{LeitorPadraoPdf.ProgIdDoMpdf}""", iss);
        Assert.Matches($@"Subkey: ""Software\\RegisteredApplications""; ValueType: string; ValueName: ""{Regex.Escape(LeitorPadraoPdf.NomeRegistrado)}""", iss);
    }

    internal static string Raiz()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "mPdf.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
