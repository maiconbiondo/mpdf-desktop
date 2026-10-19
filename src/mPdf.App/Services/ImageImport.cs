using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using mPdf.Editing;

namespace mPdf.App.Services;

/// Task 2 (Plano 7): ponto ÚNICO de conversão "imagem -> PDF" na fronteira do App — Abrir
/// (`MainViewModel.OpenPath`), Juntar (`MainViewModel.Merge`) e Inserir (`OrganizerViewModel.Insert`)
/// chamam este helper em vez de duplicar a sequência ReadAllBytes+IsSupportedImage+ImageToPdf em 3
/// lugares. `IPdfEditor` é passado por PARÂMETRO (nunca resolvido aqui via `PdfEditorFactory.Create()`)
/// de propósito: os 3 chamadores já têm um campo `_editor` injetável (usado por Merge/Split/Insert desde
/// tasks anteriores, justamente para permitir testar com um `FakePdfEditor` sem o motor real) — este
/// helper reaproveita a MESMA seam, nunca introduz uma 2ª forma de resolver o editor.
internal static class ImageImport
{
    /// Abrir imagens (Task 1, plano 2026-10-17): formatos DECODIFICADOS no App via WIC (`ImageDecoding`) e
    /// entregues ao motor como 1 PNG por página (`IPdfEditor.ImagesToPdf`). JPG/PNG acima seguem o caminho
    /// ORIGINAL intocado (bytes crus -> `ImageToPdf`, EXIF/SMask do motor).
    private static readonly string[] DecodedExtensions = [".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif"];

    /// Critério de "isto é uma imagem?" — EXTENSÃO (não magic-bytes), mesma convenção do filtro dos
    /// diálogos de arquivo (`IFileDialogService.PickPdfToOpen`/`MergeFilesDialog`): um usuário que
    /// escolheu um arquivo *.jpg/*.jpeg/*.png num diálogo, ou passou um desses caminhos por linha de
    /// comando/associação de arquivo, está pedindo pra abrir/juntar/inserir uma IMAGEM. `IsSupportedImage`
    /// (dentro de `ConvertToPdf` abaixo) é quem confirma via magic-bytes DEPOIS de ler o arquivo — a
    /// checagem de verdade sobre o CONTEÚDO, não sobre o nome.
    /// Task 5 (plano 2026-10-17): a lista de extensões de imagem mora em `ImportacaoDeArquivos` (classificador único);
    /// `DecodedExtensions` acima só decide o caminho INTERNO (WIC vs bytes crus) dentro desta fachada.
    public static bool IsImagePath(string path) => ImportacaoDeArquivos.TipoDe(path) == TipoDeArquivo.Imagem;

    private static bool IsDecodedImagePath(string path) =>
        DecodedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// Núcleo SÍNCRONO da conversão — lê `path`, confirma magic-bytes via `IsSupportedImage` (recusa
    /// ANTES de pagar o custo de `ImageToPdf`/iText) e converte. Chamado DIRETO de dentro de um
    /// `Task.Run` já em voo quando o chamador processa VÁRIOS arquivos numa única passada (Merge: 1
    /// `Task.Run` para o lote inteiro, não 1 por arquivo) — `ConvertToPdfAsync` abaixo é só o wrapper de
    /// conveniência para os chamadores de 1 arquivo por vez (Abrir/Inserir).
    ///
    /// Toda falha (arquivo ausente, magic-bytes recusados, `ImageToPdf` do motor lançando por
    /// corrupção/CMYK/teto de pixels) sai daqui NOMEANDO o arquivo — decisão de design (Task 2, Plano 7):
    /// `IPdfEditor.ImageToPdf` só conhece BYTES, nunca o caminho de origem, então suas próprias mensagens
    /// não podem nomear o arquivo; este helper é o único ponto que conhece os dois (caminho + motor), por
    /// isso é quem re-embrulha a exceção do motor numa mensagem nomeando o arquivo — usado tanto pelo
    /// Abrir (1 arquivo, erro claro) quanto pelo Juntar (N arquivos — sem nomear, o usuário não saberia
    /// QUAL dos vários falhou).
    public static byte[] ConvertToPdf(string path, IPdfEditor editor) => ConvertToPdf(path, editor, null, null, null);

    /// Costura de teste (Task 1): `criarDecodificador` substitui `BitmapDecoder.Create` (falha de codec
    /// INJETADA), `temCodec` substitui `WicCodecs.TemDecodificador` e `temHevc` substitui
    /// `MediaFoundationCodecs.TemDecodificadorHevc` — produção passa `null` nos três.
    internal static byte[] ConvertToPdf(string path, IPdfEditor editor,
        Func<Stream, BitmapDecoder>? criarDecodificador, Func<Guid, bool>? temCodec, Func<bool>? temHevc = null)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Arquivo não encontrado.", path);

