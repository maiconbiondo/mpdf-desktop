using System.IO;
using System.Linq;
using System.Printing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using mPdf.App.Services;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Rendering;

namespace mPdf.App.Views;

/// Plano 25 (Task 2b): diálogo de impressão avançada estilo Adobe — N-up, livreto, escala, orientação,
/// borda, páginas (Todas/Página atual/Personalizado + Ímpares/Pares), cópias, com PRÉ-VISUALIZAÇÃO ao vivo da folha imposta. Toda a matemática/desenho
/// vive em `Imposicao` (Task 1) + `ImposedPrintPaginator` (Task 2a); este arquivo é só a UI: lê os
/// controles -> `LayoutImpressao`, rende a folha atual pra prévia (dpi baixo) e imprime na impressora
/// escolhida (dpi da impressora). O picker de impressora reusa o `PrintDialog` nativo (bem estilizado),
/// evitando um ComboBox sem estilo no tema.
public partial class DialogoImpressao : Window
{
    private readonly DocumentSession _session;
    // Revisão I-1: o documento como estava ao ABRIR o diálogo. Seleção, prévia, impressão e Salvar PDF usam
    // SÓ este snapshot (Session.Snapshot é trocado por um byte[] novo a cada edição; este nunca muda), então
    // uma edição que aplique com o diálogo aberto não desalinha as páginas validadas das impressas.
    private readonly byte[] _snapshot;
    private readonly string _titulo;
    private readonly DispatcherTimer _debounce;
    private PrintQueue? _queue;
    private PrintTicket _ticket;
    private Size _papelRetrato; // papel do dispositivo em DIPs, normalizado retrato (L <= A)
    private int _folha;
    private int _totalPaginas = 1;
    private bool _carregado;
    private double _zoom = 1;          // multiplicador de exibição da prévia (1 = 1 DIP por DIP)
    private bool _ajustarZoom = true;  // true = recalcula p/ caber na janela a cada mudança de tamanho
    private Size _folhaAtualSize;      // tamanho (DIPs) da folha atualmente na prévia
    private bool _percentAtivo;        // escala percentual ativa (a caixa de % é a 4ª opção)
    private LocalPrintServer? _server;                                 // mantido vivo (as PrintQueue dependem dele)
    private readonly Dictionary<string, PrintQueue> _filas = new();    // nome -> fila de impressão
    private readonly int? _paginaAtual;                                // 0-based, página à vista no leitor; null = sem leitor (Explorer)
    private ResultadoSelecao _selecao = new([], null);                 // bloco Páginas resolvido (ordem de impressão)

    /// `paginaAtual` (0-based) alimenta "Página atual"; `paginasSelecionadas` (0-based, do organizador)
    /// pré-preenche o Personalizado quando tem 2+ páginas (ver `SelecaoPaginas.TextoDaSelecao`).
    public DialogoImpressao(DocumentSession session, string titulo, int? paginaAtual = null, IReadOnlyList<int>? paginasSelecionadas = null)
        : this(session, titulo, paginaAtual, paginasSelecionadas, listarImpressoras: true)
    {
    }

