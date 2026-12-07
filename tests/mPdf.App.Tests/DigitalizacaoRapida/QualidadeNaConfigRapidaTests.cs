using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// v2.21.0 (Qualidade da imagem): resolução final, realce, nitidez e compressão na config tipada da Digitalização
/// rápida (padrões, ida e volta, valores inválidos) e no texto de tamanho estimado.
public sealed class QualidadeNaConfigRapidaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-qualidade-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Padroes_SaoOsDaV2_20_EGravamNulo()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida());
        Assert.Equal(QualidadeDaImagem.Padrao, c.Qualidade);
        Assert.Equal(0, c.Qualidade.Resolucao);
        Assert.Equal(RealceDaFolha.Normal, c.Qualidade.Realce);
        Assert.Equal(NitidezDaFolha.Nenhuma, c.Qualidade.Nitidez);
        Assert.Equal(CompressaoDaPagina.Normal, c.Qualidade.Compressao);
        Assert.Equal(new OpcoesDigitalizacaoRapida(), c.ParaOpcoes());
        // ParaMontar com os padrões = a mesma OpcoesDaFolha de antes
        var cap = new PaginaCapturada([1], FormatoDaImagem.Jpeg, 0, 0, 1, 1, TipoDeFonte.Camera);
        Assert.Equal(new OpcoesDaFolha(ModoDeCor.TonsDeCinza, 0, null, null), c.ParaMontar(cap).Opcoes);
    }

    [Theory]
    [InlineData(200, "Nenhum", "Suave", "Economica")]
    [InlineData(300, "Suave", "Forte", "Alta")]
    [InlineData(400, "Forte", "Nenhuma", "SemPerdas")]
    [InlineData(600, "Normal", "Suave", "Normal")]
    public void IdaEVolta_PeloAppConfig_CadaCampo(int resolucao, string realce, string nitidez, string compressao)
    {
        var q = new QualidadeDaImagem(resolucao, Enum.Parse<RealceDaFolha>(realce), Enum.Parse<NitidezDaFolha>(nitidez),
            Enum.Parse<CompressaoDaPagina>(compressao));
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida(Pasta: @"D:\Scans")) with { Qualidade = q };
        new AppConfig(_dir).DigitalizacaoRapida = c.ParaOpcoes();
        var lido = ConfigRapida.De(new AppConfig(_dir).DigitalizacaoRapida);
        Assert.Equal(c, lido);
        Assert.Equal(@"D:\Scans", lido.Pasta);
        var cap = new PaginaCapturada([1], FormatoDaImagem.Jpeg, 0, 0, 1, 1, TipoDeFonte.Camera);
        var o = lido.ParaMontar(cap).Opcoes;
        Assert.Equal((resolucao, q.Realce, q.Nitidez, q.Compressao), (o.Resolucao, o.Realce, o.Nitidez, o.Compressao));
    }

    /// Revisão M9: `Qualidade` nula (um `with { Qualidade = null! }` ou uma desserialização futura) vira o padrão — nem
    /// `ParaMontar` nem o formulário lançam NullReferenceException.
    [Fact]
    public void QualidadeNula_ViraOPadrao()
    {
        var c = ConfigRapida.Padrao with { Qualidade = null! };
        Assert.Equal(QualidadeDaImagem.Padrao, c.Qualidade);
        Assert.Equal(new OpcoesDaFolha(ModoDeCor.TonsDeCinza, 0, null, null), c.ParaMontar(FolhaSinteticaMinima()).Opcoes);
    }

    private static PaginaCapturada FolhaSinteticaMinima() =>
        new([1, 2, 3], FormatoDaImagem.Png, 200, 200, 4, 4, TipoDeFonte.Camera);

    [Fact]
    public void ValoresInvalidos_CaemNoPadrao_SemLancar_EAPastaNaoMuda()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida(Pasta: @"E:\Notas", Resolucao: 250, Realce: "Neon",
            Nitidez: "7", Compressao: "Zip"));
        Assert.Equal(QualidadeDaImagem.Padrao, c.Qualidade);
        Assert.Equal(@"E:\Notas", c.Pasta);
        Assert.Equal(QualidadeDaImagem.Padrao, ConfigRapida.De(new OpcoesDigitalizacaoRapida(Resolucao: -1)).Qualidade);
        Assert.Equal(QualidadeDaImagem.Padrao, ConfigRapida.De(new OpcoesDigitalizacaoRapida(Resolucao: 0)).Qualidade);
    }

    [Fact]
    public void Manual_DeEParaTexto()
    {
        var q = QualidadeDaImagem.De(300, "suave", "Forte", "SemPerdas");
        Assert.Equal(new QualidadeDaImagem(300, RealceDaFolha.Suave, NitidezDaFolha.Forte, CompressaoDaPagina.SemPerdas), q);
        Assert.Equal((300, "Suave", "Forte", "SemPerdas"), q.ParaTexto());
        Assert.Equal(((int?)null, (string?)null, (string?)null, (string?)null), QualidadeDaImagem.Padrao.ParaTexto());
        Assert.Equal(QualidadeDaImagem.Padrao, QualidadeDaImagem.De(null, null, null, null));
    }

    [Theory]
    [InlineData(0, "≈ 0 KB")]
    [InlineData(100, "≈ 1 KB")]
    [InlineData(900, "≈ 1 KB")]
    [InlineData(460_800, "≈ 450 KB")]
    [InlineData(1_258_291, "≈ 1,2 MB")]
    [InlineData(12_582_912, "≈ 12 MB")]
    public void TextoDoTamanho_EmPtBr(long bytes, string esperado) =>
        Assert.Equal(esperado, QualidadeDaImagem.TextoDoTamanho(bytes));

    [Fact]
    public void OpcoesDosSeletores_TemRotulosPtBr_EOPadraoEmCadaLista()
    {
        Assert.Equal([0, 200, 300, 400, 600], OpcoesDeQualidade.Resolucoes.Select(o => o.Valor));
        Assert.Contains(OpcoesDeQualidade.Realces, o => o.Valor == RealceDaFolha.Normal);
        Assert.Contains(OpcoesDeQualidade.Nitidezes, o => o.Valor == NitidezDaFolha.Nenhuma);
        Assert.Contains(OpcoesDeQualidade.Compressoes, o => o.Valor == CompressaoDaPagina.Normal);
        Assert.Equal(4, OpcoesDeQualidade.Realces.Count);
        Assert.Equal(3, OpcoesDeQualidade.Nitidezes.Count);
        Assert.Equal(4, OpcoesDeQualidade.Compressoes.Count);
        Assert.StartsWith("Original", OpcoesDeQualidade.Resolucoes[0].Rotulo);
    }
}
