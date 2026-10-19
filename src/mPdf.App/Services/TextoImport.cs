using System.IO;
using System.Linq;
using System.Threading.Tasks;
using mPdf.Documents;
using mPdf.Editing;

namespace mPdf.App.Services;

/// Abrir textos (Task 3, plano 2026-10-17): ponto ÚNICO de conversão "TXT/CSV -> PDF" na fronteira do App, no molde
/// de `ImageImport` (a Task 5 roteia Abrir/arrastar/Juntar/Inserir por aqui). Lê o arquivo com
/// `DecodificacaoDeTexto` (BOM -> UTF-8 -> windows-1252; teto de 50 MB conferido antes de ler), lê o CSV com
/// `LeitorCsv` (1ª linha = cabeçalho) e chama o motor. `IPdfEditor` vem por parâmetro (mesma costura de teste dos
/// chamadores que já usam `ImageImport`).
///
/// Toda falha sai como `PdfEditingException` pt-BR NOMEANDO o arquivo ("Não foi possível converter 'x.csv': motivo"),
/// exceto arquivo inexistente (`FileNotFoundException`, como em `ImageImport`).
internal static class TextoImport
{
    public static bool IsTextoPath(string path) =>
        ImportacaoDeArquivos.TipoDe(path) is TipoDeArquivo.Texto or TipoDeArquivo.Csv;

    private static bool IsCsv(string path) => ImportacaoDeArquivos.TipoDe(path) == TipoDeArquivo.Csv;

    public static byte[] ConvertToPdf(string path, IPdfEditor editor)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Arquivo não encontrado.", path);
        string nome = Path.GetFileName(path);

        string texto;
        try
        {
            texto = DecodificacaoDeTexto.LerArquivo(path);
        }
        catch (ArquivoDeTextoException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PdfEditingException(
                $"Não foi possível ler '{nome}': o arquivo está em uso por outro programa ou sem permissão de leitura.", ex);
        }

        try
        {
            if (!IsCsv(path)) return editor.TextoParaPdf(texto);
            // revisão final I3: linhas de título antes do cabeçalho (extrato de banco/ERP) vão acima da tabela
            var lido = LeitorCsv.LerComPreambulo(texto);
            return editor.CsvParaPdf(lido.Linhas, temCabecalho: true, preambulo: lido.Preambulo);
        }
        catch (ArquivoDeTextoException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {ex.Message}", ex);
        }
        catch (PdfEditingException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {Motivo(ex.Message)}", ex);
        }
    }

    /// As mensagens do motor são "Não foi possível converter o CSV: motivo" — aqui o sujeito vira o nome do arquivo.
    /// Mensagem fora desse formato vai inteira.
    internal static string Motivo(string mensagem)
    {
        const string prefixo = "Não foi possível converter ";
        int doisPontos = mensagem.IndexOf(": ", StringComparison.Ordinal);
        return mensagem.StartsWith(prefixo, StringComparison.Ordinal) && doisPontos > 0
            ? mensagem[(doisPontos + 2)..]
            : mensagem;
    }

    /// Envelope assíncrono (ler, decodificar e desenhar são CPU/IO-bound) — mesmo papel de `ImageImport.ConvertToPdfAsync`.
    public static Task<byte[]> ConvertToPdfAsync(string path, IPdfEditor editor) =>
        Task.Run(() => ConvertToPdf(path, editor));
}
