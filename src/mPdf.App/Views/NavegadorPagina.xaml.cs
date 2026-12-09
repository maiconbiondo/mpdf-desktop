using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using mPdf.App.ViewModels;

namespace mPdf.App.Views;

/// "Ir para a página" — campo de acesso rápido na barra superior ("[ 12 ] de 340") com primeira/anterior/
/// próxima/última. Regras de negócio (interpretar, limitar 1..N, saltar) vivem no `DocumentViewModel`
/// (`IrParaPaginaCommand` & cia.); aqui só a mecânica de edição do campo:
/// - fora de edição, o texto acompanha `CurrentPage` (rolagem, miniaturas, sumário, troca de aba);
/// - depois que o usuário digita, NADA sobrescreve o texto até Enter (salta e mostra onde parou),
///   Esc (reverte e devolve o foco ao documento) ou perda de foco (reverte);
/// - só dígitos; focar/clicar seleciona tudo (digitar substitui na hora).
/// As teclas do campo (setas, Home/End, PageUp/PageDown) não chegam ao leitor: o handler de rolagem do
/// `PdfViewerControl` só age com o foco DENTRO do PageList, e o campo fica fora dele (na barra).
public partial class NavegadorPagina : UserControl
{
    private DocumentViewModel? _doc;
    private bool _sincronizando;
    private bool _editando;

    /// Nível do layout responsivo aplicado pela janela (ver `NavegadorPaginaLayout`).
    public NivelNavegador Nivel { get; private set; } = NivelNavegador.Completo;

    /// Esc no campo: a janela devolve o foco ao documento (leitor da aba ativa).
    public event System.Action? DevolverFocoAoDocumento;

    /// Enter no campo (depois do salto): o campo flutuante da janela estreita fecha.
    public event System.Action? Confirmado;

    /// A janela oculta o navegador da barra quando nem o campo cabe (ver `NavegadorPaginaLayout`): o conteúdo
    /// some por inteiro (nunca recortado) e `Campo.IsVisible` fica false — o Ctrl+G usa o campo flutuante.
    public bool Oculto
    {
        get => ((UIElement)Content).Visibility != Visibility.Visible;
        set => ((UIElement)Content).Visibility = value ? Visibility.Hidden : Visibility.Visible;
    }

