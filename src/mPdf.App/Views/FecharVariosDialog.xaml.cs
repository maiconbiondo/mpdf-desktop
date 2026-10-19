using System.Globalization;
using System.Windows;
using mPdf.App.Services;

namespace mPdf.App.Views;

/// Validação 6b: prompt único "Salvar todos… / Descartar todos / Cancelar" ao fechar a janela com mais de um
/// documento pendente (`MainViewModel.ConfirmCloseAll` -> `MessageBoxConfirmCloseService.ConfirmAll`). `Escolha`
/// começa em Cancelar: fechar pelo Esc (IsCancel) ou por qualquer outro caminho nunca descarta nada.
public partial class FecharVariosDialog : Window
{
    public CloseConfirmation Escolha { get; private set; } = CloseConfirmation.Cancel;

    public FecharVariosDialog(IReadOnlyList<string> documentos)
    {
        InitializeComponent();
        Lista.ItemsSource = documentos;
        Resumo.Text = string.Format(CultureInfo.GetCultureInfo("pt-BR"),
            "{0} documentos com alterações não salvas", documentos.Count);
    }

    private void Salvar_Click(object sender, RoutedEventArgs e) => Responder(CloseConfirmation.Save);

    private void Descartar_Click(object sender, RoutedEventArgs e) => Responder(CloseConfirmation.Discard);

    private void Cancelar_Click(object sender, RoutedEventArgs e) => Responder(CloseConfirmation.Cancel);

    private void Responder(CloseConfirmation escolha)
    {
        Escolha = escolha;
        if (IsVisible) DialogResult = escolha != CloseConfirmation.Cancel;
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }
}
