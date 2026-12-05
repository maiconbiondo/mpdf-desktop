using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace mPdf.App.Services.Digitalizacao;

/// Digitalizar (Tarefa 4): imagens de EXIBIÇÃO do diálogo (prévia do resultado, original para ajustar os cantos,
/// miniaturas). Sempre reduzidas (lado maior ≤ `ladoMax`), copiadas para um bitmap próprio (o array grande da folha
/// não fica preso por um TransformedBitmap) e congeladas — podem nascer fora da UI thread. Imagem ilegível = null
/// (o diálogo mostra a página sem figura; quem decide se a página presta é a montagem do PDF).
public static class ImagensDaDigitalizacao
{
    public const int LadoDaPrevia = 1100;

    public static BitmapSource? DaFolha(FolhaProcessada folha, int ladoMax = LadoDaPrevia)
    {
        ArgumentNullException.ThrowIfNull(folha);
        if (folha.Largura <= 0 || folha.Altura <= 0) return null;
        var formato = folha.Formato == FormatoDePixels.Bgr24 ? PixelFormats.Bgr24 : PixelFormats.Gray8;
        if (folha.Pixels.Length < (long)folha.Stride * folha.Altura) return null;
        var bmp = BitmapSource.Create(folha.Largura, folha.Altura, 96, 96, formato, null, folha.Pixels, folha.Stride);
        return Reduzir(bmp, ladoMax);
    }

    /// Captura crua (BGRA da câmera) ou codificada (JPEG compactado, PNG/BMP/TIFF do scanner).
    public static BitmapSource? DaCaptura(PaginaCapturada captura, int ladoMax = LadoDaPrevia)
    {
        ArgumentNullException.ThrowIfNull(captura);
        try
        {
            if (captura.Formato == FormatoDaImagem.Bgra32)
            {
                if (captura.LarguraPx <= 0 || captura.AlturaPx <= 0 || captura.Imagem.Length < (long)captura.Stride * captura.AlturaPx)
                    return null;
                var cru = BitmapSource.Create(captura.LarguraPx, captura.AlturaPx, 96, 96, PixelFormats.Bgra32, null,
                    captura.Imagem, captura.Stride);
                return Reduzir(cru, ladoMax);
            }
            using var ms = new MemoryStream(captura.Imagem, writable: false);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) return null;
            return Reduzir(dec.Frames[0], ladoMax);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or IOException
                                       or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// Gira em passos de 90° (positivo = horário), devolvendo uma cópia congelada.
    public static BitmapSource? Girar(BitmapSource? imagem, int graus)
    {
        if (imagem is null) return null;
        int r = ((graus % 360) + 360) % 360;
        if (r == 0) return imagem;
        var t = new TransformedBitmap(imagem, new RotateTransform(r));
        var copia = new WriteableBitmap(t);
        copia.Freeze();
        return copia;
    }

    private static BitmapSource Reduzir(BitmapSource origem, int ladoMax)
    {
        double s = Math.Min(1.0, ladoMax / (double)Math.Max(origem.PixelWidth, origem.PixelHeight));
        BitmapSource r = s < 1 ? new TransformedBitmap(origem, new ScaleTransform(s, s)) : origem;
        var copia = new WriteableBitmap(r);
        copia.Freeze();
        return copia;
    }
}
