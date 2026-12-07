using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace mPdf.App.Services.Digitalizacao;

/// Uma página pronta para o motor: JPEG/PNG com o DPI gravado no arquivo (pHYs / densidade JFIF) — o motor dimensiona a
/// página por ele (pt = px × 72 ÷ dpi). `Escolha` registra o codificador escolhido e por quê (vai para o relatório e
/// para o registro do diálogo); `TamanhoDaAlternativa` = bytes do codificador descartado, quando houve disputa (cinza).
public sealed record PaginaCodificada(
    byte[] Imagem,
    FormatoDaImagem Formato,
    int Largura,
    int Altura,
    double Dpi,
    string Escolha,
    int? TamanhoDaAlternativa = null,
    double DpiNativo = 0)
{
    /// v2.21.0 (revisão I2): o detalhe real da página (o menor entre o dpi gravado e o nativo da câmera).
    public double DpiEfetivo => DpiNativo > 0 ? Math.Min(Dpi, DpiNativo) : Dpi;
}

/// Codificação das páginas DIGITALIZADAS (Tarefa 3) — caminho SEPARADO do `ImageDecoding` do "abrir imagens" de
/// propósito: lá um BMP colorido aberto pelo usuário vira PNG sem perdas (captura de tela, arte de traço); aqui uma
/// página digitalizada colorida é fotografia de papel e vira JPEG q90, venha do scanner em BMP, PNG ou TIFF. Regras do
/// plano: P&B -> PNG de 1 bit; cinza -> JPEG q88 de 8 bits OU PNG de 8 bits, o MENOR dos dois; colorido -> JPEG q90.
/// v2.21.0: a <see cref="CompressaoDaPagina"/> escolhe a qualidade do JPEG (Econômica q74, Normal = as de cima, Alta q95)
/// ou PNG sem perdas; o padrão (Normal) é byte a byte o da v2.20.0. P&B é PNG de 1 bit em todas.
public static class CodificadorDeDigitalizacao
{
    public const int QualidadeCor = 90;
    public const int QualidadeCinza = 88;
    /// "q75" do plano, mas 74: o JpegBitmapEncoder do WPF só repassa QualityLevel ao WIC quando ele é DIFERENTE do
    /// default da propriedade (75) — com 75 o WIC usa o próprio default (0,9) e sai byte a byte igual ao q90 (medido).
    public const int QualidadeEconomica = 74;
    public const int QualidadeAlta = 95;

    /// Folha da câmera já processada (`ProcessadorDeFolha`).
    public static PaginaCodificada Codificar(FolhaProcessada folha, CompressaoDaPagina compressao = CompressaoDaPagina.Normal)
    {
        ArgumentNullException.ThrowIfNull(folha);
        double dpi = folha.Dpi > 0 ? folha.Dpi : 96;
        var codificada = folha.Formato switch
        {
            FormatoDePixels.PretoEBranco => PretoEBranco(folha.Pixels, folha.Largura, folha.Altura, dpi),
            FormatoDePixels.Cinza8 => Cinza(Criar(folha.Pixels, folha.Largura, folha.Altura, dpi, PixelFormats.Gray8, folha.Largura), dpi, compressao),
            _ => Colorido(Criar(folha.Pixels, folha.Largura, folha.Altura, dpi, PixelFormats.Bgr24, folha.Largura * 3), dpi, compressao),
        };
        return folha.DpiNativo > 0 ? codificada with { DpiNativo = folha.DpiNativo } : codificada;
    }

