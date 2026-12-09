using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using mPdf.App.ViewModels;

namespace mPdf.App.Views;

/// Janela "Configurações" (Task 2, Plano 17) — mesmo padrão de `SobreDialog`: `DataContext` é um
/// `ConfiguracoesViewModel` REAL, já construído pelo chamador (`Services.ConfiguracoesDialogService`) —
/// toda a lógica vive lá, testável sem esta janela (ver `ConfiguracoesViewModelTests`). Este code-behind
/// não tem lógica de estado — só hospeda o VM (bindings puros no XAML cobrem toda a troca de
/// painel por `ConfiguracoesEstado`). Revisão final: aqui ficam só a pergunta ao fechar (a decisão é do VM,
/// `PodeFecharAsync`), o foco da caixa do atalho (I12) e o encaixe da altura na área útil (Minor 11).
public partial class ConfiguracoesDialog : Window
{
    public ConfiguracoesDialog(ConfiguracoesViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => AjustarATela();
        // v2.22.0: volta da tela do Windows (leitor padrão) ou do UAC: relê a situação.
        Activated += (_, _) => viewModel.Navegadores.Reconferir();
        // Revisão (I1): o prompt do UAC da chave dos navegadores nasce com este diálogo como dono (vem para a frente).
        viewModel.Navegadores.JanelaDona = () => new System.Windows.Interop.WindowInteropHelper(this).Handle;
        PerguntarAoFechar = PerguntarAlteracoes;
    }

    /// Altura comum das abas (as duas iguais: sem pulo ao trocar de aba).
    public const double AlturaPadraoDasAbas = 500;
    public const double AlturaMinimaDasAbas = 220;

    public static readonly DependencyProperty AlturaDasAbasProperty = DependencyProperty.Register(
        nameof(AlturaDasAbas), typeof(double), typeof(ConfiguracoesDialog), new PropertyMetadata(AlturaPadraoDasAbas));

    public double AlturaDasAbas
    {
        get => (double)GetValue(AlturaDasAbasProperty);
        set => SetValue(AlturaDasAbasProperty, value);
    }

    /// Revisão final (Minor 11): quanto as abas encolhem para a janela caber na área útil (1366×768 a 125 % ≈ 574 px
    /// úteis: o "Fechar" saía da tela). Numa tela grande nada muda. As abas rolam (ScrollViewer) no espaço que sobrar.
    public static double AlturaDasAbasQueCabe(double alturaDaJanela, double alturaDasAbas, double alturaUtil)
    {
        double excesso = alturaDaJanela - alturaUtil;
        if (excesso <= 0) return alturaDasAbas;
        return Math.Max(AlturaMinimaDasAbas, alturaDasAbas - excesso);
    }

    private void AjustarATela()
    {
        var area = SystemParameters.WorkArea;
        double nova = AlturaDasAbasQueCabe(ActualHeight, AlturaDasAbas, area.Height);
        if (nova == AlturaDasAbas) return;
        AlturaDasAbas = nova;
        UpdateLayout();
        // CenterOwner já posicionou com a altura antiga: traz a janela inteira para dentro da área útil.
        if (Top + ActualHeight > area.Bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight);
        if (Top < area.Top) Top = area.Top;
    }

    private bool _podeFechar;
    private bool _perguntando;

    /// A pergunta ao fechar com alterações pendentes. Produção: MessageBox Sim/Não/Cancelar; as sondas STA trocam
    /// por uma resposta fixa (nada de caixa real esperando um clique que nunca vem).
    internal Func<mPdf.App.Services.CloseConfirmation> PerguntarAoFechar { get; set; }

    /// O fechamento com pergunta em curso (as sondas bombeiam até ele terminar).
    internal Task? FechamentoEmCurso { get; private set; }

    /// Janela sem moldura (superfície escura rounded) — arrastar pelo cabeçalho substitui o arraste da
    /// title bar nativa (só UX de janela, nenhuma lógica tocada). Mesmo padrão de `SobreDialog`.
    /// Revisão final (Minor 10): fechar (Fechar/Esc/Alt+F4) com alterações pendentes na aba Digitalização pergunta
    /// Salvar/Descartar/Cancelar. A conferência da pasta (Salvar) é assíncrona: cancela este fechamento e fecha de
    /// novo quando der.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_podeFechar && DataContext is ConfiguracoesViewModel vm && vm.Digitalizacao.TemAlteracoes)
        {
            e.Cancel = true;
            if (!_perguntando) FechamentoEmCurso = PerguntarEFecharAsync(vm);
        }
        base.OnClosing(e);
    }

    private async Task PerguntarEFecharAsync(ConfiguracoesViewModel vm)
    {
        _perguntando = true;
        try
        {
            await Task.Yield(); // sai do OnClosing: Close() de dentro do fechamento em curso lança
            if (!await vm.PodeFecharAsync(PerguntarAoFechar)) return;
            _podeFechar = true;
            Close();
        }
        catch (Exception ex) { mPdf.App.Services.CrashLog.Append(ex); }
        finally { _perguntando = false; }
    }

    private mPdf.App.Services.CloseConfirmation PerguntarAlteracoes()
    {
        var r = MessageBox.Show(this,
            "As alterações da aba Digitalização ainda não foram salvas.\nDeseja salvar antes de fechar?",
            "Configurações", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return r switch
        {
            MessageBoxResult.Yes => mPdf.App.Services.CloseConfirmation.Save,
            MessageBoxResult.No => mPdf.App.Services.CloseConfirmation.Discard,
            _ => mPdf.App.Services.CloseConfirmation.Cancel,
        };
    }

    /// Revisão final I12: o atalho global volta mesmo se o diálogo fechar com a caixa em foco.
    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is ConfiguracoesViewModel vm) vm.Digitalizacao.SaiuDaCaixaDoAtalho();
        base.OnClosed(e);
    }

    /// Caixa de captura do atalho: a tecla vai para o VM (Alt+tecla chega como Key.System -> SystemKey).
    private void Atalho_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ConfiguracoesViewModel vm) return;
        var tecla = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (vm.Digitalizacao.CapturarTecla(Keyboard.Modifiers, tecla)) e.Handled = true;
    }

    /// Soltou os modificadores sem completar a combinação: volta a mostrar o atalho atual.
    private void Atalho_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (DataContext is ConfiguracoesViewModel vm && Keyboard.Modifiers == ModifierKeys.None) vm.Digitalizacao.FimDaCaptura();
    }

    /// Revisão final I12: com a caixa em foco o atalho global sai do Windows (a combinação chega aqui em vez de disparar
    /// uma digitalização); ao sair, volta.
    private void Atalho_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is ConfiguracoesViewModel vm) vm.Digitalizacao.EntrouNaCaixaDoAtalho();
    }

    private void Atalho_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is ConfiguracoesViewModel vm) vm.Digitalizacao.SaiuDaCaixaDoAtalho();
    }

    private void Header_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
    }
}
