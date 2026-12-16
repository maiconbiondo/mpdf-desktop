using mPdf.Editing;

namespace mPdf.App.Services;

/// Anotações que IMPRIMEM (bug de campo das versões até a v2.23): os arquivos editados por um mPDF antigo têm
/// anotações sem `/F`, que Acrobat e cia. mostram na tela e PULAM na impressão (a caixa branca de cobrir sumia do
/// papel). `IPdfEditor.RepararImpressaoDasAnotacoes` liga a flag Print nelas. Onde o App chama:
/// - AO ABRIR (`MainViewModel`, junto da regeneração das aparências): a sessão troca os bytes SEM marcar modificado e
///   sem desfazer (`ReplaceSnapshotSilently`, que valida os bytes no PDFium) — o usuário vê o que vai ser gravado, e
///   Salvar/Salvar como/assinar gravam o snapshot tal qual (nenhum iText no caminho de gravar);
/// - nos arquivos NOVOS gravados a partir do disco ou de outro arquivo: juntar, dividir, extrair, inserir páginas,
///   cópia editável de um assinado e assinar em lote (os arquivos de entrada do lote nunca passaram pela abertura).
/// NÃO chama no "Consertar arquivo" (PDF em Base64): ele regrava os bytes ORIGINAIS decodificados de propósito — o
/// conserto é só de codificação, sem levar mudança nenhuma; a sessão já mostra a versão reparada, que vai para o disco
/// no próximo Salvar como/Salvar. Nem no "Salvar como PDF/A": ele rasteriza as páginas e o PDF/A sai sem anotações.
/// Documento assinado (ou com /Perms): o motor devolve `null` e nada muda.
internal static class ImpressaoDasAnotacoes
{
    /// Os bytes reparados, ou `null` = use `pdf` como está (nada a reparar, documento assinado, conferência do motor
    /// falhou, ou QUALQUER falha do reparo). O reparo nunca impede abrir, gravar ou assinar: toda exceção não fatal vira
    /// `null`; as inesperadas vão para o `CrashLog` (a senha de proprietário é esperada e não é registrada).
    public static byte[]? Reparar(IPdfEditor editor, byte[] pdf)
    {
        try { return editor.RepararImpressaoDasAnotacoes(pdf); }
        catch (PdfPasswordRequiredException) { return null; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            CrashLog.Append(ex);
            return null;
        }
    }
}
