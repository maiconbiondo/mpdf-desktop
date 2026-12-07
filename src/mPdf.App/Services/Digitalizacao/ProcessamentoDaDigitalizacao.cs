using OpenCvSharp;

namespace mPdf.App.Services.Digitalizacao;

/// Digitalizar (Tarefa 4): o que o diálogo precisa do processamento, atrás de uma interface — os testes do VM usam um
/// fake (sem OpenCV e sem quadros reais); a produção usa <see cref="ProcessamentoPadrao"/> (ProcessadorDeFolha da T3).
public interface IProcessamentoDaDigitalizacao
{
    /// Prepara a captura para ficar guardada na lista do diálogo. Câmera: o quadro BGRA cru do modo máximo (13 MP =
    /// 52 MB) vira JPEG q95 em memória (~3 MB) — 20 folhas não podem custar 1 GB. Scanner: devolve como está.
    PaginaCapturada Compactar(PaginaCapturada captura);

    /// Borda da folha (cantos TL, TR, BR, BL em px da origem) — o diálogo desenha e deixa o usuário ajustar.
    DeteccaoDaFolha Detectar(PaginaCapturada captura);

    /// Folha pronta (perspectiva, papel, realce). Com `CantosManuais` a detecção não roda.
    FolhaProcessada Processar(PaginaCapturada captura, OpcoesDaFolha opcoes);

    /// v2.21.0: a página codificada como vai para o PDF (sem giro) — o diálogo mostra o tamanho e a reaproveita no
    /// Concluir (revisão I3: codificada uma vez só).
    PaginaCodificada Codificar(FolhaProcessada folha, CompressaoDaPagina compressao) =>
        CodificadorDeDigitalizacao.Codificar(folha, compressao);

    /// v2.21.0: idem para uma página do scanner (modo de cor + compressão, sem giro).
    PaginaCodificada CodificarDoScanner(PaginaCapturada captura, ModoDeCor modo, CompressaoDaPagina compressao) =>
        CodificadorDeDigitalizacao.CodificarDoScanner(captura, modo, 0, compressao);
}

public sealed class ProcessamentoPadrao : IProcessamentoDaDigitalizacao
{
    public const int QualidadeDaCompactacao = 95;

    public static ProcessamentoPadrao Instancia { get; } = new();

    public PaginaCapturada Compactar(PaginaCapturada captura)
    {
        ArgumentNullException.ThrowIfNull(captura);
        if (captura.Formato != FormatoDaImagem.Bgra32) return captura;
        if (captura.LarguraPx <= 0 || captura.AlturaPx <= 0 || captura.Stride < captura.LarguraPx * 4
            || captura.Imagem.Length < (long)captura.Stride * captura.AlturaPx)
            throw new ArgumentException("Quadro da câmera incompleto.", nameof(captura));
        // Revisão final (Minor 7): com o stride declarado (o Mat não supõe linhas compactas).
        using var bgra = Mat.FromPixelData(captura.AlturaPx, captura.LarguraPx, MatType.CV_8UC4, captura.Imagem, captura.Stride);
        using var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        byte[] jpeg = bgr.ImEncode(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, QualidadeDaCompactacao));
        return captura with { Imagem = jpeg, Formato = FormatoDaImagem.Jpeg };
    }

    public DeteccaoDaFolha Detectar(PaginaCapturada captura) => ProcessadorDeFolha.Detectar(captura);

    public FolhaProcessada Processar(PaginaCapturada captura, OpcoesDaFolha opcoes) => ProcessadorDeFolha.Processar(captura, opcoes);
}