    /// `listarImpressoras: false` = testes/sondas: não enumera as filas do Windows (impressora de rede
    /// offline deixa a enumeração lenta) e nunca imprime.
    internal DialogoImpressao(DocumentSession session, string titulo, int? paginaAtual, IReadOnlyList<int>? paginasSelecionadas, bool listarImpressoras)
    {
        _session = session;
        _snapshot = session.Snapshot;
        _titulo = titulo;
        _paginaAtual = paginaAtual;
        _ticket = new PrintTicket();
        _papelRetrato = new Size(794, 1123); // A4 em DIPs (fallback)
        InitializeComponent();

        // Auto-ajuste: nunca ultrapassa a área útil da tela (monitores menores) — o painel de opções
        // rola quando não couber, em vez de sobrepor/cortar.
        MaxHeight = SystemParameters.WorkArea.Height - 16;
        MaxWidth = SystemParameters.WorkArea.Width - 16;
        if (Height > MaxHeight) Height = MaxHeight;

        try
        {
            using var r = new PdfDocumentRenderer(_snapshot);
            _totalPaginas = Math.Max(1, r.PageCount);
        }
        catch { _totalPaginas = 1; }

        // Sem leitor (Explorer, /printadv) não há "página atual": o segmento fica desabilitado (revisão M-2).
        if (_paginaAtual is null)
        {
            RadAtual.IsEnabled = false;
            RadAtual.ToolTip = "Disponível ao imprimir de um documento aberto no mPDF";
            ToolTipService.SetShowOnDisabled(RadAtual, true);
        }

        // Páginas selecionadas no organizador (2+) -> Personalizado já preenchido ("2-4, 7").
        if (SelecaoPaginas.TextoDaSelecao(paginasSelecionadas) is { } texto)
        {
            TxtPaginas.Text = texto;
            RadPersonalizado.IsChecked = true;
        }

        // "Salvar PDF" (imposição) não leva anotações/campos/assinaturas — avisa quando o documento tem algum.
        // Revisão F2 (A9): calculado FORA da UI thread (parse do documento inteiro); o painel aparece quando chega.
        AvisoImposicaoCarregado = CarregarAvisoImposicaoAsync(_snapshot);

        if (listarImpressoras) InicializarImpressora();

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); AtualizarPrevia(); };

        _carregado = true;
        AtualizarSelecao();
        AtualizarPrevia();

        // Recalcula o "ajustar" DEPOIS do layout final da janela (no ctor o viewport ainda é 0/parcial,
        // então a folha saía pequena) — garante que a folha venha SEMPRE ajustada ao abrir.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _ajustarZoom = true;
            AplicarZoom();
        }));
    }

    /// Revisão F2 (A9): conclusão da checagem do aviso da imposição (testes esperam por ela; a UI não precisa).
    internal Task AvisoImposicaoCarregado { get; }

    private async Task CarregarAvisoImposicaoAsync(byte[] pdf)
    {
        string? aviso = await ImposicaoAviso.ParaAsync(PdfEditorFactory.Create(), pdf).ConfigureAwait(false);
        if (aviso is null) return;
        await Dispatcher.InvokeAsync(() =>
        {
            TxtAvisoImposicao.Text = aviso;
            PainelAvisoImposicao.Visibility = Visibility.Visible;
        });
    }

    private void Fechar_Click(object sender, RoutedEventArgs e) => Close();

    private void InicializarImpressora()
    {
        try
        {
            _server = new LocalPrintServer();
            foreach (var q in _server.GetPrintQueues())
                if (!_filas.ContainsKey(q.FullName)) _filas[q.FullName] = q;

            CmbImpressora.ItemsSource = _filas.Keys.ToList();
            string? padrao = null;
            try { padrao = _server.DefaultPrintQueue?.FullName; } catch { }
            var escolha = padrao is not null && _filas.ContainsKey(padrao) ? padrao : _filas.Keys.FirstOrDefault();
            if (escolha is not null) CmbImpressora.SelectedItem = escolha; // dispara SelectionChanged -> seta _queue/_ticket
        }
        catch { /* sem impressora local: dropdown fica vazio, imprime na padrão do sistema no envio */ }
    }

    private void CmbImpressora_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbImpressora.SelectedItem is string nome && _filas.TryGetValue(nome, out var q))
        {
            _queue = q;
            try { if (q.DefaultPrintTicket is { } t) _ticket = t; } catch { }
            AtualizarPapelDoTicket(_ticket);
            if (_carregado) { _folha = 0; AtualizarPrevia(); }
        }
    }

    private void ConfigImpressora_Click(object sender, RoutedEventArgs e)
    {
        // Abre as PREFERÊNCIAS DE IMPRESSÃO da impressora selecionada — o diálogo do PRÓPRIO DRIVER
        // (papel/qualidade/bandeja/frente-e-verso), via DocumentProperties(DM_IN_PROMPT). NÃO é a tela
        // de impressão do Windows. O DEVMODE resultante vira um PrintTicket (PrintTicketConverter) e é
        // aplicado à prévia/impressão.
        if (_queue is null) { MessageBox.Show("Nenhuma impressora selecionada.", "mPDF", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        try
        {
            string nome = _queue.FullName;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (!OpenPrinter(nome, out IntPtr hPrinter, IntPtr.Zero)) return;
            try
            {
                var conv = new System.Printing.Interop.PrintTicketConverter(nome, System.Printing.Interop.PrintTicketConverter.MaxPrintSchemaVersion);
                byte[] devIn = conv.ConvertPrintTicketToDevMode(_ticket, System.Printing.Interop.BaseDevModeType.UserDefault);

                int tam = DocumentProperties(hwnd, hPrinter, nome, IntPtr.Zero, IntPtr.Zero, 0); // consulta o tamanho do DEVMODE
                if (tam <= 0) return;
                IntPtr pIn = Marshal.AllocHGlobal(devIn.Length);
                IntPtr pOut = Marshal.AllocHGlobal(tam);
                try
                {
                    Marshal.Copy(devIn, 0, pIn, devIn.Length);
                    const int DM_IN_PROMPT = 4, DM_IN_BUFFER = 8, DM_OUT_BUFFER = 2;
                    int r = DocumentProperties(hwnd, hPrinter, nome, pOut, pIn, DM_IN_PROMPT | DM_IN_BUFFER | DM_OUT_BUFFER);
                    if (r != 1) return; // IDOK = 1; cancelou -> não muda nada
                    byte[] devOut = new byte[tam];
                    Marshal.Copy(pOut, devOut, 0, tam);
                    _ticket = conv.ConvertDevModeToPrintTicket(devOut);
                    AtualizarPapelDoTicket(_ticket);
                    _folha = 0;
                    AtualizarPrevia();
                }
                finally { Marshal.FreeHGlobal(pIn); Marshal.FreeHGlobal(pOut); }
            }
            finally { ClosePrinter(hPrinter); }
        }
        catch (Exception ex) { MessageBox.Show($"Não foi possível abrir as configurações da impressora:\n{ex.Message}", "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string pDeviceName, IntPtr pDevModeOutput, IntPtr pDevModeInput, int fMode);

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        try { _server?.Dispose(); } catch { }
    }

    private void AtualizarPapelDoTicket(PrintTicket t)
    {
        // PageMediaSize.Width/Height vêm em DIPs (1/96"). Normaliza retrato (L <= A).
        if (t.PageMediaSize?.Width is double w and > 0 && t.PageMediaSize?.Height is double h and > 0)
            _papelRetrato = new Size(Math.Min(w, h), Math.Max(w, h));
    }

    // ---- eventos dos controles -> reprograma a prévia ----
    private void Opcao_Alterada(object sender, RoutedEventArgs e) => AgendarPrevia();
    private void Opcao_Alterada(object sender, TextChangedEventArgs e) => AgendarPrevia();

    private void Livreto_Alterado(object sender, RoutedEventArgs e)
    {
        bool livreto = ChkLivreto.IsChecked == true;
        PainelNUp.IsEnabled = !livreto; // livreto é sempre 2-up
        PainelOrdem.IsEnabled = !livreto;
        AgendarPrevia();
    }

    private void Escala_Alterada(object sender, RoutedEventArgs e)
    {
        // Um segmento (Ajustar/Real/Reduzir) foi marcado -> desliga a escala percentual.
        _percentAtivo = false;
        DestacarPercent(false);
        AgendarPrevia();
    }

    private void Percent_Ativar(object sender, RoutedEventArgs e) { if (_carregado) AtivarPercent(); }
    private void Percent_Digitou(object sender, TextChangedEventArgs e) { if (_carregado) { AtivarPercent(); AgendarPrevia(); } }

    private void AtivarPercent()
    {
        if (_percentAtivo) return;
        _percentAtivo = true;
        EscAjustar.IsChecked = false; EscReal.IsChecked = false; EscReduzir.IsChecked = false; // desmarca o grupo
        DestacarPercent(true);
        AgendarPrevia();
    }

    private void DestacarPercent(bool ativo)
    {
        if (BordaPercent is null) return;
        BordaPercent.BorderBrush = (Brush)FindResource(ativo ? "Cor.Primaria" : "Cor.Borda");
        BordaPercent.Background = ativo ? new SolidColorBrush(Color.FromArgb(0x1A, 0x4D, 0x8F, 0xD6)) : Brushes.Transparent;
        TxtPercent.Foreground = (Brush)FindResource(ativo ? "Cor.Primaria" : "Cor.TextoPrimario");
    }

    // Revisão M-4: a caixa vazia mostra a dica em cor neutra até o usuário digitar ou sair dela; só então o
    // erro fica vermelho. Imprimir continua desabilitado com a caixa vazia de qualquer jeito.
    private bool _paginasTocadas;

    private void Paginas_Digitou(object sender, TextChangedEventArgs e)
    {
        if (!_carregado) return;
        _paginasTocadas = true;
        AgendarPrevia();
    }

    private void Paginas_SaiuDaCaixa(object sender, RoutedEventArgs e)
    {
        if (!_carregado || _paginasTocadas) return;
        _paginasTocadas = true;
        AtualizarSelecao();
    }

    // Revisão I-4: Cópias muda só o resumo — sem refazer a prévia (re-render do documento) nem voltar à folha 1.
    private void Copias_Alteradas(object sender, TextChangedEventArgs e)
    {
        if (_carregado) AtualizarSelecao();
    }

    /// Testes: há uma prévia agendada no debounce.
    internal bool PreviaAgendada => _debounce.IsEnabled;

    private void Paginas_Alterado(object sender, RoutedEventArgs e)
    {
        if (!_carregado) return;
        AgendarPrevia();
        if (RadPersonalizado.IsChecked == true && IsLoaded) { TxtPaginas.Focus(); TxtPaginas.SelectAll(); }
    }

    // ---- bloco Páginas ----
    /// Páginas que serão impressas (0-based, ordem de impressão) — vazio enquanto a entrada é inválida.
    internal IReadOnlyList<int> PaginasSelecionadas => _selecao.Paginas;

    /// Páginas-fonte (0-based) da folha à vista na prévia, na ordem das células (-1 = branca do livreto).
    internal IReadOnlyList<int> PaginasDaPrevia { get; private set; } = [];

    /// Testes: roda a prévia já (sem esperar o debounce).
    internal void AtualizarPreviaAgora() { _debounce.Stop(); AtualizarPrevia(); }

    private ModoPaginas LerModo() =>
        RadAtual.IsChecked == true ? ModoPaginas.Atual
        : RadPersonalizado.IsChecked == true ? ModoPaginas.Personalizado
        : ModoPaginas.Todas;

    private Paridade LerParidade() =>
        RadImpares.IsChecked == true ? Paridade.Impares
        : RadPares.IsChecked == true ? Paridade.Pares
        : Paridade.Ambas;

    private int LerCopias() => int.TryParse(TxtCopias.Text, out var c) ? Math.Clamp(c, 1, 999) : 1;

    /// Resolve o bloco Páginas NA HORA (sem debounce): mensagem sob a caixa, botões e resumo respondem a
    /// cada tecla; só a prévia (render) espera o debounce.
    private void AtualizarSelecao()
    {
        var modo = LerModo();
        // Revisão M-3: Ímpares/Pares não fazem sentido para UMA página — desligados (a escolha fica guardada
        // e volta a valer ao sair de "Página atual").
        PainelParidade.IsEnabled = modo != ModoPaginas.Atual;
        var paridade = modo == ModoPaginas.Atual ? Paridade.Ambas : LerParidade();
        _selecao = SelecaoPaginas.Resolver(modo, TxtPaginas.Text, paridade, _totalPaginas, _paginaAtual ?? 0);

        TxtPaginas.Visibility = modo == ModoPaginas.Personalizado ? Visibility.Visible : Visibility.Collapsed;
        string erroAnterior = TxtErroPaginas.Text;
        TxtErroPaginas.Text = _selecao.Erro ?? "";
        TxtErroPaginas.Visibility = _selecao.Valido ? Visibility.Collapsed : Visibility.Visible;
        bool soDica = modo == ModoPaginas.Personalizado && !_paginasTocadas && string.IsNullOrWhiteSpace(TxtPaginas.Text);
        TxtErroPaginas.SetResourceReference(TextBlock.ForegroundProperty, soDica ? "Cor.TextoSecundario" : "Cor.Erro");
        // Revisão M-12: leitor de tela anuncia a mensagem nova (LiveSetting=Polite na XAML).
        if (!_selecao.Valido && TxtErroPaginas.Text != erroAnterior)
            System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(TxtErroPaginas)
                ?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        BtnImprimir.IsEnabled = _selecao.Valido;
        BtnSalvarPdf.IsEnabled = _selecao.Valido;

        var layout = LerLayout();
        bool variasPorFolha = layout.Livreto || layout.NUp > 1;
        int folhas = ImposedPrintPaginator.ContarFolhas(_selecao.Paginas.Count, layout);
        LblResumo.Text = SelecaoPaginas.Resumo(_selecao.Paginas.Count, folhas, variasPorFolha, LerCopias(), layout.Livreto);
        LblResumo.Visibility = _selecao.Valido ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AgendarPrevia()
    {
        if (!_carregado) return;
        AtualizarSelecao();
        _folha = 0;          // qualquer mudança de opção volta pra 1ª folha
        _ajustarZoom = true; // ...e a folha sempre volta AJUSTADA à janela
        _debounce.Stop();
        _debounce.Start();
    }

    // ---- leitura dos controles ----
    private LayoutImpressao LerLayout()
    {
        bool livreto = ChkLivreto.IsChecked == true;
        int nUp = NUp16.IsChecked == true ? 16 : NUp9.IsChecked == true ? 9 : NUp6.IsChecked == true ? 6
                : NUp4.IsChecked == true ? 4 : NUp2.IsChecked == true ? 2 : 1;
        var escala = _percentAtivo ? EscalaModo.Percentual
                   : EscReal.IsChecked == true ? EscalaModo.TamanhoReal
                   : EscReduzir.IsChecked == true ? EscalaModo.Reduzir
                   : EscalaModo.Ajustar;
        double pct = double.TryParse(TxtPercent.Text, out var p) ? Math.Clamp(p, 1, 1000) : 100;
        bool multiPorFolha = livreto || nUp > 1;
        return new LayoutImpressao
        {
            NUp = nUp,
            Ordem = OrdemV.IsChecked == true ? OrdemNup.Vertical : OrdemNup.Horizontal,
            Livreto = livreto,
            Escala = escala,
            Percentual = pct,
            Orientacao = OrientacaoModo.Auto, // rotação de página dentro da célula é sempre automática
            EspacamentoPt = multiPorFolha ? 8 : 0, // gutter (em DIPs, mesma unidade da folha)
            Borda = ChkBorda.IsChecked == true,
        };
    }

    private bool FolhaPaisagem()
    {
        if (ChkLivreto.IsChecked == true) return true;      // livreto é sempre paisagem (2-up)
        if (OriPaisagem.IsChecked == true) return true;
        return false;                                        // Retrato e Automática = retrato
    }

    private Size TamanhoFolha()
    {
        double menor = _papelRetrato.Width, maior = _papelRetrato.Height;
        return FolhaPaisagem() ? new Size(maior, menor) : new Size(menor, maior);
    }

    // ---- prévia ----
    private void AtualizarPrevia()
    {
        var folhaSize = TamanhoFolha();
        if (!_selecao.Valido || _selecao.Paginas.Count == 0)
        {
            ImgPreview.Source = null; PaginasDaPrevia = [];
            LblFolha.Text = "Nada a imprimir"; BtnAnterior.IsEnabled = BtnProxima.IsEnabled = false;
            return;
        }

        // A prévia mostra SÓ as páginas escolhidas, na ordem de impressão (mesmo paginador do Imprimir).
        var pag = CriarPaginador(96);
        try
        {
            int total = pag.PageCount;
            if (total <= 0) { ImgPreview.Source = null; PaginasDaPrevia = []; LblFolha.Text = "Nada a imprimir"; BtnAnterior.IsEnabled = BtnProxima.IsEnabled = false; return; }
            _folha = Math.Clamp(_folha, 0, total - 1);
            PaginasDaPrevia = pag.PaginasDaFolha(_folha);

            var page = pag.GetPage(_folha);
            var rtb = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(folhaSize.Width)),
                Math.Max(1, (int)Math.Ceiling(folhaSize.Height)), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(page.Visual);
            rtb.Freeze();
            ImgPreview.Source = rtb;
            _folhaAtualSize = folhaSize;
            AplicarZoom();

            // Livreto: cada "folha" do paginador é um LADO (frente/verso) — mesmo termo do resumo (revisão M-1).
            LblFolha.Text = $"{(ChkLivreto.IsChecked == true ? "Lado" : "Folha")} {_folha + 1} de {total}";
            BtnAnterior.IsEnabled = _folha > 0;
            BtnProxima.IsEnabled = _folha < total - 1;
        }
        catch (Exception ex) { Diag(ex); }
        finally { PendingDisposals.Enqueue(pag.Dispose); }
    }

    private void FolhaAnterior_Click(object sender, RoutedEventArgs e) { if (_folha > 0) { _folha--; AtualizarPrevia(); } }
    private void FolhaProxima_Click(object sender, RoutedEventArgs e) { _folha++; AtualizarPrevia(); }

    // ---- zoom da prévia ----
    private void AplicarZoom()
    {
        if (_folhaAtualSize.Width <= 0) return;
        if (_ajustarZoom) _zoom = CalcularFit();
        ImgPreview.Width = _folhaAtualSize.Width * _zoom;
        ImgPreview.Height = _folhaAtualSize.Height * _zoom;
        LblZoom.Text = $"{Math.Round(_zoom * 100)}%";
    }

    private double CalcularFit()
    {
        double vw = PreviewScroll.ViewportWidth, vh = PreviewScroll.ViewportHeight;
        if (vw <= 1 || vh <= 1 || _folhaAtualSize.Width <= 0 || _folhaAtualSize.Height <= 0) return _zoom > 0 ? _zoom : 0.5;
        double margem = 28; // respiro (margem do papel + barras de rolagem)
        double z = Math.Min((vw - margem) / _folhaAtualSize.Width, (vh - margem) / _folhaAtualSize.Height);
        return Math.Clamp(z, 0.05, 5);
    }

    private void AplicarZoomManual(double novo)
    {
        _ajustarZoom = false;
        _zoom = Math.Clamp(novo, 0.05, 5);
        AplicarZoom();
    }

    private void ZoomMenos_Click(object sender, RoutedEventArgs e) => AplicarZoomManual(_zoom / 1.2);
    private void ZoomMais_Click(object sender, RoutedEventArgs e) => AplicarZoomManual(_zoom * 1.2);
    private void ZoomAjustar_Click(object sender, RoutedEventArgs e) { _ajustarZoom = true; AplicarZoom(); }

    private void Preview_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return; // sem Ctrl: rolagem normal do ScrollViewer
        e.Handled = true;
        AplicarZoomManual(e.Delta > 0 ? _zoom * 1.15 : _zoom / 1.15);
    }

    private void PreviewScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_ajustarZoom) AplicarZoom();
    }

    private void Imprimir_Click(object sender, RoutedEventArgs e)
    {
        AtualizarSelecao();
        if (!_selecao.Valido) return; // botão já fica desabilitado; defesa contra Enter/atalho
        int copias = LerCopias();

        try
        {
            var pd = new PrintDialog();
            if (_queue is not null) pd.PrintQueue = _queue;
            var ticket = _ticket;
            ticket.CopyCount = copias;
            ticket.PageOrientation = FolhaPaisagem() ? PageOrientation.Landscape : PageOrientation.Portrait;
            pd.PrintTicket = ticket;

            double dpi = PrintService.ResolveDpi(ticket);
            var pag = CriarPaginador(dpi);
            try { pd.PrintDocument(pag, _titulo); }
            finally { PendingDisposals.Enqueue(pag.Dispose); }
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível imprimir:\n{ex.Message}", "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- salvar como PDF (imposição aplicada ao documento, não só impressão) ----
    /// Paginador da seleção atual sobre o snapshot da abertura, no papel atual — o MESMO para a prévia (96 dpi)
    /// e a impressão (dpi da impressora).
    internal ImposedPrintPaginator CriarPaginador(double dpi)
    {
        var pag = ImposedPrintPaginator.ParaPaginas(_snapshot, LerLayout(), dpi, _selecao.Paginas);
        pag.PageSize = TamanhoFolha();
        return pag;
    }

    /// Testes: o documento sobre o qual o diálogo trabalha.
    internal byte[] SnapshotDoDialogo => _snapshot;

    internal (List<ColocacaoFolha> col, double fw, double fh) CalcularColocacoesPdf()
    {
        var folhaDip = TamanhoFolha();
        double fw = folhaDip.Width * 72.0 / 96.0, fh = folhaDip.Height * 72.0 / 96.0; // DIP -> pt (unidade do PDF)
        // Revisão I-3: o MESMO paginador da prévia/impressão faz a imposição (em pt) — uma implementação só.
        var pag = CriarPaginador(72);
        try { return (pag.ColocacoesPdf(fw, fh).ToList(), fw, fh); }
        finally { PendingDisposals.Enqueue(pag.Dispose); }
    }

    /// PDF com senha: o arquivo imposto mantém a senha do original.
    internal byte[] GerarPdfImposto(List<ColocacaoFolha> col, double fw, double fh) =>
        _session.ComProtecao(PdfEditorFactory.Create().ImporEmFolhas(_snapshot, col, fw, fh));

    private void SalvarPdf_Click(object sender, RoutedEventArgs e)
    {
        AtualizarSelecao();
        if (!_selecao.Valido) return;
        try
        {
            var (col, fw, fh) = CalcularColocacoesPdf();
            if (col.Count == 0) { MessageBox.Show("Não há páginas para impor.", "mPDF", MessageBoxButton.OK, MessageBoxImage.Information); return; }

            var bytes = GerarPdfImposto(col, fw, fh);

            var nome = _session.FileName;
            var baseNome = string.IsNullOrEmpty(nome) ? "documento" : Path.GetFileNameWithoutExtension(nome);
            var caminho = new FileDialogService().PickPdfToSave($"{baseNome} (imposto).pdf");
            if (caminho is null) return;
            File.WriteAllBytes(caminho, bytes);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível gerar o PDF:\n{ex.Message}", "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private static void Diag(Exception _) { /* prévia é best-effort: uma falha de render não derruba o diálogo */ }
}
