using System.IO;
using System.Globalization;
using System.Windows.Data;
using mPdf.App.Services;

namespace mPdf.App.Views;

/// Task 2 (Plano 7) + Task 5 (plano 2026-10-17): sufixo nas linhas da lista de "Juntar documentos"
/// (`MergeFilesDialog.xaml` — `ListBox.ItemTemplate`) que serão CONVERTIDAS para PDF na entrada do Juntar:
/// "(imagem)", "(SVG)", "(texto)", "(CSV)", "(RTF)". O tipo vem do classificador único
/// (`ImportacaoDeArquivos.RotuloDeConversao`) — este converter não tem mais lista própria de extensões. PURAMENTE de
/// exibição: `MergeFilesDialog.Files` continua uma lista de CAMINHOS crus.
public sealed class ImageFileLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string path = value as string ?? string.Empty;
        // Validação 6b: a linha do Juntar mostra cada parte num TextBlock próprio (nome · rótulo · pasta embaixo) —
        // o rótulo colado ao fim do caminho completo ficava escondido pelo corte da largura.
        switch (parameter as string)
        {
            case "nome": return path.Length == 0 ? string.Empty : Path.GetFileName(path);
            case "pasta": return path.Length == 0 ? string.Empty : Path.GetDirectoryName(path) ?? string.Empty;
            case "rotulo": return ImportacaoDeArquivos.RotuloDeConversao(path) ?? string.Empty;
        }
        return ImportacaoDeArquivos.RotuloDeConversao(path) is { } rotulo ? $"{path} {rotulo}" : path;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
