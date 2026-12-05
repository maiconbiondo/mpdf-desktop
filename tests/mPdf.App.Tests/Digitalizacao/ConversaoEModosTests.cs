using System.Runtime.InteropServices.WindowsRuntime;
using mPdf.App.Services.Digitalizacao;
using Windows.Graphics.Imaging;

namespace mPdf.App.Tests.Digitalizacao;

public class Nv12ParaBgraTests
{
    /// NV12 sintético: plano Y w×h, depois UV entrelaçado (w/2 × h/2 pares). Croma constante por imagem.
    private static byte[] Nv12Constante(int w, int h, byte y, byte u, byte v, int strideY = 0)
    {
        int s = strideY == 0 ? w : strideY;
        var buf = new byte[s * h + s * h / 2];
        for (int r = 0; r < h; r++) for (int c = 0; c < w; c++) buf[r * s + c] = y;
        for (int r = 0; r < h / 2; r++)
            for (int c = 0; c < w / 2; c++) { buf[s * h + r * s + 2 * c] = u; buf[s * h + r * s + 2 * c + 1] = v; }
        return buf;
    }

    [Theory]
    // (Y,U,V) -> BGR esperado (BT.601 faixa limitada — o mesmo que SoftwareBitmap.Convert produz, medido)
    [InlineData(16, 128, 128, 0, 0, 0)]
    [InlineData(235, 128, 128, 255, 255, 255)]
    [InlineData(128, 128, 128, 130, 130, 130)]
    [InlineData(81, 90, 240, 0, 0, 254)]   // vermelho
    [InlineData(145, 54, 34, 1, 255, 0)]   // verde
    [InlineData(41, 240, 110, 255, 0, 0)]  // azul
    [InlineData(200, 60, 200, 77, 182, 255)]
    public void CorConstante_BateComBt601(byte y, byte u, byte v, int b, int g, int r)
    {
        const int w = 4, h = 4;
        var dst = new byte[w * h * 4];
        Nv12ParaBgra.Converter(Nv12Constante(w, h, y, u, v), w, h, w, dst);
        for (int i = 0; i < w * h; i++)
        {
            Assert.InRange(dst[i * 4 + 0], b - 1, b + 1);
            Assert.InRange(dst[i * 4 + 1], g - 1, g + 1);
            Assert.InRange(dst[i * 4 + 2], r - 1, r + 1);
            Assert.Equal(255, dst[i * 4 + 3]);
        }
    }

    [Fact]
    public void CromaPorBloco2x2_CadaQuadranteRecebeOSeuPar()
    {
        // 4×2: dois blocos 2×2 — esquerdo cinza neutro, direito vermelho. Sem interpolação: borda nítida.
        const int w = 4, h = 2;
        var buf = new byte[w * h * 3 / 2];
        for (int i = 0; i < w * h; i++) buf[i] = (i % w) < 2 ? (byte)128 : (byte)81;
        buf[8] = 128; buf[9] = 128; buf[10] = 90; buf[11] = 240;
        var dst = new byte[w * h * 4];
        Nv12ParaBgra.Converter(buf, w, h, w, dst);
        foreach (int px in new[] { 0, 1, 4, 5 }) Assert.Equal(130, dst[px * 4 + 2]);
        foreach (int px in new[] { 2, 3, 6, 7 }) { Assert.InRange(dst[px * 4 + 2], 253, 255); Assert.InRange(dst[px * 4 + 1], 0, 1); }
    }

    [Fact]
    public void StrideMaiorQueALargura_IgnoraOPreenchimento()
    {
        const int w = 4, h = 4, stride = 16;
        var buf = Nv12Constante(w, h, 235, 128, 128, stride);
        // lixo no preenchimento de cada linha não pode vazar
        for (int r = 0; r < h + h / 2; r++) for (int c = w; c < stride; c++) buf[r * stride + c] = 7;
        var dst = new byte[w * h * 4];
        Nv12ParaBgra.Converter(buf, w, h, stride, dst);
        Assert.All(dst, x => Assert.Equal(255, x));
    }

