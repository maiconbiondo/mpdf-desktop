using System.Security.Cryptography;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

/// v2.21.0 (Qualidade da imagem): com as opções no PADRÃO, a página sai byte a byte igual à da v2.20.0. Os hashes foram
/// tirados do código da v2.20.0 (antes das opções novas) sobre a mesma folha SINTÉTICA determinística.
public class QualidadePadraoIdenticaTests(Xunit.Abstractions.ITestOutputHelper saida)
{
    private static PaginaCapturada FotoA4(bool cor)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: cor);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    private static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b))[..16];

    /// As opções que reproduzem a v2.20.0, POR EXTENSO (o padrão do produto mudou depois da v2.21.0 para Alta / Suave /
    /// Suave): quem escolher Original / Normal / Normal / Nenhuma continua recebendo os mesmos bytes de antes.
    private static readonly QualidadeDaImagem ComoNaV2_20 =
        new(Resolucao: 0, Realce: RealceDaFolha.Normal, Nitidez: NitidezDaFolha.Nenhuma, Compressao: CompressaoDaPagina.Normal);

    [Fact]
    public void ComoNaV2_20_NaoEOPadraoDoProduto() => Assert.NotEqual(QualidadeDaImagem.Padrao, ComoNaV2_20);

    [Theory]
    [InlineData(ModoDeCor.TonsDeCinza, false, "8F1D05158E5CF2A3", "E30684A66DA82089")]
    [InlineData(ModoDeCor.Colorido, true, "90259561D748836D", "0CC5EE65402D129E")]
    [InlineData(ModoDeCor.PretoEBranco, false, "C2989EA4891A48A8", "DE316AD16DD162AD")]
    public void OpcoesPadrao_SaemIguaisAV2_20(ModoDeCor modo, bool cor, string pixels, string pagina)
    {
        var opcoes = ComoNaV2_20.Aplicar(new OpcoesDaFolha(modo));
        var f = ProcessadorDeFolha.Processar(FotoA4(cor), opcoes);
        var c = CodificadorDeDigitalizacao.Codificar(f, opcoes.Compressao);
        saida.WriteLine($"{modo}: pixels {Hash(f.Pixels)} página {Hash(c.Imagem)} ({f.Largura}x{f.Altura}, {f.Dpi:0.###} dpi)");
        Assert.Equal(pixels, Hash(f.Pixels));
        Assert.Equal(pagina, Hash(c.Imagem));
    }

    /// Página do scanner (PNG colorido sintético, 200 dpi).
    private static PaginaCapturada DoScanner()
    {
        const int w = 800, h = 1000;
        int stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 3;
                bool texto = (y / 8) % 4 == 0 && (x / 5) % 3 != 0;
                byte v = texto ? (byte)20 : (byte)(235 + (x * 7 + y * 3) % 17);
                px[i] = v; px[i + 1] = v; px[i + 2] = x < w / 4 && y < h / 4 ? (byte)220 : v;
            }
        var src = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 200, 200, System.Windows.Media.PixelFormats.Bgr24, null, px, stride);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
        using var ms = new System.IO.MemoryStream();
        enc.Save(ms);
        return new PaginaCapturada(ms.ToArray(), FormatoDaImagem.Png, 200, 200, w, h, TipoDeFonte.Scanner);
    }

    [Theory]
    [InlineData(ModoDeCor.TonsDeCinza, "D31831CC1D0ADEF7")]
    [InlineData(ModoDeCor.Colorido, "4B8FEC31FAA9E8E5")]
    [InlineData(ModoDeCor.PretoEBranco, "166BBB997A356906")]
    public void Scanner_OpcoesPadrao_SaemIguaisAV2_20(ModoDeCor modo, string pagina)
    {
        var c = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(DoScanner(), ComoNaV2_20.Aplicar(new OpcoesDaFolha(modo))));
        saida.WriteLine($"scanner {modo}: página {Hash(c.Imagem)} ({c.Escolha})");
        Assert.Equal(pagina, Hash(c.Imagem));
    }
}
