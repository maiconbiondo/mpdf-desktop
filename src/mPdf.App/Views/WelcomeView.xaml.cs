using System.Windows;
using System.Windows.Controls;

namespace mPdf.App.Views;

/// Plano 14 (Task 3) — tela de boas-vindas / estado vazio. Só VISUAL + fiação ao existente: os comandos
/// (Abrir/Juntar/Assinar em lote/Recentes) vêm do MainViewModel herdado no DataContext. O único
/// code-behind é o arrastar-e-soltar na drop zone — Task 5 (plano 2026-10-17): mesma ponte da janela
/// (`ArquivosArrastados`), que abre TODOS os arquivos suportados soltos (PDF, imagens, SVG, TXT, CSV, RTF)
/// pelo `MainViewModel.AbrirArrastadosAsync` (nenhuma lógica de abertura nova aqui).
public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();

    private void Welcome_DragOver(object sender, DragEventArgs e) => ArquivosArrastados.AoArrastarPorCima(e);

    private async void Welcome_Drop(object sender, DragEventArgs e) => await ArquivosArrastados.AoSoltarAsync(e, DataContext);
}
