using System.IO;
using System.Threading.Tasks;
using mPdf.Editing;

namespace mPdf.App.Services;

/// Abrir imagens, Task 5 (plano 2026-10-17): fachada "SVG -> PDF" do App, no molde de `TextoImport`/`RtfImport`. O
/// motor (`IPdfEditor.SvgToPdf`, Task 2) faz a conversão vetorial com todas as travas de segurança (sem recurso
/// externo, sem DTD, limites de aninhamento/elementos/`<use>`, 20 MB também depois de descompactar o .svgz); aqui só
/// fica a fronteira com o disco:
/// - o TAMANHO do arquivo é conferido ANTES de ler (um SVG de 2 GB nunca vai para a memória — o motor só confere
///   depois de receber os bytes);
/// - leitura e conversão rodam fora da thread da UI (`ConvertToPdfAsync`);
/// - toda falha sai como `PdfEditingException` pt-BR NOMEANDO o arquivo ("Não foi possível converter 'x.svg': motivo"),
///   exceto arquivo inexistente (`FileNotFoundException`, como em `ImageImport`/`TextoImport`).
internal static class SvgImport
{
    /// Mesmo teto do motor (`SvgConversion.MaxBytes`, interno ao mPdf.Editing): 20 MB.
    public const long MaxBytes = 20L * 1024 * 1024;

    public static bool IsSvgPath(string path) => ImportacaoDeArquivos.TipoDe(path) == TipoDeArquivo.Svg;

    public static byte[] ConvertToPdf(string path, IPdfEditor editor)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Arquivo não encontrado.", path);
        string nome = Path.GetFileName(path);

        byte[] svg;
        try
        {
            long tamanho = new FileInfo(path).Length;
            if (tamanho > MaxBytes)
                throw new PdfEditingException(string.Format(System.Globalization.CultureInfo.GetCultureInfo("pt-BR"),
                    "Não foi possível converter '{0}': o arquivo tem {1:N1} MB; o limite é 20 MB.", nome, tamanho / (1024.0 * 1024)));
            svg = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException)
        {
            throw new PdfEditingException(
                $"Não foi possível ler '{nome}': o arquivo está em uso por outro programa ou sem permissão de leitura.", ex);
        }

        try
        {
            return editor.SvgToPdf(svg);
        }
        catch (PdfEditingException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {TextoImport.Motivo(ex.Message)}", ex);
        }
    }

    /// Envelope assíncrono (ler e desenhar são CPU/IO-bound) — mesmo papel de `TextoImport.ConvertToPdfAsync`.
    public static Task<byte[]> ConvertToPdfAsync(string path, IPdfEditor editor) =>
        Task.Run(() => ConvertToPdf(path, editor));
}
