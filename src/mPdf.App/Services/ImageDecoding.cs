using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace mPdf.App.Services;

/// Abrir imagens (Task 1, plano 2026-10-17): BMP/GIF/TIFF/WEBP/HEIC -> 1 imagem PNG/JPEG por página, via
/// WIC (`BitmapDecoder` do WPF; WEBP/HEIC pelos codecs da Microsoft Store). O motor
/// (`IPdfEditor.ImagesToPdf`) só recebe JPG/PNG — decodificação de imagem nunca entra em mPdf.Editing
/// (fronteira AGPL/WPF). JPG/PNG de ORIGEM nunca passam por aqui (`ImageImport` os manda crus ao motor).
///
/// Decisões (revisão da Task 1, I1/I3 — medidas no relatório):
/// - Formato de saída POR QUADRO, para o PDF não inchar: preto-e-branco -> PNG de 1 bit; cinza -> PNG cinza
///   de 8 bits (ou menos, se já for); paleta opaca (GIF) -> PNG indexado; cor com alfa REAL -> PNG RGBA;
///   cor opaca -> JPEG qualidade 90, EXCETO BMP/GIF (capturas de tela, arte de traço: JPEG daria artefato em
///   bordas nítidas) -> PNG sem perdas. "Alfa real" é medido nos pixels: formatos sem alfa conhecido (inclusive
///   `PixelFormats.Default`, que é o que o codec WebP reporta) passam por Bgra32 e têm o canal alfa varrido.
/// - O DPI do quadro vai para o arquivo (pHYs no PNG, densidade JFIF no JPEG) -> o motor dimensiona a
///   página como sempre (pt = px*72/dpi). Exceção: WEBP (formato sem resolução; o codec diz 72) vale 96, a
///   regra de "DPI ausente" do motor.
/// - TIFF: TODOS os quadros (1 página cada) e o tag Orientation (274) corrigido nos pixels (3/6/8 — mesmo
///   escopo v1 do EXIF do JPEG; espelhados 2/4/5/7 ficam como estão). Demais formatos: só o 1º quadro (GIF
///   animado -> 1º quadro). HEIC: o próprio decodificador HEIF do Windows aplica a rotação (irot) — nada aqui.
/// - Memória: decodificador SEM cache (`BitmapCacheOption.None` — `Default` guarda os quadros decodificados:
///   medido 1583 MB vs 338 MB no TIFF colorido de 50 págs) — o teto de pixels é conferido no
///   CABEÇALHO de cada quadro em `Abrir`, antes de decodificar qualquer pixel, e `Paginas()` decodifica e
///   codifica 1 quadro por vez, sob demanda do motor (que também escreve página a página).
internal static class ImageDecoding
{
    /// Mesmo teto de `PdfEditor.MaxImagePixels` (50MP), conferido aqui pelo cabeçalho do quadro para não
    /// decodificar (nem alocar) uma imagem que o motor recusaria de qualquer forma.
    private const long MaxPixels = 50_000_000;

    private const int QualidadeJpeg = 90;

