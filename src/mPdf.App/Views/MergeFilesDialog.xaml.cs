using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Microsoft.Win32;

namespace mPdf.App.Views;

/// Janela pt-BR de "Juntar documentos" (Task 4, Plano 3b) — lista ORDENÁVEL de arquivos com
/// Adicionar/Remover/mover ↑↓, mesmo precedente de `AnnotationTextDialog` (sem mediação de VM: o
/// serviço, `Services.MergeDialogService`, lê `OrderedPaths` direto depois de `ShowDialog()`).
public partial class MergeFilesDialog : Window
{
    /// Coleção observável ligada ao `ListBox` da view (`{Binding Files}`) — `DataContext = this` no
    /// construtor, mesmo padrão simples de code-behind-como-VM já usado nos diálogos deste app.
    public ObservableCollection<string> Files { get; } = [];

    /// Preenchido só quando o usuário confirma com pelo menos 1 arquivo (`DialogResult = true`);
    /// permanece `null` se cancelado — mesmo contrato de `AnnotationTextDialog.ResultText`.
    public IReadOnlyList<string>? OrderedPaths { get; private set; }

    public MergeFilesDialog()
    {
        InitializeComponent();
        DataContext = this;
    }

    /// Filtro do "Adicionar arquivos" — o MESMO de Abrir/Inserir (`FileDialogService.FiltroAbrir`).
    internal static string FiltroArquivos => Services.ImportacaoDeArquivos.FiltroDeAbertura;

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        // Task 2 (Plano 7) + Task 5 (plano 2026-10-17): cada arquivo não-PDF (imagem, SVG, TXT, CSV, RTF) é
        // convertido na ENTRADA do Juntar (`MainViewModel.Merge`/`ImportacaoDeArquivos.ConvertToPdf`, motor
        // intocado); a linha correspondente ganha o sufixo do tipo via `ImageFileLabelConverter` (ver XAML).
        var dlg = new OpenFileDialog
        {
            Title = "Adicionar arquivos",
            // Task 5 (plano 2026-10-17): mesmo filtro do Abrir/Inserir (todos os tipos convertíveis).
            Filter = FiltroArquivos,
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        foreach (var path in dlg.FileNames) Files.Add(path);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is string path) Files.Remove(path);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        int i = FilesList.SelectedIndex;
        if (i <= 0) return;
        (Files[i - 1], Files[i]) = (Files[i], Files[i - 1]);
        FilesList.SelectedIndex = i - 1;
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        int i = FilesList.SelectedIndex;
        if (i < 0 || i >= Files.Count - 1) return;
        (Files[i + 1], Files[i]) = (Files[i], Files[i + 1]);
        FilesList.SelectedIndex = i + 1;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Files.Count == 0) return; // nada a juntar — mantém o diálogo aberto (botão não deveria nem estar habilitado, ver brief)
        OrderedPaths = Files.ToList();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        OrderedPaths = null;
        DialogResult = false;
    }

    /// Plano 14 (Task 4): janela sem moldura (superfície escura rounded) — arrastar pelo header substitui
    /// o arraste da title bar nativa (só UX de janela, nenhuma mudança na lógica de juntar).
    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }
}