    /// Página do scanner (PNG/BMP/TIFF/JPEG com DPI real): só conversão do modo de cor, giro e codificação — nada de
    /// borda/perspectiva (o vidro já é reto). Só o 1º quadro de um TIFF (o scanner grava 1 arquivo por página).
    public static PaginaCodificada CodificarDoScanner(PaginaCapturada pagina, ModoDeCor modo, int rotacao = 0,
        CompressaoDaPagina compressao = CompressaoDaPagina.Normal)
    {
        ArgumentNullException.ThrowIfNull(pagina);
        int graus = ((rotacao % 360) + 360) % 360;
        if (graus % 90 != 0) throw new ArgumentException("A rotação tem de ser múltiplo de 90°.", nameof(rotacao));

        BitmapSource src = Decodificar(pagina);
        if (graus != 0)
        {
            var girada = new TransformedBitmap(src, new RotateTransform(graus)); // WPF: positivo = horário
            girada.Freeze();
            src = girada;
        }
        double dpi = pagina.DpiConhecido ? pagina.DpiX : src.DpiX > 1 ? src.DpiX : 96;

        switch (modo)
        {
            case ModoDeCor.Colorido:
                return Colorido(ComDpi(Converter(src, PixelFormats.Bgr24), dpi), dpi, compressao);
            case ModoDeCor.TonsDeCinza:
                return Cinza(ComDpi(Converter(src, PixelFormats.Gray8), dpi), dpi, compressao);
            default:
                if (src.Format == PixelFormats.BlackWhite)
                {
                    var bw = ComDpi(src, dpi);
                    return new PaginaCodificada(Png(bw), FormatoDaImagem.Png, bw.PixelWidth, bw.PixelHeight, dpi, "P&B: PNG 1 bit (do aparelho)");
                }
                // O aparelho entregou cinza/cor: limiar global de Otsu (o vidro tem luz uniforme, sem sombra a tirar).
                var cinza = Converter(src, PixelFormats.Gray8);
                int w = cinza.PixelWidth, h = cinza.PixelHeight;
                var px = new byte[(long)w * h];
                cinza.CopyPixels(px, w, 0);
                using (var m = new Mat(h, w, MatType.CV_8UC1))
                {
                    System.Runtime.InteropServices.Marshal.Copy(px, 0, m.Data, px.Length);
                    Cv2.Threshold(m, m, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    System.Runtime.InteropServices.Marshal.Copy(m.Data, px, 0, px.Length);
                }
                return PretoEBranco(px, w, h, dpi);
        }
    }

    // ---- por modo -------------------------------------------------------------------------------------------------

    private static PaginaCodificada PretoEBranco(byte[] pixels, int w, int h, double dpi)
    {
        // BlackWhite do WPF: bit 1 = branco, MSB primeiro, linhas alinhadas a byte.
        int stride = (w + 7) / 8;
        var bits = new byte[(long)stride * h];
        for (int y = 0; y < h; y++)
        {
            int linha = y * w, destino = y * stride;
            for (int x = 0; x < w; x++)
                if (pixels[linha + x] >= 128) bits[destino + (x >> 3)] |= (byte)(0x80 >> (x & 7));
        }
        var src = Criar(bits, w, h, dpi, PixelFormats.BlackWhite, stride);
        return new PaginaCodificada(Png(src), FormatoDaImagem.Png, w, h, dpi, "P&B: PNG 1 bit");
    }

    /// Qualidade do JPEG para o modo (null = sem perdas, PNG). Valor fora do enum = Normal.
    private static int? Qualidade(CompressaoDaPagina compressao, int normal) => compressao switch
    {
        CompressaoDaPagina.Economica => QualidadeEconomica,
        CompressaoDaPagina.Alta => QualidadeAlta,
        CompressaoDaPagina.SemPerdas => null,
        _ => normal,
    };

    private static PaginaCodificada Cinza(BitmapSource gray8, double dpi, CompressaoDaPagina compressao)
    {
        byte[] png = Png(gray8);
        if (Qualidade(compressao, QualidadeCinza) is not { } q)
            return new PaginaCodificada(png, FormatoDaImagem.Png, gray8.PixelWidth, gray8.PixelHeight, dpi, $"cinza: PNG 8 bits sem perdas ({Kb(png)} KB)");
        byte[] jpg = Jpeg(gray8, q);
        return jpg.Length <= png.Length
            ? new PaginaCodificada(jpg, FormatoDaImagem.Jpeg, gray8.PixelWidth, gray8.PixelHeight, dpi,
                $"cinza: JPEG q{q} 8 bits ({Kb(jpg)} KB; PNG daria {Kb(png)} KB)", png.Length)
            : new PaginaCodificada(png, FormatoDaImagem.Png, gray8.PixelWidth, gray8.PixelHeight, dpi,
                $"cinza: PNG 8 bits ({Kb(png)} KB; JPEG q{q} daria {Kb(jpg)} KB)", jpg.Length);
    }

    private static PaginaCodificada Colorido(BitmapSource bgr24, double dpi, CompressaoDaPagina compressao) =>
        Qualidade(compressao, QualidadeCor) is { } q
            ? new(Jpeg(bgr24, q), FormatoDaImagem.Jpeg, bgr24.PixelWidth, bgr24.PixelHeight, dpi, $"colorido: JPEG q{q}")
            : new(Png(bgr24), FormatoDaImagem.Png, bgr24.PixelWidth, bgr24.PixelHeight, dpi, "colorido: PNG 24 bits sem perdas");

    private static string Kb(byte[] b) => (b.Length / 1024.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    // ---- WIC ------------------------------------------------------------------------------------------------------

    private static BitmapSource Decodificar(PaginaCapturada p)
    {
        try
        {
            if (p.Formato == FormatoDaImagem.Bgra32)
            {
                if (p.Imagem.Length < (long)p.Stride * p.AlturaPx) throw new ArgumentException("Quadro incompleto.");
                return Criar(p.Imagem, p.LarguraPx, p.AlturaPx, p.DpiConhecido ? p.DpiX : 96, PixelFormats.Bgra32, p.Stride);
            }
            var dec = BitmapDecoder.Create(new MemoryStream(p.Imagem, writable: false), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) throw new FileFormatException("Imagem sem quadros.");
            var quadro = dec.Frames[0];
            quadro.Freeze();
            return quadro;
        }
        catch (Exception ex) when (ImageDecoding.IsDecodeFailure(ex) || ex is ArgumentException)
        {
            throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado,
                "Não foi possível ler a página digitalizada (o arquivo entregue pelo aparelho está incompleto ou num formato desconhecido).", ex);
        }
    }

    private static BitmapSource Criar(byte[] px, int w, int h, double dpi, PixelFormat fmt, int stride)
    {
        var b = BitmapSource.Create(w, h, dpi, dpi, fmt, null, px, stride);
        b.Freeze();
        return b;
    }

    private static BitmapSource Converter(BitmapSource src, PixelFormat alvo)
    {
        if (src.Format == alvo) return src;
        var c = new FormatConvertedBitmap(src, alvo, null, 0);
        c.Freeze();
        return c;
    }

    /// Re-carimba a resolução (o arquivo do scanner pode dizer 96 quando o aparelho digitalizou a 300).
    private static BitmapSource ComDpi(BitmapSource src, double dpi)
    {
        if (Math.Abs(src.DpiX - dpi) < 0.01 && Math.Abs(src.DpiY - dpi) < 0.01) return src;
        int stride = (src.PixelWidth * src.Format.BitsPerPixel + 7) / 8;
        var px = new byte[(long)stride * src.PixelHeight];
        src.CopyPixels(Int32Rect.Empty, px, stride, 0);
        var b = BitmapSource.Create(src.PixelWidth, src.PixelHeight, dpi, dpi, src.Format, src.Palette, px, stride);
        b.Freeze();
        return b;
    }

    private static byte[] Png(BitmapSource src) => Salvar(new PngBitmapEncoder(), src);

    private static byte[] Jpeg(BitmapSource src, int qualidade) => Salvar(new JpegBitmapEncoder { QualityLevel = qualidade }, src);

    private static byte[] Salvar(BitmapEncoder enc, BitmapSource src)
    {
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }
}
