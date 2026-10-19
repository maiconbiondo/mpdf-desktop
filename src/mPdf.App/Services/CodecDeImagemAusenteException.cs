using mPdf.Editing;

namespace mPdf.App.Services;

/// Abrir imagens (Task 1): o Windows não tem o codec WIC do formato (WEBP/HEIC vêm de extensões da
/// Microsoft Store). Deriva de `PdfEditingException` de propósito: Abrir/Juntar/Inserir já mostram a
/// `Message` de qualquer falha de conversão — a mensagem pt-BR de instalação chega ao usuário sem mudar
/// nenhum chamador; o tipo existe para teste e para quem quiser tratar o caso de forma específica.
internal sealed class CodecDeImagemAusenteException : PdfEditingException
{
    public const string MensagemHeic = "Para abrir fotos HEIC instale a 'Extensão de Imagem HEIF' e as 'Extensões de Vídeo HEVC' da Microsoft Store.";
    public const string MensagemWebp = "Para abrir imagens WEBP instale a \"Extensão de Imagem WebP\" da Microsoft Store.";

    public CodecDeImagemAusenteException(string message, Exception? inner = null) : base(message, inner) { }
}