    /// Abre o arquivo e confere os cabeçalhos (nº de quadros, teto de pixels) SEM decodificar pixels. As
    /// páginas saem de `Paginas()`; o objeto mantém o stream vivo até o `Dispose`.
    public static ImagemDecodificada Abrir(byte[] bytes, string extension, Func<Stream, BitmapDecoder>? criarDecodificador)
    {
        var stream = new MemoryStream(bytes, writable: false);
        try
        {
            var decoder = (criarDecodificador ?? CriarPadrao)(stream);
            bool tiff = extension is ".tif" or ".tiff";
            int quantos = tiff ? decoder.Frames.Count : Math.Min(1, decoder.Frames.Count);
            if (quantos == 0) throw new FileFormatException("Imagem sem quadros.");
            for (int i = 0; i < quantos; i++)
            {
                var quadro = decoder.Frames[i];
                if ((long)quadro.PixelWidth * quadro.PixelHeight > MaxPixels)
                    throw new mPdf.Editing.PdfEditingException(
                        $"Imagem excede o limite de {MaxPixels / 1_000_000}MP suportado. Use uma imagem menor.");
            }
            return new ImagemDecodificada(stream, decoder, quantos, tiff, extension == ".webp" ? 96 : null,
                semPerdas: extension is ".bmp" or ".gif");
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// Exceções que significam "o WIC não conseguiu ler este arquivo" (codec ausente, arquivo corrompido,
    /// truncado) — traduzidas em pt-BR por `ImageImport`. `PdfEditingException` (teto de pixels) e
    /// `OutOfMemoryException` são tratadas à parte lá.
    public static bool IsDecodeFailure(Exception ex) =>
        ex is NotSupportedException or FileFormatException or COMException or ArgumentException
            or InvalidOperationException or OverflowException or EndOfStreamException or IOException;

    /// HRESULTs de "falta um componente" vistos ao decodificar HEIC com o contêiner HEIF instalado mas sem o
    /// decodificador HEVC (revisão I2), crus ou embrulhados (ex.: `NotSupportedException` com o COMException
    /// como `InnerException`). 0x88982F8B (WINCODEC_ERR_UNSUPPORTEDOPERATION) NÃO entra: é genérico (também sai
    /// de arquivo ruim) — com HEIF e HEVC presentes ele é "corrompido"; sem um deles, as sondas de codec de
    /// `ImageImport.FaltaCodec` já levam à mensagem de instalação.
    private static readonly int[] HresultsDeCodecAusente =
    [
        unchecked((int)0x88982F50), // WINCODEC_ERR_COMPONENTNOTFOUND
        unchecked((int)0xC00D5212), // MF_E_TOPO_CODEC_NOT_FOUND
    ];

    public static bool IndicaCodecAusente(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (HresultsDeCodecAusente.Contains(e.HResult)) return true;
        return false;
    }

    private static BitmapDecoder CriarPadrao(Stream s) =>
        BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);

    internal sealed class ImagemDecodificada : IDisposable
    {
        private readonly MemoryStream _stream;
        private readonly BitmapDecoder _decoder;
        private readonly int _quantos;
        private readonly bool _tiff;
        private readonly double? _dpiForcado;
        private readonly bool _semPerdas;

        internal ImagemDecodificada(MemoryStream stream, BitmapDecoder decoder, int quantos, bool tiff, double? dpiForcado, bool semPerdas)
        {
            _stream = stream; _decoder = decoder; _quantos = quantos; _tiff = tiff; _dpiForcado = dpiForcado; _semPerdas = semPerdas;
        }

        public int Quadros => _quantos;

        /// 1 imagem codificada por quadro, decodificada SÓ quando pedida (sequência preguiçosa).
        public IEnumerable<byte[]> Paginas()
        {
            for (int i = 0; i < _quantos; i++)
            {
                BitmapSource quadro = _decoder.Frames[i];
                if (_tiff) quadro = AplicarOrientacaoTiff(quadro, _decoder.Frames[i].Metadata as BitmapMetadata);
                yield return Codificar(quadro, _dpiForcado, _semPerdas);
                // Cada quadro deixa buffers grandes (LOH) para trás — pixels convertidos, bytes codificados, a
                // imagem já embutida pelo motor. Sem coleta, eles só saem na próxima coleta gen2 e o PICO cresce
                // com o nº de páginas mesmo sem nada vivo (medido, TIFF 200 págs 1 bit A4: 552 MB sem, 257 MB
                // com; colorido 50 págs: 338 -> 246 MB; custo de tempo ~5%). Só em documentos de várias páginas.
                if (_quantos > 1) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            }
        }

        public void Dispose() => _stream.Dispose();
    }

    private static BitmapSource AplicarOrientacaoTiff(BitmapSource quadro, BitmapMetadata? meta)
    {
        int graus = LerOrientacao(meta) switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 };
        if (graus == 0) return quadro;
        var girado = new TransformedBitmap(quadro, new RotateTransform(graus)); // WPF: ângulo positivo = horário
        girado.Freeze();
        return girado;
    }