    [Fact]
    public void ImagemGrande_ParaleloDaOMesmoResultadoQueSequencial()
    {
        const int w = 640, h = 480;
        var rnd = new Random(42);
        var buf = new byte[w * h * 3 / 2];
        rnd.NextBytes(buf);
        var a = new byte[w * h * 4];
        var b = new byte[w * h * 4];
        Nv12ParaBgra.Converter(buf, w, h, w, a);
        Nv12ParaBgra.ConverterSequencial(buf, w, h, w, b);
        Assert.Equal(a, b);
    }

    [Fact]
    public void ConfereContraOWindows_SoftwareBitmapConvert()
    {
        // Oráculo: a conversão do próprio Windows (sem câmera — SoftwareBitmap sintético). Croma constante para
        // não depender da interpolação de croma do Windows (a nossa é por bloco, sem interpolar).
        const int w = 16, h = 8;
        foreach (var (y, u, v) in new (byte, byte, byte)[] { (128, 128, 128), (81, 90, 240), (145, 54, 34), (41, 240, 110), (170, 100, 160) })
        {
            var nv12 = Nv12Constante(w, h, y, u, v);
            using var sb = new SoftwareBitmap(BitmapPixelFormat.Nv12, w, h);
            sb.CopyFromBuffer(nv12.AsBuffer());
            using var bgra = SoftwareBitmap.Convert(sb, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var esperado = new byte[w * h * 4];
            bgra.CopyToBuffer(esperado.AsBuffer());
            var nosso = new byte[w * h * 4];
            Nv12ParaBgra.Converter(nv12, w, h, w, nosso);
            for (int i = 0; i < esperado.Length; i++) Assert.InRange(nosso[i] - esperado[i], -2, 2);
        }
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    [InlineData(0, 2)]
    public void DimensaoImparOuZero_Recusa(int w, int h) =>
        Assert.Throws<ArgumentException>(() => Nv12ParaBgra.Converter(new byte[64], w, h, Math.Max(w, 1), new byte[256]));

    [Fact]
    public void BufferCurto_Recusa()
    {
        Assert.Throws<ArgumentException>(() => Nv12ParaBgra.Converter(new byte[10], 4, 4, 4, new byte[64]));
        Assert.Throws<ArgumentException>(() => Nv12ParaBgra.Converter(new byte[24], 4, 4, 4, new byte[10]));
    }
}

public class EscolhaDeModoDeVideoTests
{
    // Modos reais do Logitech C925e (spike A §8.1) — resumidos.
    private static readonly ModoDeVideo[] C925e =
    [
        new(2304, 1536, 2, "YUY2"),
        new(1920, 1080, 30, "MJPG"), new(1920, 1080, 30, "NV12"), new(1920, 1080, 5, "YUY2"),
        new(1280, 720, 60, "MJPG"), new(1280, 720, 60, "NV12"), new(1280, 720, 10, "YUY2"),
        new(640, 480, 30, "YUY2"), new(640, 480, 30, "MJPG"),
    ];

    [Fact]
    public void Previa_MaiorAte1080pComFpsFluido_PreferindoComprimido()
    {
        var p = EscolhaDeModoDeVideo.Previa(C925e);
        Assert.Equal((1920, 1080), (p.Largura, p.Altura));
        Assert.NotEqual("YUY2", p.Subtipo);
    }

    [Fact]
    public void Foto_MaiorArea()
    {
        var f = EscolhaDeModoDeVideo.Foto(C925e);
        Assert.Equal((2304, 1536), (f.Largura, f.Altura));
    }

    [Fact]
    public void Foto_EmpateDeArea_MaisFpsDepoisComprimido()
    {
        var f = EscolhaDeModoDeVideo.Foto([new(4000, 3000, 5, "YUY2"), new(4000, 3000, 10, "MJPG"), new(4000, 3000, 10, "NV12")]);
        Assert.Equal(10, f.Fps);
        Assert.Equal("MJPG", f.Subtipo);
    }

    [Fact]
    public void CameraDeDocumento13MP_PreviaNaoUsaAResolucaoMaxima()
    {
        // Câmera em haste típica: 13 MP só em MJPG a 10 fps; prévia fica em 1080p.
        ModoDeVideo[] modos = [new(4208, 3120, 10, "MJPG"), new(1920, 1080, 30, "MJPG"), new(1280, 720, 30, "MJPG")];
        Assert.Equal(1920, EscolhaDeModoDeVideo.Previa(modos).Largura);
        Assert.Equal(4208, EscolhaDeModoDeVideo.Foto(modos).Largura);
    }

    [Fact]
    public void SemModoFluido_PreviaCaiNoMaisRapido()
    {
        ModoDeVideo[] modos = [new(2592, 1944, 5, "MJPG"), new(1600, 1200, 15, "MJPG")];
        Assert.Equal(1600, EscolhaDeModoDeVideo.Previa(modos).Largura);
    }

    [Fact]
    public void ListaVazia_LancaFormatoNaoSuportado()
    {
        var ex = Assert.Throws<DigitalizacaoException>(() => EscolhaDeModoDeVideo.Previa([]));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, ex.Tipo);
        Assert.Throws<DigitalizacaoException>(() => EscolhaDeModoDeVideo.Foto([]));
    }

    [Fact]
    public void Capacidades_ResolucoesDistintas_MaiorPrimeiro()
    {
        var cap = new CapacidadesDaCamera(C925e, C925e[1], C925e[0]);
        Assert.Equal([(2304, 1536), (1920, 1080), (1280, 720), (640, 480)], cap.Resolucoes);
    }
}

public class ResolucoesDoScannerTests
{
    [Fact]
    public void FiltraAsPadraoPelaFaixaDoAparelho() =>
        Assert.Equal([150, 200, 300], ResolucoesDoScanner.Oferecidas(75, 300));

