using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;

namespace mPdf.App.Views;

/// T7: a prévia do "Testar agora" (design system dos diálogos, temas claro/escuro). Modal sobre as Configurações; Esc
/// e Fechar fecham. Toda a lógica está no <see cref="TesteDaDigitalizacaoViewModel"/>; aqui só a fiação de janela:
/// liga o aparelho ao aparecer e o LIBERA ao fechar (a câmera nunca fica ligada com a janela fechada).
public partial class DialogoTesteDigitalizacao : Window
{
    private readonly TesteDaDigitalizacaoViewModel _vm;
    private readonly bool _iniciarAoCarregar;

    /// Produção: abre modal sobre `owner` (a janela das Configurações) e só volta quando ela fecha. A prévia nova espera
    /// o encerramento da anterior antes de reservar o motor (revisão I2: fechar e reabrir logo não pode dar "em andamento").
    public static void Mostrar(Window? owner, ConfiguracoesDigitalizacaoViewModel formulario, ICatalogoDeFontes catalogo,
        Func<IReservaDoAparelho?> reservar)
    {
        var vm = new TesteDaDigitalizacaoViewModel(formulario, catalogo, new PintorDePrevia(Dispatcher.CurrentDispatcher), reservar,
            fechamentoAnterior: () => UltimoEncerramento);
        var dlg = new DialogoTesteDigitalizacao(vm);
        if (owner is not null && owner.IsLoaded) dlg.Owner = owner;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen; // revisão M9: sem dono, CenterOwner cai em (0,0)
        dlg.ShowDialog();
    }

    /// O encerramento da última prévia fechada (câmera desligando, reserva ainda presa) — a próxima espera por ele.
    internal static Task UltimoEncerramento { get; private set; } = Task.CompletedTask;

    /// `iniciarAoCarregar: false` = sondas/testes: o chamador decide quando abrir o aparelho (com fakes).
    internal DialogoTesteDigitalizacao(TesteDaDigitalizacaoViewModel vm, bool iniciarAoCarregar = true)
    {
        _vm = vm;
        _iniciarAoCarregar = iniciarAoCarregar;
        InitializeComponent();
        DataContext = vm;

        // Nunca maior que a área útil (1366×768 a 125 % ≈ 1093×576 px úteis).
        MaxHeight = SystemParameters.WorkArea.Height - 8;
        MaxWidth = SystemParameters.WorkArea.Width - 8;
        if (Height > MaxHeight) Height = MaxHeight;
        if (Width > MaxWidth) Width = MaxWidth;

        Loaded += (_, _) => { if (_iniciarAoCarregar) _ = _vm.IniciarAsync(); };
        Closing += DialogoTesteDigitalizacao_Closing;
    }

    internal TesteDaDigitalizacaoViewModel ViewModel => _vm;

    /// O encerramento em curso (as sondas aguardam: câmera liberada, reserva devolvida).
    internal Task? Encerramento { get; private set; }

    /// A janela não espera o encerramento (ShowDialog volta na hora); ele é guardado para a próxima prévia e observado:
    /// uma falha vai para o mesmo registro do VM (revisão I4 — nada some sem log).
    private void DialogoTesteDigitalizacao_Closing(object? sender, CancelEventArgs e)
    {
        var encerramento = Encerramento = _vm.EncerrarAsync();
        UltimoEncerramento = encerramento;
        var vm = _vm;
        _ = encerramento.ContinueWith(t => vm.RegistrarFalha(t.Exception!), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void Fechar_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
