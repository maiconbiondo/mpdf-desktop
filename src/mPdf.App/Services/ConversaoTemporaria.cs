using System.IO;

namespace mPdf.App.Services;

/// Revisão final M9 (plano 2026-10-17): a pasta `%TEMP%\mPDF\open-<guid>` de uma aba convertida (imagem/texto ->
/// PDF temporário, ver `MainViewModel.OpenConvertedAsNewDocument`) é apagada assim que deixa de servir — depois de um
/// "Salvar como" bem-sucedido, ao fechar a aba e quando a conversão falha no meio — em vez de esperar a varredura de
/// 24 h da próxima inicialização (`DocumentSession.SweepOrphanConvertedImageDirectories`).
internal static class ConversaoTemporaria
{
    /// Raiz das pastas de conversão (a mesma de `MainViewModel.BuildConvertedTempPath`).
    public static string Raiz => Path.Combine(Path.GetTempPath(), "mPDF");

    /// Apaga `pasta` (best-effort, nunca lança) SÓ se ela é uma pasta `open-*` DIRETAMENTE dentro de `Raiz` — a guarda
    /// impede que um caminho errado apague qualquer outra coisa. Devolve se a pasta foi apagada.
    public static bool Apagar(string? pasta)
    {
        if (string.IsNullOrWhiteSpace(pasta)) return false;
        try
        {
            string cheia = Path.GetFullPath(pasta).TrimEnd(Path.DirectorySeparatorChar);
            string? pai = Path.GetDirectoryName(cheia);
            if (pai is null || !string.Equals(Path.GetFullPath(Raiz).TrimEnd(Path.DirectorySeparatorChar), pai, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!Path.GetFileName(cheia).StartsWith("open-", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Directory.Exists(cheia)) return false;
            Directory.Delete(cheia, recursive: true);
            return true;
        }
        catch (Exception) { return false; } // em uso/sem permissão: a varredura da inicialização apaga depois
    }
}