        byte[] bytes = File.ReadAllBytes(path);
        if (IsDecodedImagePath(path))
            return ConvertDecoded(path, bytes, editor, criarDecodificador,
                temCodec ?? WicCodecs.TemDecodificador, temHevc ?? MediaFoundationCodecs.TemDecodificadorHevc);

        if (!editor.IsSupportedImage(bytes))
            throw new PdfEditingException(
                $"'{Path.GetFileName(path)}' não é uma imagem JPG/PNG válida — formatos suportados: JPG, PNG, BMP, GIF, TIFF, WEBP, HEIC.");

        try
        {
            return editor.ImageToPdf(bytes);
        }
        catch (PdfEditingException ex)
        {
            throw new PdfEditingException(
                $"Não foi possível converter a imagem '{Path.GetFileName(path)}': {ex.Message}", ex);
        }
    }

    /// BMP/GIF/TIFF/WEBP/HEIC: WIC decodifica (no App — o motor nunca vê esses formatos) 1 quadro por vez,
    /// sob demanda do motor, que escreve página a página (`ImagesToPdf` consome a sequência preguiçosa) —
    /// por isso uma falha de decodificação pode sair de DENTRO de `ImagesToPdf`, e o `try` cobre os dois.
    /// Tradução das falhas:
    /// - formato de extensão da Store (WEBP/HEIC) sem o codec, ou HEIC sem decodificador HEVC, ou HRESULT
    ///   de "componente não encontrado" -> `CodecDeImagemAusenteException` (mensagem de instalação);
    /// - demais falhas de decodificação -> "corrompido" nomeando o arquivo;
    /// - falta de memória -> "grande demais" (M1 da revisão — nunca a mensagem crua do .NET);
    /// - recusa do motor/teto de pixels (`PdfEditingException`) -> re-embrulhada nomeando o arquivo.
    private static byte[] ConvertDecoded(string path, byte[] bytes, IPdfEditor editor,
        Func<Stream, BitmapDecoder>? criarDecodificador, Func<Guid, bool> temCodec, Func<bool> temHevc)
    {
        string nome = Path.GetFileName(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            using var imagem = ImageDecoding.Abrir(bytes, ext, criarDecodificador);
            return editor.ImagesToPdf(imagem.Paginas());
        }
        catch (OutOfMemoryException ex)
        {
            throw new PdfEditingException($"Não foi possível converter a imagem '{nome}': a imagem é grande demais para converter.", ex);
        }
        catch (Exception ex) when (ImageDecoding.IsDecodeFailure(ex))
        {
            if (CodecDaStore(ext) is { } codec && FaltaCodec(ext, codec.Container, ex, temCodec, temHevc))
                throw new CodecDeImagemAusenteException(codec.Mensagem, ex);
            throw new PdfEditingException(
                $"Não foi possível abrir a imagem '{nome}': o arquivo está corrompido ou não é um {FormatoLegivel(ext)} válido.", ex);
        }
        catch (PdfEditingException ex)
        {
            throw new PdfEditingException($"Não foi possível converter a imagem '{nome}': {ex.Message}", ex);
        }
    }

    /// Só é chamado DEPOIS de uma falha de decodificação (as sondas de codec custam uma chamada COM/MF).
    private static bool FaltaCodec(string ext, Guid container, Exception falha, Func<Guid, bool> temCodec, Func<bool> temHevc) =>
        !temCodec(container)
        || (ext is ".heic" or ".heif" && !temHevc())
        || ImageDecoding.IndicaCodecAusente(falha);

    private static (Guid Container, string Mensagem)? CodecDaStore(string ext) => ext switch
    {
        ".heic" or ".heif" => (WicCodecs.Heif, CodecDeImagemAusenteException.MensagemHeic),
        ".webp" => (WicCodecs.Webp, CodecDeImagemAusenteException.MensagemWebp),
        _ => null,
    };

    private static string FormatoLegivel(string ext) => ext switch
    {
        ".tif" or ".tiff" => "TIFF",
        ".heic" or ".heif" => "HEIC",
        _ => ext.TrimStart('.').ToUpperInvariant(),
    };

    /// Envelope assíncrono de `ConvertToPdf` — decodificar uma imagem é CPU-bound (mesmo contrato de
    /// `IPdfEditor.ImageToPdf`/`PdfEditorFactory`), então roda inteiro dentro de `Task.Run`. Usado pelos
    /// chamadores que processam 1 arquivo de cada vez — Juntar processa o LOTE inteiro dentro de um único
    /// `Task.Run` próprio e chama `ConvertToPdf` (síncrono) direto de lá, para não aninhar N `Task.Run` dentro de 1.
    /// Task 5 (plano 2026-10-17): os chamadores do App passam por `ImportacaoDeArquivos` (roteamento único de todos
    /// os tipos, PDF incluso); o antigo `ReadOrConvertToPdf` (PDF ou imagem) saiu — era um 2º ponto de roteamento.
    public static Task<byte[]> ConvertToPdfAsync(string path, IPdfEditor editor) =>
        Task.Run(() => ConvertToPdf(path, editor));
}
