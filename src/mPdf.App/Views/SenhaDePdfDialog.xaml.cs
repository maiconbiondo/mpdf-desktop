using System.Windows;

namespace mPdf.App.Views;

/// Pede a senha de um PDF protegido (v2.24). Só coleta: quem confere é o serviço de abertura, que reabre o diálogo com
/// `incorreta` quando a senha não serve.
public partial class SenhaDePdfDialog : Window
{
    public string Senha { get; private set; } = "";

    public SenhaDePdfDialog(string nomeDoArquivo, bool incorreta)
    {
        InitializeComponent();
        NomeTexto.Text = nomeDoArquivo;
        NomeTexto.ToolTip = nomeDoArquivo;
        if (incorreta) ErroTexto.Visibility = Visibility.Visible;
    }

    private void Abrir_Click(object sender, RoutedEventArgs e)
    {
        if (SenhaBox.Password.Length == 0) { SenhaBox.Focus(); return; }
        Senha = SenhaBox.Password;
        DialogResult = true;
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }
}