    public NavegadorPagina()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => TrocarDocumento(DataContext as DocumentViewModel);
        Campo.PreviewTextInput += SoDigitos;
        DataObject.AddPastingHandler(Campo, AoColar);
        Campo.PreviewKeyDown += AoTeclar;
        Campo.TextChanged += (_, _) => { if (!_sincronizando) _editando = true; };
        Campo.GotKeyboardFocus += (_, _) => Campo.SelectAll();
        // Perder o foco PARA OUTRO elemento reverte; perder por desativação da janela (Alt+Tab, NewFocus nulo)
        // mantém o que foi digitado — o foco volta ao campo quando a janela é reativada.
        Campo.LostKeyboardFocus += (_, e) => { if (e.NewFocus is not null) Sincronizar(); };
        // O campo não tem histórico próprio (IsUndoEnabled=False no XAML: o texto regravado pela rolagem não
        // vira "desfazer"). Ctrl+Z/Ctrl+Y aqui são ENGOLIDOS — sem isto o comando subiria até o KeyBinding de
        // Desfazer da janela e desfaria uma edição do DOCUMENTO.
        foreach (var cmd in new[] { ApplicationCommands.Undo, ApplicationCommands.Redo })
            Campo.CommandBindings.Add(new CommandBinding(cmd, (_, a) => a.Handled = true, (_, a) => { a.CanExecute = true; a.Handled = true; }));
        // Clique num campo SEM foco: foca e seleciona tudo (sem isto o clique posiciona o cursor e
        // desfaz a seleção feita no GotKeyboardFocus).
        Campo.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (Campo.IsKeyboardFocusWithin) return;
            Campo.Focus();
            e.Handled = true;
        };
    }

    /// Ctrl+G: foca o campo com o texto todo selecionado. Nunca foca um campo que não se vê (devolve false).
    public bool FocarESelecionar()
    {
        if (_doc is null || !Campo.IsVisible) return false;
        Campo.Focus();
        Keyboard.Focus(Campo);
        Campo.SelectAll();
        return Campo.IsKeyboardFocused;
    }

    private void TrocarDocumento(DocumentViewModel? novo)
    {
        if (_doc is not null) _doc.PropertyChanged -= AoMudarDocumento;
        _doc = novo;
        if (_doc is not null) _doc.PropertyChanged += AoMudarDocumento;
        Visibility = _doc is null ? Visibility.Collapsed : Visibility.Visible;
        Sincronizar(); // outra aba: o campo mostra a página DELA (descarta digitação da aba anterior)
    }

    private void AoMudarDocumento(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(DocumentViewModel.CurrentPage) or nameof(DocumentViewModel.PageCount))) return;
        if (!_editando) Sincronizar();
    }

    /// Escreve a página atual no campo e encerra a edição. Com o foco no campo, o texto continua TODO
    /// selecionado: gravar `Text` zera a seleção e põe o cursor no início, e a convergência do leitor regrava o
    /// número em vários passos depois de um Enter (ou de um Ctrl+G) — sem isto o próximo número digitado se
    /// juntava ao antigo ("120" + "250" -> "120250").
    private void Sincronizar()
    {
        _sincronizando = true;
        try { Campo.Text = _doc?.CurrentPage.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
        finally { _sincronizando = false; }
        _editando = false;
        if (Campo.IsKeyboardFocused) Campo.SelectAll();
    }

    private void Confirmar()
    {
        _doc?.IrParaPaginaCommand.Execute(Campo.Text); // inválido/vazio: o VM ignora e o campo reverte
        Sincronizar();
        Campo.SelectAll(); // pronto pra digitar outro número
        Confirmado?.Invoke();
    }

    private void AoTeclar(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                Confirmar();
                e.Handled = true;
                break;
            case Key.Escape:
                Sincronizar();
                e.Handled = true;
                DevolverFocoAoDocumento?.Invoke();
                break;
            case Key.Space: // espaço não passa por TextInput no TextBox: barrado aqui
                e.Handled = true;
                break;
        }
    }

    private static bool SoTemDigitos(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
            if (c is < '0' or > '9') return false;
        return true;
    }

    private static void SoDigitos(object sender, TextCompositionEventArgs e)
    {
        if (!SoTemDigitos(e.Text)) e.Handled = true;
    }

    private static void AoColar(object sender, DataObjectPastingEventArgs e)
    {
        var texto = (e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText, true)
            ? e.SourceDataObject.GetData(DataFormats.UnicodeText, true) as string
            : null)?.Trim();
        if (!SoTemDigitos(texto)) { e.CancelCommand(); return; }
        // Normaliza antes do MaxLength (9) cortar: " 12 " -> "12", "0000000012" -> "12"; mais de 9 dígitos
        // significativos -> "999999999" (o salto limita à última página, nunca trunca para outro número).
        var normal = texto!.TrimStart('0');
        if (normal.Length == 0) normal = "0";
        if (normal.Length > 9) normal = "999999999";
        if (normal != (string?)e.SourceDataObject.GetData(DataFormats.UnicodeText, true))
            e.DataObject = new DataObject(DataFormats.UnicodeText, normal);
    }

    // ───────────── Layout responsivo (decidido pela janela) ─────────────

    private static double Largura(FrameworkElement el) => el.Width + el.Margin.Left + el.Margin.Right;

    /// Largura necessária para cada nível (margens incluídas). O rótulo "de N" é medido (varia com N).
    public double LarguraNecessaria(NivelNavegador nivel)
    {
        var raiz = (FrameworkElement)Content;
        if (!RotuloTotal.IsMeasureValid) RotuloTotal.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double soCampo = raiz.Margin.Left + raiz.Margin.Right + Largura(Campo)
                         + RotuloTotal.DesiredSize.Width + RotuloTotal.Margin.Left + RotuloTotal.Margin.Right;
        double passos = Largura(BotaoAnterior) + Largura(BotaoProxima);
        double extremos = Largura(BotaoPrimeira) + Largura(BotaoUltima);
        return nivel switch
        {
            NivelNavegador.Completo => soCampo + passos + extremos,
            NivelNavegador.SemExtremos => soCampo + passos,
            _ => soCampo,
        };
    }

    public void AplicarNivel(NivelNavegador nivel)
    {
        Nivel = nivel;
        var extremos = nivel == NivelNavegador.Completo ? Visibility.Visible : Visibility.Collapsed;
        var passos = nivel == NivelNavegador.SoCampo ? Visibility.Collapsed : Visibility.Visible;
        BotaoPrimeira.Visibility = extremos;
        BotaoUltima.Visibility = extremos;
        BotaoAnterior.Visibility = passos;
        BotaoProxima.Visibility = passos;
    }
}