    private static int LerOrientacao(BitmapMetadata? meta)
    {
        try { return meta?.GetQuery("/ifd/{ushort=274}") is ushort v ? v : 0; }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or COMException or ArgumentException)
        { return 0; } // metadado ilegível nunca derruba a conversão (mesma defesa do parser EXIF do motor)
    }

    private static readonly PixelFormat[] CinzaDireto = [PixelFormats.BlackWhite, PixelFormats.Gray2, PixelFormats.Gray4, PixelFormats.Gray8];
    private static readonly PixelFormat[] CinzaProfundo = [PixelFormats.Gray16, PixelFormats.Gray32Float];
    private static readonly PixelFormat[] Indexados = [PixelFormats.Indexed1, PixelFormats.Indexed2, PixelFormats.Indexed4, PixelFormats.Indexed8];

    /// Cor SEM canal alfa por definição do formato — vai direto a JPEG, sem varrer pixels.
    private static readonly PixelFormat[] CorOpaca =
    [
        PixelFormats.Bgr24, PixelFormats.Rgb24, PixelFormats.Bgr32, PixelFormats.Bgr555, PixelFormats.Bgr565,
        PixelFormats.Bgr101010, PixelFormats.Rgb48, PixelFormats.Rgb128Float, PixelFormats.Cmyk32,
    ];

    /// `semPerdas` (BMP/GIF): cor opaca vira PNG RGB em vez de JPEG.
    private static byte[] Codificar(BitmapSource src, double? dpiForcado, bool semPerdas)
    {
        var f = src.Format;
        if (CinzaDireto.Contains(f))
            return Png(ComDpi(src, dpiForcado));
        if (CinzaProfundo.Contains(f))
            return Png(ComDpi(Converter(src, PixelFormats.Gray8), dpiForcado));
        if (Indexados.Contains(f) && src.Palette is { } paleta && paleta.Colors.All(c => c.A == 255))
            return Png(ComDpi(src, dpiForcado));
        if (CorOpaca.Contains(f))
            return Opaca(ComDpi(Converter(src, PixelFormats.Bgr24), dpiForcado), semPerdas);

        // Formato com alfa, paleta com transparência, `Default` (codec WebP) ou desconhecido: o alfa é
        // MEDIDO nos pixels. Transparência real -> PNG RGBA; tudo 255 -> é opaco de fato -> JPEG.
        var bgra = f == PixelFormats.Bgra32 ? src : Converter(src, PixelFormats.Bgra32);
        int stride = bgra.PixelWidth * 4;
        var px = new byte[(long)stride * bgra.PixelHeight];
        bgra.CopyPixels(px, stride, 0);
        bool transparente = false;
        for (int i = 3; i < px.Length; i += 4)
            if (px[i] != 255) { transparente = true; break; }
        var copia = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight,
            dpiForcado ?? src.DpiX, dpiForcado ?? src.DpiY, PixelFormats.Bgra32, null, px, stride);
        copia.Freeze();
        return transparente ? Png(copia) : Opaca(Converter(copia, PixelFormats.Bgr24), semPerdas);
    }

    private static byte[] Opaca(BitmapSource bgr24, bool semPerdas) => semPerdas ? Png(bgr24) : Jpeg(bgr24);

    private static BitmapSource Converter(BitmapSource src, PixelFormat alvo)
    {
        if (src.Format == alvo) return src;
        var c = new FormatConvertedBitmap(src, alvo, null, 0);
        c.Freeze();
        return c;
    }

    /// Re-carimba a resolução (só WEBP — ver decisões no topo). Sem DPI forçado ou já igual -> o próprio.
    private static BitmapSource ComDpi(BitmapSource src, double? dpi)
    {
        if (dpi is not { } d || (Math.Abs(src.DpiX - d) < 0.01 && Math.Abs(src.DpiY - d) < 0.01)) return src;
        int stride = (src.PixelWidth * src.Format.BitsPerPixel + 7) / 8;
        var px = new byte[(long)stride * src.PixelHeight];
        src.CopyPixels(px, stride, 0);
        var copia = BitmapSource.Create(src.PixelWidth, src.PixelHeight, d, d, src.Format, src.Palette, px, stride);
        copia.Freeze();
        return copia;
    }

    private static byte[] Png(BitmapSource src) => Salvar(new PngBitmapEncoder(), src);

    private static byte[] Jpeg(BitmapSource src) => Salvar(new JpegBitmapEncoder { QualityLevel = QualidadeJpeg }, src);

    private static byte[] Salvar(BitmapEncoder enc, BitmapSource src)
    {
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }
}
