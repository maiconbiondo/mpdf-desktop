using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services;
using mPdf.Editing;
using mPdf.Rendering;
using Xunit;

namespace mPdf.App.Tests;

// Abrir imagens (Task 1, plano 2026-10-17-abrir-imagens-textos): BMP/GIF/TIFF/WEBP/HEIC decodificados no
// App via WIC (BitmapDecoder do WPF) -> 1 PNG por página -> motor REAL `ImagesToPdf`. Fixtures SINTÉTICAS
// geradas aqui pelos encoders do próprio WPF (WEBP: o WIC não tem encoder — bytes embutidos, gerados com
// Pillow, 40x30 metade esquerda vermelha / direita azul). Render pelo PDFium (motor independente do iText).
public class ImagensDecodificadasTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-imgdec-{Guid.NewGuid():N}");
    public ImagensDecodificadasTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly IPdfEditor Motor = PdfEditorFactory.Create();

    private static readonly Color Vermelho = Color.FromRgb(255, 0, 0);
    private static readonly Color Verde = Color.FromRgb(0, 255, 0);
    private static readonly Color Azul = Color.FromRgb(0, 0, 255);

    private const string WebpVermelhoAzul40x30 = "UklGRigAAABXRUJQVlA4TBsAAAAvJ0AHAA8Q87//8x8OhASEB/6v9UCO6H+UMAQA";

    /// Bitmap Bgr24 com metade esquerda `esquerda` e metade direita `direita` (marcador de orientação).
    private static BitmapSource Metades(int w, int h, Color esquerda, Color direita, double dpi = 96)
    {
        int stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = x < w / 2 ? esquerda : direita;
                int i = y * stride + x * 3;
                px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R;
            }
        return BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Bgr24, null, px, stride);
    }

    /// Bitmap Bgr24 com metade de CIMA `cima` e de BAIXO `baixo`.
    private static BitmapSource CimaBaixo(int w, int h, Color cima, Color baixo)
    {
        int stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                var c = y < h / 2 ? cima : baixo;
                int i = y * stride + x * 3;
                px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R;
            }
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, stride);
    }

    private static byte[] Codificar(BitmapEncoder enc, params BitmapFrame[] frames)
    {
        foreach (var f in frames) enc.Frames.Add(f);
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private string Gravar(string nome, byte[] bytes)
    {
        var path = Path.Combine(_dir, nome);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void AssertCor(RenderedPage page, double fx, double fy, Color esperada, int tol = 20)
    {
        int x = Math.Clamp((int)(fx * page.WidthPx), 0, page.WidthPx - 1);
        int y = Math.Clamp((int)(fy * page.HeightPx), 0, page.HeightPx - 1);
        int i = (y * page.WidthPx + x) * 4;
        byte b = page.Bgra[i], g = page.Bgra[i + 1], r = page.Bgra[i + 2];
        Assert.True(Math.Abs(r - esperada.R) <= tol && Math.Abs(g - esperada.G) <= tol && Math.Abs(b - esperada.B) <= tol,
            $"cor em ({fx:0.##},{fy:0.##}) esperada ~({esperada.R},{esperada.G},{esperada.B}), obtida ({r},{g},{b})");
    }

    // ---- IsImagePath: novos formatos -------------------------------------------------------------------

    [Theory]
    [InlineData("a.bmp")] [InlineData("a.GIF")] [InlineData("a.tif")] [InlineData("a.TIFF")]
    [InlineData("a.webp")] [InlineData("a.heic")] [InlineData("a.HEIF")]
    public void IsImagePath_NovosFormatos(string nome) => Assert.True(ImageImport.IsImagePath(nome));

    // ---- TIFF de várias páginas -> 1 página por quadro, NA ORDEM ----------------------------------------

    [Fact]
    public void Tiff3Paginas_PdfCom3PaginasNaOrdem_RenderBate()
    {
        // tamanhos DIFERENTES por quadro (prova ordem + tamanho de cada página) e cores distintas
        var tiff = Codificar(new TiffBitmapEncoder(),
            BitmapFrame.Create(Metades(40, 30, Vermelho, Vermelho)),
            BitmapFrame.Create(Metades(60, 30, Verde, Verde)),
            BitmapFrame.Create(Metades(40, 80, Azul, Vermelho)));
        var pdf = ImageImport.ConvertToPdf(Gravar("scan.tif", tiff), Motor);

        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(3, r.PageCount);
        Assert.Equal(30.0, r.GetPageSize(0).WidthPt, 0.5);   // 40px @96dpi
        Assert.Equal(45.0, r.GetPageSize(1).WidthPt, 0.5);   // 60px
        Assert.Equal(60.0, r.GetPageSize(2).HeightPt, 0.5);  // 80px
        AssertCor(r.RenderPage(0, 2.0), 0.5, 0.5, Vermelho);
        AssertCor(r.RenderPage(1, 2.0), 0.5, 0.5, Verde);
        var p2 = r.RenderPage(2, 2.0);
        AssertCor(p2, 0.25, 0.5, Azul);
        AssertCor(p2, 0.75, 0.5, Vermelho);
    }

    [Fact] // DPI do arquivo vale para o tamanho da página (mesma régua de ImageToPdf: pt = px*72/dpi)
    public void Tiff_DpiDoArquivo_DefineTamanhoDaPagina()
    {
        var tiff = Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(Metades(144, 72, Vermelho, Azul, dpi: 144)));
        var pdf = ImageImport.ConvertToPdf(Gravar("dpi.tiff", tiff), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(72.0, r.GetPageSize(0).WidthPt, 0.5);
        Assert.Equal(36.0, r.GetPageSize(0).HeightPt, 0.5);
    }

    [Fact] // TIFF Orientation=6 (gire 90° horário para exibir): guardado 30x40 cima vermelho/baixo azul ->
    // exibido 40x30 com a DIREITA vermelha e a ESQUERDA azul (mesmo escopo do EXIF do JPEG: 3/6/8).
    public void Tiff_Orientation6_AbreEmPe()
    {
        var meta = new BitmapMetadata("tiff");
        meta.SetQuery("/ifd/{ushort=274}", (ushort)6);
        var tiff = Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(CimaBaixo(30, 40, Vermelho, Azul), null, meta, null));
        var pdf = ImageImport.ConvertToPdf(Gravar("girado.tif", tiff), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(30.0, r.GetPageSize(0).WidthPt, 0.5);   // 40px
        Assert.Equal(22.5, r.GetPageSize(0).HeightPt, 0.5);  // 30px
        var p = r.RenderPage(0, 2.0);
        AssertCor(p, 0.8, 0.5, Vermelho);
        AssertCor(p, 0.2, 0.5, Azul);
    }

    // ---- BMP / GIF ------------------------------------------------------------------------------------

    [Fact]
    public void Bmp_UmaPagina_RenderBate()
    {
        var bmp = Codificar(new BmpBitmapEncoder(), BitmapFrame.Create(Metades(40, 30, Vermelho, Azul)));
        var pdf = ImageImport.ConvertToPdf(Gravar("desenho.bmp", bmp), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        Assert.Equal(30.0, r.GetPageSize(0).WidthPt, 0.5);
        Assert.Equal(22.5, r.GetPageSize(0).HeightPt, 0.5);
        var p = r.RenderPage(0, 2.0);
        AssertCor(p, 0.2, 0.5, Vermelho);
        AssertCor(p, 0.8, 0.5, Azul);
    }

    [Fact] // GIF animado (2 quadros) -> SÓ o 1º quadro, 1 página
    public void GifAnimado_SoPrimeiroQuadro()
    {
        var gif = Codificar(new GifBitmapEncoder(),
            BitmapFrame.Create(Metades(40, 30, Vermelho, Vermelho)),
            BitmapFrame.Create(Metades(40, 30, Azul, Azul)));
        var pdf = ImageImport.ConvertToPdf(Gravar("anim.gif", gif), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        AssertCor(r.RenderPage(0, 2.0), 0.5, 0.5, Vermelho);
    }

    // ---- WEBP / HEIC (condicionais ao codec da máquina) -----------------------------------------------

    [SkippableFact]
    public void Webp_ComCodec_RenderBate()
    {
        Skip.IfNot(WicCodecs.TemDecodificador(WicCodecs.Webp), "codec WebP (Extensão de Imagem WebP) não instalado nesta máquina");
        var pdf = ImageImport.ConvertToPdf(Gravar("foto.webp", Convert.FromBase64String(WebpVermelhoAzul40x30)), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        Assert.Equal(30.0, r.GetPageSize(0).WidthPt, 0.5);
        var p = r.RenderPage(0, 2.0);
        AssertCor(p, 0.2, 0.5, Vermelho);
        AssertCor(p, 0.8, 0.5, Azul);
    }

    [SkippableFact]
    public void Heic_ComCodec_RenderBate()
    {
        Skip.IfNot(WicCodecs.TemDecodificador(WicCodecs.Heif), "codec HEIF (Extensão de Imagem HEIF) não instalado nesta máquina");
        byte[] heic;
        try
        {
            heic = Codificar(BitmapEncoder.Create(WicCodecs.Heif), BitmapFrame.Create(Metades(64, 48, Vermelho, Azul)));
        }
        catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Skip.If(true, $"sem ENCODER HEIF nesta máquina para gerar a fixture ({ex.GetType().Name}) — exige a Extensão de Vídeo HEVC");
            return;
        }
        var pdf = ImageImport.ConvertToPdf(Gravar("foto.heic", heic), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        Assert.Equal(48.0, r.GetPageSize(0).WidthPt, 0.5);
        var p = r.RenderPage(0, 2.0);
        AssertCor(p, 0.2, 0.5, Vermelho, 40); // HEVC é com perda
        AssertCor(p, 0.8, 0.5, Azul, 40);
    }

    private const string WebpTransparenteAzul40x30 = "UklGRiYAAABXRUJQVlA4TBoAAAAvJ0AHEA8QMf/zHwwhAeH/Wg88kCP6H2ANAQ==";

    [SkippableFact] // I1 (revisão): o codec WebP reporta PixelFormats.Default — o alfa tem que sobreviver (buraco
    // BRANCO, nunca preto). Fixture EMBUTIDA porque o WIC não tem ENCODER WebP para gerá-la no teste (Pillow,
    // 40x30, metade esquerda alfa=0 com RGB preto por baixo, metade direita azul opaco).
    public void Webp_ComAlfa_TransparenteFicaBranco()
    {
        Skip.IfNot(WicCodecs.TemDecodificador(WicCodecs.Webp), "codec WebP (Extensão de Imagem WebP) não instalado nesta máquina");
        var pdf = ImageImport.ConvertToPdf(Gravar("alfa.webp", Convert.FromBase64String(WebpTransparenteAzul40x30)), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        var p = r.RenderPage(0, 2.0);
        AssertCor(p, 0.2, 0.5, Color.FromRgb(255, 255, 255), 5);
        AssertCor(p, 0.8, 0.5, Azul);
    }

    // ---- I3 (revisão): formato de saída por quadro (tamanho do PDF e memória) ----------------------------

    private static byte[] Unica(byte[] arquivo, string ext)
    {
        using var img = ImageDecoding.Abrir(arquivo, ext, null);
        return Assert.Single(img.Paginas().ToList());
    }

    private static bool EhPng(byte[] b) => b.Length > 26 && b[0] == 0x89 && b[1] == 0x50;
    private static bool EhJpeg(byte[] b) => b.Length > 2 && b[0] == 0xFF && b[1] == 0xD8;

    [Fact] // 1 bit continua 1 bit (PNG cinza de profundidade 1) — nunca vira RGB de 24 bits
    public void PretoEBranco_ViraPng1Bit()
    {
        var bw = new FormatConvertedBitmap(Metades(64, 64, Color.FromRgb(0, 0, 0), Color.FromRgb(255, 255, 255)), PixelFormats.BlackWhite, null, 0);
        var saida = Unica(Codificar(new TiffBitmapEncoder { Compression = TiffCompressOption.Ccitt4 }, BitmapFrame.Create(bw)), ".tif");
        Assert.True(EhPng(saida));
        Assert.Equal(1, saida[24]); // IHDR: profundidade
        Assert.Equal(0, saida[25]); // IHDR: tipo de cor 0 = cinza
    }

    [Fact]
    public void Cinza8_ViraPngCinza8()
    {
        var g = new FormatConvertedBitmap(Metades(64, 64, Color.FromRgb(40, 40, 40), Color.FromRgb(200, 200, 200)), PixelFormats.Gray8, null, 0);
        var saida = Unica(Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(g)), ".tif");
        Assert.True(EhPng(saida));
        Assert.Equal(8, saida[24]);
        Assert.Equal(0, saida[25]);
    }

    [Fact] // cor opaca -> JPEG (qualidade ~90), não PNG de 24 bits
    public void CorOpaca_ViraJpeg() =>
        Assert.True(EhJpeg(Unica(Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(Metades(64, 64, Vermelho, Azul))), ".tif")));

    [Fact] // cor com alfa REAL -> PNG RGBA (tipo de cor 6)
    public void CorComAlfa_ViraPngRgba()
    {
        int w = 32, h = 32, stride = w * 4;
        var px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 255; px[i + 3] = (byte)(i % 8 == 0 ? 0 : 255); }
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        var saida = Unica(Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(src)), ".tif");
        Assert.True(EhPng(saida));
        Assert.Equal(6, saida[25]);
    }

    [Fact] // Bgra32 com alfa TODO 255 -> opaco de fato -> JPEG
    public void Bgra32Opaco_ViraJpeg()
    {
        int w = 32, h = 32, stride = w * 4;
        var px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4) { px[i + 2] = 255; px[i + 3] = 255; }
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        Assert.True(EhJpeg(Unica(Codificar(new TiffBitmapEncoder(), BitmapFrame.Create(src)), ".tif")));
    }

    [Fact] // BMP de cor opaca -> PNG sem perdas (captura de tela/arte de traço não ganha artefato de JPEG)
    public void BmpCorOpaca_ViraPng()
    {
        var saida = Unica(Codificar(new BmpBitmapEncoder(), BitmapFrame.Create(Metades(64, 64, Vermelho, Azul))), ".bmp");
        Assert.True(EhPng(saida));
        Assert.Equal(2, saida[25]); // IHDR: tipo de cor 2 = RGB
    }

    [Fact] // BMP 32 bits (Bgra32 com alfa todo 255) também fica PNG, nunca JPEG
    public void BmpBgra32Opaco_ViraPng()
    {
        int w = 32, h = 32, stride = w * 4;
        var px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4) { px[i + 2] = 255; px[i + 3] = 255; }
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        Assert.True(EhPng(Unica(Codificar(new BmpBitmapEncoder(), BitmapFrame.Create(src)), ".bmp")));
    }

    [Fact] // GIF (paleta opaca) -> PNG indexado (tipo de cor 3)
    public void GifPaleta_ViraPngIndexado()
    {
        var saida = Unica(Codificar(new GifBitmapEncoder(), BitmapFrame.Create(Metades(32, 32, Vermelho, Azul))), ".gif");
        Assert.True(EhPng(saida));
        Assert.Equal(3, saida[25]);
    }

    [Fact] // I3c: teto de 50MP decidido pelo CABEÇALHO do quadro, antes de decodificar (8000x7000 = 56MP, 1 bit)
    public void AcimaDoTeto_RecusadoNomeandoLimite()
    {
        int w = 8000, h = 7000, stride = (w + 7) / 8;
        var bw = BitmapSource.Create(w, h, 300, 300, PixelFormats.BlackWhite, null, new byte[stride * h], stride);
        var path = Gravar("gigante.tif", Codificar(new TiffBitmapEncoder { Compression = TiffCompressOption.Ccitt4 }, BitmapFrame.Create(bw)));
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor));
        Assert.Contains("gigante.tif", ex.Message);
        Assert.Contains("50MP", ex.Message);
    }

    // ---- Codec ausente (falha INJETADA — roda em toda máquina) ----------------------------------------

    [Theory]
    [InlineData("foto.heic", "Para abrir fotos HEIC instale a 'Extensão de Imagem HEIF' e as 'Extensões de Vídeo HEVC' da Microsoft Store.")]
    [InlineData("foto.HEIF", "Para abrir fotos HEIC instale a 'Extensão de Imagem HEIF' e as 'Extensões de Vídeo HEVC' da Microsoft Store.")]
    [InlineData("foto.webp", "Para abrir imagens WEBP instale a \"Extensão de Imagem WebP\" da Microsoft Store.")]
    public void CodecAusente_MensagemPtBrDeInstalacao(string nome, string esperada)
    {
        var path = Gravar(nome, [1, 2, 3, 4]);
        var ex = Assert.Throws<CodecDeImagemAusenteException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw new NotSupportedException("No imaging component suitable"),
            temCodec: _ => false, temHevc: () => true));
        Assert.Equal(esperada, ex.Message);
        Assert.IsAssignableFrom<PdfEditingException>(ex); // os catch existentes (Abrir/Juntar/Inserir) já mostram
    }

    private const string MensagemHeic = "Para abrir fotos HEIC instale a 'Extensão de Imagem HEIF' e as 'Extensões de Vídeo HEVC' da Microsoft Store.";

    [Fact] // I2 (revisão): extensão HEIF instalada, HEVC NÃO -> o contêiner existe mas a foto não decodifica
    public void HeifPresente_HevcAusente_MensagemDeInstalacao()
    {
        var path = Gravar("foto.heic", [1, 2, 3, 4]);
        var ex = Assert.Throws<CodecDeImagemAusenteException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw new NotSupportedException("x"),
            temCodec: _ => true, temHevc: () => false));
        Assert.Equal(MensagemHeic, ex.Message);
    }

    [Theory] // I2: HRESULTs reais de "falta componente" ao decodificar HEIC -> instalação, nunca "corrompido"
    [InlineData(unchecked((int)0x88982F50), false)] // WINCODEC_ERR_COMPONENTNOTFOUND
    [InlineData(unchecked((int)0xC00D5212), false)] // MF_E_TOPO_CODEC_NOT_FOUND
    [InlineData(unchecked((int)0x88982F50), true)]
    [InlineData(unchecked((int)0xC00D5212), true)]
    public void Heic_HresultDeCodecAusente_MensagemDeInstalacao(int hresult, bool embrulhadaEmNotSupported)
    {
        var com = new System.Runtime.InteropServices.COMException("falha", hresult);
        Exception lancada = embrulhadaEmNotSupported ? new NotSupportedException("No imaging component", com) : com;
        var path = Gravar("foto.heic", [1, 2, 3, 4]);
        var ex = Assert.Throws<CodecDeImagemAusenteException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw lancada,
            temCodec: _ => true, temHevc: () => true));
        Assert.Equal(MensagemHeic, ex.Message);
    }

    // 0x88982F8B (WINCODEC_ERR_UNSUPPORTEDOPERATION) é genérico: só vira "instale" quando um codec FALTA de fato;
    // com HEIF e HEVC presentes, a mesma falha é arquivo ruim -> "corrompido" (revisão da Task 1, passo 0b).
    [Theory]
    [InlineData("foto.heic", false)] [InlineData("foto.heic", true)]
    [InlineData("foto.webp", false)] [InlineData("foto.webp", true)]
    public void UnsupportedOperation_CodecsPresentes_MensagemDeCorrompido(string nome, bool embrulhadaEmNotSupported)
    {
        var com = new System.Runtime.InteropServices.COMException("falha", unchecked((int)0x88982F8B));
        Exception lancada = embrulhadaEmNotSupported ? new NotSupportedException("x", com) : com;
        var path = Gravar(nome, [1, 2, 3, 4]);
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw lancada, temCodec: _ => true, temHevc: () => true));
        Assert.IsNotType<CodecDeImagemAusenteException>(ex);
        Assert.Contains("corrompid", ex.Message);
        Assert.Contains(nome, ex.Message);
    }

    [Theory] // ...e com um codec de fato ausente, a mesma falha 0x88982F8B continua levando à instalação
    [InlineData(false, true)] [InlineData(true, false)]
    public void UnsupportedOperation_CodecAusente_MensagemDeInstalacao(bool temHeif, bool temHevc)
    {
        var com = new System.Runtime.InteropServices.COMException("falha", unchecked((int)0x88982F8B));
        var path = Gravar("foto.heic", [1, 2, 3, 4]);
        var ex = Assert.Throws<CodecDeImagemAusenteException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw com, temCodec: _ => temHeif, temHevc: () => temHevc));
        Assert.Equal(MensagemHeic, ex.Message);
    }

    [Fact] // controle: HEIC com HEIF+HEVC presentes e uma falha COMUM (sem HRESULT de codec) -> corrompido
    public void Heic_CodecsPresentes_FalhaComum_MensagemDeCorrompido()
    {
        var path = Gravar("foto.heic", [1, 2, 3, 4]);
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw new FileFormatException("x"),
            temCodec: _ => true, temHevc: () => true));
        Assert.IsNotType<CodecDeImagemAusenteException>(ex);
        Assert.Contains("corrompid", ex.Message);
    }

    [SkippableFact] // controle positivo do detector de HEVC: se esta máquina CONSEGUE codificar+decodificar HEIC,
    // o detector tem que dizer que o HEVC existe (senão o usuário veria "instale" com tudo instalado)
    public void DetectorHevc_ConcordaComHeicQueFunciona()
    {
        Skip.IfNot(WicCodecs.TemDecodificador(WicCodecs.Heif), "codec HEIF não instalado nesta máquina");
        byte[] heic;
        try { heic = Codificar(BitmapEncoder.Create(WicCodecs.Heif), BitmapFrame.Create(Metades(16, 16, Vermelho, Azul))); }
        catch (Exception ex) when (ex is NotSupportedException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        { Skip.If(true, "sem encoder HEIF/HEVC nesta máquina"); return; }
        ImageImport.ConvertToPdf(Gravar("ok.heic", heic), Motor); // decodifica de verdade
        Assert.True(MediaFoundationCodecs.TemDecodificadorHevc());
    }

    [Fact] // M1: falta de memória na decodificação -> pt-BR, nunca a mensagem crua do .NET
    public void FaltaDeMemoria_MensagemPtBr()
    {
        var path = Gravar("enorme.tif", [1, 2, 3, 4]);
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw new OutOfMemoryException(),
            temCodec: _ => true, temHevc: () => true));
        Assert.Contains("enorme.tif", ex.Message);
        Assert.Contains("grande demais", ex.Message);
    }

    [Fact] // codec PRESENTE mas a decodificação falha -> arquivo corrompido, nunca "instale o codec"
    public void CodecPresente_FalhaDeDecodificacao_MensagemDeCorrompido()
    {
        var path = Gravar("foto.webp", [1, 2, 3, 4]);
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor,
            criarDecodificador: _ => throw new NotSupportedException("x"),
            temCodec: _ => true, temHevc: () => true));
        Assert.IsNotType<CodecDeImagemAusenteException>(ex);
        Assert.Contains("foto.webp", ex.Message);
        Assert.Contains("corrompid", ex.Message);
    }

    // ---- Arquivo corrompido -> mensagem pt-BR nomeando o arquivo (nunca exceção crua) -------------------

    [Theory]
    [InlineData("quebrado.bmp")] [InlineData("quebrado.gif")] [InlineData("quebrado.tif")]
    public void ArquivoCorrompido_MensagemPtBr(string nome)
    {
        var path = Gravar(nome, [0x42, 0x4D, 0xFF, 0x00, 0x13, 0x37]);
        var ex = Assert.Throws<PdfEditingException>(() => ImageImport.ConvertToPdf(path, Motor));
        Assert.Contains(nome, ex.Message);
        Assert.Contains("corrompid", ex.Message);
    }

    // ---- JPG/PNG inalterados: bytes ORIGINAIS direto para ImageToPdf, nunca re-decodificados ----------

    [Theory]
    [InlineData("foto.jpg")] [InlineData("logo.png")]
    public void JpgPng_PassamDireto_NuncaPeloLote(string nome)
    {
        var bytes = new byte[] { 0xFF, 0xD8, 0x01 };
        var fake = new FakePdfEditor();
        ImageImport.ConvertToPdf(Gravar(nome, bytes), fake);
        Assert.Equal(bytes, Assert.Single(fake.ImageToPdfInputs));
        Assert.Empty(fake.ImagesToPdfInputs);
    }

    [Fact] // PNG com alpha pelo caminho real: SMask continua (buraco branco), bytes intactos
    public void PngComAlfa_Inalterado()
    {
        var pdf = ImageImport.ConvertToPdf(Path.Combine(Fixtures.Root, "fixture-transparente.png"), Motor);
        using var r = new PdfDocumentRenderer(pdf);
        AssertCor(r.RenderPage(0, 1.0), 18 / 75.0, 18 / 75.0, Color.FromRgb(255, 255, 255), 5);
    }

    // ---- Juntar/Inserir (ImportacaoDeArquivos.ConvertToPdf): TIFF vira as N páginas ---------------------

    [Fact]
    public void JuntarInserir_Tiff_DevolvePdfComTodasAsPaginas()
    {
        var tiff = Codificar(new TiffBitmapEncoder(),
            BitmapFrame.Create(Metades(40, 30, Vermelho, Vermelho)),
            BitmapFrame.Create(Metades(40, 30, Azul, Azul)));
        var pdf = ImportacaoDeArquivos.ConvertToPdf(Gravar("lote.tiff", tiff), Motor).Pdf;
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(2, r.PageCount);
        AssertCor(r.RenderPage(1, 2.0), 0.5, 0.5, Azul);
    }
}