    [Fact]
    public void FaixaAmpla_TodasAsPadrao() =>
        Assert.Equal([150, 200, 300, 600], ResolucoesDoScanner.Oferecidas(50, 1200));

    [Fact]
    public void FaixaSemNenhumaPadrao_OfereceOMaximo() =>
        Assert.Equal([100], ResolucoesDoScanner.Oferecidas(50, 100));

    [Fact]
    public void FaixaInvalida_ListaVazia() =>
        Assert.Empty(ResolucoesDoScanner.Oferecidas(0, 0));
}

public class FormatoDoScannerTests
{
    [Fact]
    public void PrefereSemPerdas()
    {
        Assert.Equal(Windows.Devices.Scanners.ImageScannerFormat.Png, ScannerWinRt.EscolherFormato(_ => true));
        Assert.Equal(Windows.Devices.Scanners.ImageScannerFormat.DeviceIndependentBitmap,
            ScannerWinRt.EscolherFormato(f => f != Windows.Devices.Scanners.ImageScannerFormat.Png));
    }

    [Fact]
    public void SoJpeg_UsaJpeg() =>
        Assert.Equal(Windows.Devices.Scanners.ImageScannerFormat.Jpeg,
            ScannerWinRt.EscolherFormato(f => f == Windows.Devices.Scanners.ImageScannerFormat.Jpeg));

    [Fact]
    public void ConsultaQueLanca_Pula_ENenhum_DevolveNulo()
    {
        Assert.Null(ScannerWinRt.EscolherFormato(_ => false));
        Assert.Equal(Windows.Devices.Scanners.ImageScannerFormat.Tiff,
            ScannerWinRt.EscolherFormato(f => f == Windows.Devices.Scanners.ImageScannerFormat.Tiff ? true : throw new System.Runtime.InteropServices.COMException("x")));
    }

    [Fact]
    public void OrigemNaoSuportada_TemMensagemPtBr()
    {
        var e = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.OrigemNaoSuportada, TipoDeFonte.Scanner);
        Assert.Contains("origem", e.Message);
    }
}
