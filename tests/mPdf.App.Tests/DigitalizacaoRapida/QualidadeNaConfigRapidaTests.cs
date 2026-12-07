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

    /// Padrão novo (pós-v2.21.0, a combinação aprovada no uso real): Original, Compressão Alta, Realce Suave, Nitidez
    /// Suave. Config sem os campos (null) = o padrão novo — inclusive um config antigo, de propósito.
    [Fact]
    public void Padroes_OriginalAltaSuaveSuave_EGravamNulo()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida());
        Assert.Equal(QualidadeDaImagem.Padrao, c.Qualidade);
        Assert.Equal(0, c.Qualidade.Resolucao);
        Assert.Equal(RealceDaFolha.Suave, c.Qualidade.Realce);
        Assert.Equal(NitidezDaFolha.Suave, c.Qualidade.Nitidez);
        Assert.Equal(CompressaoDaPagina.Alta, c.Qualidade.Compressao);
        Assert.Equal(new OpcoesDigitalizacaoRapida(), c.ParaOpcoes());
        // ParaMontar com os padrões leva o padrão novo à folha (a bandeja e o Lote tratam assim).
        var cap = new PaginaCapturada([1], FormatoDaImagem.Jpeg, 0, 0, 1, 1, TipoDeFonte.Camera);
        Assert.Equal(new OpcoesDaFolha(ModoDeCor.TonsDeCinza, 0, null, null, 0, RealceDaFolha.Suave, NitidezDaFolha.Suave,
            CompressaoDaPagina.Alta), c.ParaMontar(cap).Opcoes);
    }

    /// Quem escolheu de propósito os valores da v2.20.0 (Normal / Nenhuma / Normal) continua com eles: são gravados
    /// por extenso e voltam iguais.
    [Fact]
    public void EscolhaExplicitaDosValoresAntigos_EGravada_ESobreviveAIdaEVolta()
    {
        var antiga = new QualidadeDaImagem(0, RealceDaFolha.Normal, NitidezDaFolha.Nenhuma, CompressaoDaPagina.Normal);
        Assert.NotEqual(QualidadeDaImagem.Padrao, antiga);
        Assert.Equal(((int?)null, "Normal", "Nenhuma", "Normal"), antiga.ParaTexto());
        var c = ConfigRapida.Padrao with { Qualidade = antiga };
        new AppConfig(_dir).DigitalizacaoRapida = c.ParaOpcoes();
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Equal(((int?)null, "Normal", "Nenhuma", "Normal"), (o.Resolucao, o.Realce, o.Nitidez, o.Compressao));
        Assert.Equal(antiga, ConfigRapida.De(o).Qualidade);

        new AppConfig(_dir).DigitalizacaoManual = new OpcoesDigitalizacaoManual(Resolucao: null, Realce: "Normal", Nitidez: "Nenhuma", Compressao: "Normal");
        var m = new AppConfig(_dir).DigitalizacaoManual;
        Assert.Equal(antiga, QualidadeDaImagem.De(m.Resolucao, m.Realce, m.Nitidez, m.Compressao));
    }

    [Theory]
    [InlineData(200, "Nenhum", "Suave", "Economica")]
    [InlineData(300, "Suave", "Forte", "Alta")]
    [InlineData(400, "Forte", "Nenhuma", "SemPerdas")]
    [InlineData(600, "Normal", "Suave", "Normal")]
    [InlineData(0, "Normal", "Nenhuma", "Normal")]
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
        Assert.Equal(QualidadeDaImagem.Padrao.Aplicar(new OpcoesDaFolha(ModoDeCor.TonsDeCinza, 0, null, null)), c.ParaMontar(FolhaSinteticaMinima()).Opcoes);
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
        var q = QualidadeDaImagem.De(300, "forte", "Forte", "SemPerdas");
        Assert.Equal(new QualidadeDaImagem(300, RealceDaFolha.Forte, NitidezDaFolha.Forte, CompressaoDaPagina.SemPerdas), q);
        Assert.Equal((300, "Forte", "Forte", "SemPerdas"), q.ParaTexto());
        // Campo a campo: o valor do padrão grava null, qualquer outro por extenso.
        Assert.Equal(((int?)null, (string?)null, "Forte", (string?)null), (QualidadeDaImagem.Padrao with { Nitidez = NitidezDaFolha.Forte }).ParaTexto());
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
        Assert.Contains(OpcoesDeQualidade.Realces, o => o.Valor == QualidadeDaImagem.Padrao.Realce);
        Assert.Contains(OpcoesDeQualidade.Nitidezes, o => o.Valor == QualidadeDaImagem.Padrao.Nitidez);
        Assert.Contains(OpcoesDeQualidade.Compressoes, o => o.Valor == QualidadeDaImagem.Padrao.Compressao);
        Assert.Contains(OpcoesDeQualidade.Realces, o => o.Valor == RealceDaFolha.Normal); // a escolha antiga continua na lista
        Assert.Contains(OpcoesDeQualidade.Nitidezes, o => o.Valor == NitidezDaFolha.Nenhuma);
        Assert.Contains(OpcoesDeQualidade.Compressoes, o => o.Valor == CompressaoDaPagina.Normal);
        Assert.Equal(4, OpcoesDeQualidade.Realces.Count);
        Assert.Equal(3, OpcoesDeQualidade.Nitidezes.Count);
        Assert.Equal(4, OpcoesDeQualidade.Compressoes.Count);
        Assert.StartsWith("Original", OpcoesDeQualidade.Resolucoes[0].Rotulo);
    }
}
