using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Views;

/// Digitalizar (Tarefa 4): diálogo de digitalização (design system: opções à esquerda, painel à direita, faixa de
/// páginas embaixo). Toda a lógica está no <see cref="DigitalizarViewModel"/>; aqui ficam só a fiação de janela
/// (abrir a câmera ao aparecer, apagar ao minimizar/fechar, Espaço, arrastar na faixa, confirmação ao cancelar).
///
/// API para o chamador (Tarefa 5): <see cref="Mostrar"/> devolve o PDF + nome sugerido, ou null se cancelado.
public partial class DialogoDigitalizar : Window
{
    private readonly DigitalizarViewModel _vm;
    private readonly bool _iniciarAoCarregar;
    private bool _modal, _fechandoPorConclusao, _encerrado;
    private Window? _dono;
    private Point _inicioDoArraste;
    private PaginaDigitalizada? _itemPressionado;
    private bool _arrastou;

    /// Abre o diálogo modal e devolve o resultado (null = cancelado/fechado). Produção: câmeras + scanners do Windows,
    /// opções em `%AppData%\mPDF\config.json`.
    public static ResultadoDigitalizacao? Mostrar(Window? owner, ICatalogoDeFontes? catalogo = null, AppConfig? config = null)
    {
        DialogoDigitalizar? dlg = null;
        var vm = new DigitalizarViewModel(
            catalogo ?? CatalogoDeFontes.CriarPadrao(),
            config ?? new AppConfig(AppConfig.DefaultDirectory),
            new PintorDePrevia(Dispatcher.CurrentDispatcher),
            confirmar: mensagem => MessageBox.Show(dlg!, mensagem, "mPDF", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes);
        dlg = new DialogoDigitalizar(vm) { _modal = true };
        if (owner is not null && owner.IsLoaded) dlg.Owner = owner;
        return dlg.ShowDialog() == true ? vm.Resultado : null;
    }

    /// `iniciarAoCarregar: false` = sondas/testes: o chamador decide quando listar/abrir (com fakes).
    internal DialogoDigitalizar(DigitalizarViewModel vm, bool iniciarAoCarregar = true)
    {
        _vm = vm;
        _iniciarAoCarregar = iniciarAoCarregar;
        InitializeComponent();
        DataContext = vm;

        // Nunca maior que a área útil (notebook 1366×768: ~728 px úteis) — a coluna de opções rola se precisar.
        MaxHeight = SystemParameters.WorkArea.Height - 16;
        MaxWidth = SystemParameters.WorkArea.Width - 16;
        if (Height > MaxHeight) Height = MaxHeight;
        if (Width > MaxWidth) Width = MaxWidth;

        var aparelhos = new ListCollectionView(vm.Dispositivos);
        aparelhos.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DispositivoDeDigitalizacao.Tipo)));
        CmbAparelho.ItemsSource = aparelhos;

        // v2.21.0: a seção "Qualidade da imagem" abre sozinha quando as opções lembradas não são as padrão (o usuário vê
        // que a próxima captura sai com elas); no padrão fica recolhida e a coluna de opções cabe sem rolar.
        TglQualidade.IsChecked = vm.Qualidade != QualidadeDaImagem.Padrao;

        // Revisão M4: "Aplicar à página" fica desabilitado enquanto aplica (o painel de opções inteiro fica) e some
        // depois. Se o foco do teclado estava nele, volta ao seletor de compressão quando o painel reabilita — em vez de
        // cair na janela e obrigar a recomeçar a navegação.
        BtnAplicarQualidade.IsEnabledChanged += BtnAplicarQualidade_PerdeuAcesso;
        BtnAplicarQualidade.IsVisibleChanged += BtnAplicarQualidade_PerdeuAcesso;
        vm.PropertyChanged += Vm_PropertyChanged;

        vm.Pintor.BitmapTrocado += Pintor_BitmapTrocado;
        ImgPrevia.Source = vm.Pintor.Bitmap;
        vm.Concluido += Vm_Concluido;

        Loaded += DialogoDigitalizar_Loaded;
        StateChanged += (_, _) => AtualizarSuspensao();
        IsVisibleChanged += (_, _) => AtualizarSuspensao();
        PreviewKeyDown += DialogoDigitalizar_PreviewKeyDown;
        Closing += DialogoDigitalizar_Closing;
        Closed += DialogoDigitalizar_Closed;
    }

    internal DigitalizarViewModel ViewModel => _vm;

    private void DialogoDigitalizar_Loaded(object sender, RoutedEventArgs e)
    {
        _dono = Owner;
        if (_dono is not null) _dono.StateChanged += Dono_StateChanged;
        if (_iniciarAoCarregar) _ = _vm.IniciarAsync();
    }

    private void Pintor_BitmapTrocado(object? sender, EventArgs e) => ImgPrevia.Source = _vm.Pintor.Bitmap;

    private void Dono_StateChanged(object? sender, EventArgs e) => AtualizarSuspensao();

    /// Minimizado/escondido (ele ou a janela principal): apaga a câmera; de volta: religa.
    private void AtualizarSuspensao()
    {
        if (_encerrado) return;
        bool foraDaVista = WindowState == WindowState.Minimized || !IsVisible || _dono?.WindowState == WindowState.Minimized;
        _ = foraDaVista ? _vm.SuspenderAsync() : _vm.RetomarAsync();
    }

    private void DialogoDigitalizar_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc no modo "Refazendo a página N" desiste dele — tratado aqui (Preview) para o Cancelar (IsCancel) não fechar
        // a janela. Fora do modo, segue para o Cancelar de sempre.
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _vm.TeclaEsc()) { e.Handled = true; return; }
        if (e.Key != Key.Space || Keyboard.Modifiers != ModifierKeys.None) return;
        bool camera = _vm.EhCamera && _vm.Estado is EstadoDoDigitalizar.Camera or EstadoDoDigitalizar.Pagina;
        if (!camera || Keyboard.FocusedElement is TextBox or EditorDeCantos) return;
        e.Handled = true; // Espaço = Capturar / próxima página, mesmo com o foco num botão ou caixa de seleção
        _ = _vm.TeclaEspacoAsync();
    }

    private bool _devolverFocoAQualidade;

    private void BtnAplicarQualidade_PerdeuAcesso(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not false) return;
        if (BtnAplicarQualidade.IsKeyboardFocused || ReferenceEquals(FocusManager.GetFocusedElement(this), BtnAplicarQualidade))
            _devolverFocoAQualidade = true;
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DigitalizarViewModel.Ocupado) || _vm.Ocupado || !_devolverFocoAQualidade) return;
        _devolverFocoAQualidade = false;
        // Depois das ligações reabilitarem o painel (prioridade de entrada > dados).
        Dispatcher.BeginInvoke(() =>
        {
            if (BtnAplicarQualidade.IsVisible && BtnAplicarQualidade.IsEnabled) BtnAplicarQualidade.Focus();
            else if (CmbCompressao.IsVisible) CmbCompressao.Focus();
            else TglQualidade.Focus();
        }, DispatcherPriority.Input);
    }

    private void Vm_Concluido(object? sender, ResultadoDigitalizacao e)
    {
        _fechandoPorConclusao = true;
        if (_modal) DialogResult = true;
        else Close();
    }

    private void Cancelar_Click(object sender, RoutedEventArgs e) => Close();

    private void DialogoDigitalizar_Closing(object? sender, CancelEventArgs e)
    {
        if (!_fechandoPorConclusao)
        {
            if (!_vm.PodeFechar()) { e.Cancel = true; return; }
            _vm.CancelarOperacao();
        }
        _encerrado = true;
        _ = _vm.EncerrarAsync(); // libera a câmera e grava as opções
    }

    private void DialogoDigitalizar_Closed(object? sender, EventArgs e)
    {
        _vm.Pintor.BitmapTrocado -= Pintor_BitmapTrocado;
        _vm.Concluido -= Vm_Concluido;
        _vm.PropertyChanged -= Vm_PropertyChanged;
        if (_dono is not null) _dono.StateChanged -= Dono_StateChanged;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    // ------------------------------------------------------------ faixa: clicar mostra, arrastar reordena

    private static PaginaDigitalizada? PaginaSob(DependencyObject? origem, ItemsControl lista) =>
        (ItemsControl.ContainerFromElement(lista, origem!) as ListBoxItem)?.DataContext as PaginaDigitalizada;

    private void Lista_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _inicioDoArraste = e.GetPosition(ListaPaginas);
        _itemPressionado = PaginaSob(e.OriginalSource as DependencyObject, ListaPaginas);
        _arrastou = false;
    }

    private void Lista_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _itemPressionado is null || _vm.Ocupado) return;
        var d = e.GetPosition(ListaPaginas) - _inicioDoArraste;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _arrastou = true;
        DragDrop.DoDragDrop(ListaPaginas, new DataObject(typeof(PaginaDigitalizada), _itemPressionado), DragDropEffects.Move);
        _itemPressionado = null;
    }

    private void Lista_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_arrastou && _itemPressionado is { } p) _vm.MostrarPagina(p);
        _itemPressionado = null;
    }

    private void Lista_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(PaginaDigitalizada)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Lista_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(PaginaDigitalizada)) is not PaginaDigitalizada arrastada) return;
        int de = _vm.Paginas.IndexOf(arrastada);
        var alvo = PaginaSob(e.OriginalSource as DependencyObject, ListaPaginas);
        int para = alvo is null ? _vm.Paginas.Count - 1 : _vm.Paginas.IndexOf(alvo);
        _vm.MoverPara(de, para);
        _vm.MostrarPagina(arrastada);
        e.Handled = true;
    }
}
