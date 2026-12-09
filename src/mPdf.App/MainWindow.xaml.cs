using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents; // PendingDisposals mora aqui desde a Task 3 do Plano 3a (ver doc XML da classe)

namespace mPdf.App;

public partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    /// Task 5 (plano 2026-10-17): arrastar arquivos do Explorer para QUALQUER ponto da janela (inclusive a área do
    /// documento aberto) abre todos os suportados — mesma ponte da tela de boas-vindas (`ArquivosArrastados`).
    private void Window_DragOver(object sender, DragEventArgs e) => Views.ArquivosArrastados.AoArrastarPorCima(e);

    private async void Window_Drop(object sender, DragEventArgs e) => await Views.ArquivosArrastados.AoSoltarAsync(e, DataContext);

    public MainWindow() : this(null) { }

    /// Faixa do convite visível: dispara LiveRegionChanged no texto (AutomationProperties.LiveSetting=Polite no XAML).
    private void AnunciarConvite()
    {
        try
        {
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(ConviteLeitorPadraoTexto);
            peer?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        catch (Exception ex) { CrashLog.Append(ex); }
    }

    /// Digitalizar (Tarefa 5): sondas/testes injetam um `MainViewModel` com fakes (ex.: o diálogo de digitalização)
    /// para provar a fiação REAL da janela (botões, atalhos). Produção usa o construtor sem argumentos.
    internal MainWindow(MainViewModel? viewModel)
    {
        InitializeComponent();
        // Barra de título NATIVA: a cor do caption (claro/escuro) segue o modo de app do WINDOWS —
        // aplicada no SourceInitialized (antes da 1ª pintura) e reaplicada ao vivo na troca de tema do
        // SO. Melhor-esforço: qualquer falha nativa é ignorada (ver TemaBarraTituloNativa).
        TemaBarraTituloNativa.Conectar(this);
        // v2.22.0 (revisão M9): a faixa do convite surge sem o leitor de tela saber — anuncia ao aparecer (região viva).
        ConviteLeitorPadraoBanner.IsVisibleChanged += (_, e) => { if (e.NewValue is true) AnunciarConvite(); };
        // Rider (revisão pós-Task 4, Plano 3a): varredura best-effort de pastas ÓRFÃS de undo/redo
        // (%TEMP%\mPDF\undo-*, mais de 24h) deixadas por sessões que crasharam/perderam energia antes
        // do Dispose rodar — ver doc XML de DocumentSession.SweepOrphanUndoSpillDirectories. try/catch
        // aqui é redundante com o try/catch INTERNO do método (que já nunca lança), mas documenta a
        // garantia no PRÓPRIO call site: uma falha de limpeza JAMAIS pode impedir a janela de abrir.
        try { DocumentSession.SweepOrphanUndoSpillDirectories(); }
        catch { /* melhor esforço — nunca pode impedir a janela de abrir */ }
        // Task 2 (Plano 7, fix Important 1 pós-revisão): MESMO raciocínio/MESMO try-catch acima, agora
        // também pros PDFs temporários de imagem convertida (%TEMP%\mPDF\open-*, mais de 24h) deixados
        // por MainViewModel.OpenConvertedAsNewDocument quando o usuário nunca dá "Salvar como" (ou o app
        // crasha/fecha antes), e (Digitalizar T3) as pastas scan-* do scanner — ver doc XML de
        // DocumentSession.SweepOrphanConvertedImageDirectories.
        try { DocumentSession.SweepOrphanConvertedImageDirectories(); }
        catch { /* melhor esforço — nunca pode impedir a janela de abrir */ }
        ViewModel = viewModel ?? new MainViewModel(new FileDialogService());
        DataContext = ViewModel;
        InputBindings.Add(new KeyBinding(ViewModel.OpenFileCommand, Key.O, ModifierKeys.Control));
        // Ctrl+S salva a aba ATIVA (Task 3, Plano 3a) — SaveCommand já tem CanExecute (documento
        // limpo/nenhum documento, o KeyBinding simplesmente não dispara nada, mesmo comportamento do
        // botão desabilitado).
        InputBindings.Add(new KeyBinding(ViewModel.SaveCommand, Key.S, ModifierKeys.Control));
        // Ctrl+Shift+S = "Salvar como" (salvar uma cópia em outro local) — SaveAsCommand já tem CanExecute
        // (sem documento / edição em curso, o KeyBinding não dispara, igual ao botão desabilitado).
        InputBindings.Add(new KeyBinding(ViewModel.SaveAsCommand, Key.S, ModifierKeys.Control | ModifierKeys.Shift));
        // Ctrl+P imprime a aba ATIVA (Task 8) — PrintCommand já tem CanExecute (sem documento, o
        // KeyBinding simplesmente não dispara nada, mesmo comportamento do botão desabilitado).
        InputBindings.Add(new KeyBinding(ViewModel.PrintCommand, Key.P, ModifierKeys.Control));
        // Ctrl+Shift+D = Digitalizar (Tarefa 5) — livre (nenhum outro atalho de D); o atalho GLOBAL do modo rápido
        // (Tarefa 6) é outro, Ctrl+Alt+D. DigitalizarCommand tem CanExecute (diálogo já aberto -> não dispara).
        InputBindings.Add(new KeyBinding(ViewModel.DigitalizarCommand, Key.D, ModifierKeys.Control | ModifierKeys.Shift));
        // Ctrl+C copia o texto selecionado (Task 3). Cada DocumentViewModel guarda sua PRÓPRIA
        // seleção (_pageWithSelection); o atalho só lê a do documento da aba ATIVA
        // (ViewModel.SelectedDocument) — é assim que trocar de aba naturalmente copia a seleção
        // daquela aba, sem precisar limpar a seleção das abas inativas.
        // Nota (Task 5): com foco no TextBox da busca e NADA selecionado nele, o TextBox não marca o
        // evento como tratado (Ctrl+C sem seleção não copia nada) — o KeyBinding da Window abaixo
        // ainda recebe o evento na borbulha e copia a seleção do PDF normalmente; comportamento aceito.
        // Task 4 (SDD desenho-caixa-melhorias): Ctrl+C agora tem 2 caminhos — decisão de produto
        // documentada no brief: ANOTAÇÃO selecionada tem PRIORIDADE sobre seleção de texto (mesmo
        // documento, `SelectedDocument.SelectedAnnotation != null` -> `CopyAnnotationCommand`; senão o
        // copiar-de-TEXTO de sempre, `CopySelectedText`). `CopyOrCopySelectedText` decide qual dos 2 —
        // wiring FINO por construção (o roteamento em si é só uma checagem de campo + `if/else`, toda a
        // LÓGICA de cópia/clone vive no comando testável do VM, ver `DocumentViewModel.CopyAnnotation`).
        InputBindings.Add(new KeyBinding(new RelayCommand(CopyOrCopySelectedText), Key.C, ModifierKeys.Control));
        // Task 4 (SDD desenho-caixa-melhorias): Ctrl+V cola a anotação do clipboard INTERNO (não há
        // "colar texto" nesta versão do app — nenhuma edição de texto de documento existe pra colar em
        // cima —, então V é só pra anotação). `PasteAnnotationCommand` já tem seu PRÓPRIO CanExecute
        // (clipboard vazio/documento assinado/edição em voo -> não dispara, mesmo padrão de
        // Undo/Redo acima) — o wrapper só resolve QUAL documento (aba ATIVA), mesma técnica.
        InputBindings.Add(new KeyBinding(new RelayCommand(PasteAnnotation), Key.V, ModifierKeys.Control));
        // Ctrl+F abre/foca a barra de busca (Task 5) da aba ATIVA — mesma lógica de "sempre a aba
        // corrente" do Ctrl+C acima.
        InputBindings.Add(new KeyBinding(new RelayCommand(OpenSearch), Key.F, ModifierKeys.Control));
        // Ctrl+G = "Ir para a página" (campo da barra superior, aba ATIVA) — livre: nenhum outro atalho usa G.
        // O atalho global da Digitalização rápida não pode ser Ctrl+G (nem outro atalho desta janela): a captura
        // recusa (AtalhoTeclado.AtalhosDoApp), senão o Windows consumiria a tecla antes do mPDF.
        InputBindings.Add(new KeyBinding(new RelayCommand(FocarIrParaPagina), Key.G, ModifierKeys.Control));
        // Ctrl+Z/Ctrl+Y desfazem/refazem na aba ATIVA (Task 4, Plano 3a) — UndoCommand/RedoCommand
        // vivem no DocumentViewModel (pilha de undo/redo é POR DOCUMENTO), então não dá pra fazer
        // `new KeyBinding(ViewModel.SelectedDocument.UndoCommand, ...)` uma vez só no construtor
        // (SelectedDocument muda ao trocar de aba, e pode ser null ao abrir a janela) — mesma técnica
        // de wrapper já usada por Ctrl+C/Ctrl+F acima: lê ViewModel.SelectedDocument NA HORA do atalho.
        InputBindings.Add(new KeyBinding(new RelayCommand(Undo), Key.Z, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(Redo), Key.Y, ModifierKeys.Control));
        // Delete = excluir a anotação SELECIONADA (Fix v2.12.2). NÃO é um KeyBinding (sem modificador,
        // ele "comeria" o Delete de qualquer TextBox); é um PreviewKeyDown de JANELA — dispara com
        // qualquer foco (o handler do viewer só disparava com o foco DENTRO do PageList, o que raramente
        // acontece ao selecionar anotação com o mouse -> Delete não funcionava sem o botão "Excluir").
        // Guarda: se o foco está numa caixa de texto (busca, edição de FreeText), deixa o Delete apagar
        // texto normalmente; só apaga a anotação fora desse caso.
        PreviewKeyDown += OnWindowPreviewKeyDown;
        // Clique na miniatura (Task 6) rola o viewer da aba ATIVA até a página — ThumbnailsRail.DataContext
        // é o MESMO SelectedDocument da aba corrente (ver MainWindow.xaml), então não há ambiguidade de
        // "qual aba" aqui, diferente de CopySelectedText/OpenSearch que leem o VM antes de agir.
        ThumbnailsRail.ThumbnailClicked += pageIndex => CurrentViewer()?.ScrollToPage(pageIndex);
        // Ir para a página: Esc no campo devolve o foco ao documento; o layout responsivo da barra
        // superior é recalculado sempre que a barra, um dos grupos ou o próprio navegador mudam de tamanho.
        NavegadorPagina.DevolverFocoAoDocumento += DevolverFocoAoDocumento;
        NavegadorPaginaFlutuante.DevolverFocoAoDocumento += () => { IrParaPaginaPopup.IsOpen = false; DevolverFocoAoDocumento(); };
        NavegadorPaginaFlutuante.Confirmado += () => { IrParaPaginaPopup.IsOpen = false; DevolverFocoAoDocumento(); };
        CommandBarGrid.SizeChanged += (_, _) => AjustarBarraSuperior();
        CommandBarLeft.SizeChanged += (_, _) => AjustarBarraSuperior();
        CommandBarRight.SizeChanged += (_, _) => AjustarBarraSuperior();
        NavegadorPagina.RotuloTotal.SizeChanged += (_, _) => AjustarBarraSuperior();
        NavegadorPagina.IsVisibleChanged += (_, _) => AjustarBarraSuperior();
    }

    private void FocarIrParaPagina()
    {
        if (ViewModel.SelectedDocument is null) return;
        // Não rouba o foco de outra caixa de texto (busca, edição de texto no leitor): Ctrl+G ali não faz nada.
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase caixa
            && caixa != NavegadorPagina.Campo && caixa != NavegadorPaginaFlutuante.Campo) return;
        if (NavegadorPagina.FocarESelecionar()) return;
        if (NavegadorPagina.Campo.IsVisible) return;
        // O campo da barra não cabe (janela estreita): campo flutuante logo abaixo da barra.
        IrParaPaginaPopup.IsOpen = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
            () => NavegadorPaginaFlutuante.FocarESelecionar());
    }

    private void DevolverFocoAoDocumento()
    {
        if (CurrentViewer() is { IsVisible: true } leitor) leitor.PageList.Focus();
        else Keyboard.ClearFocus();
    }

    // Largura do rótulo "Assinar em lote" (+ margem), lembrada enquanto ele está visível: com o rótulo
    // recolhido, o grupo esquerdo "cheio" é o atual + isto.
    private double _larguraRotuloLote;

    /// Ir para a página: a barra superior é cheia (na largura de projeto, 1200px, sobram ~35px entre os
    /// grupos). Escolhe quanto do navegador cabe no espaço do meio — ver `NavegadorPaginaLayout`.
    private void AjustarBarraSuperior()
    {
        if (RotuloAssinarEmLote.Visibility == Visibility.Visible && RotuloAssinarEmLote.ActualWidth > 0)
            _larguraRotuloLote = RotuloAssinarEmLote.ActualWidth + RotuloAssinarEmLote.Margin.Left + RotuloAssinarEmLote.Margin.Right;

        if (NavegadorPagina.Visibility != Visibility.Visible)
        {
            RotuloAssinarEmLote.Visibility = Visibility.Visible;
            return;
        }

        double esquerdaCheia = CommandBarLeft.ActualWidth
            + (RotuloAssinarEmLote.Visibility == Visibility.Visible ? 0 : _larguraRotuloLote);
        double livre = CommandBarGrid.ActualWidth - esquerdaCheia - CommandBarRight.ActualWidth;
        var (nivel, recolherRotulo, cabe) = Views.NavegadorPaginaLayout.Escolher(livre,
            NavegadorPagina.LarguraNecessaria(Views.NivelNavegador.Completo),
            NavegadorPagina.LarguraNecessaria(Views.NivelNavegador.SemExtremos),
            NavegadorPagina.LarguraNecessaria(Views.NivelNavegador.SoCampo),
            _larguraRotuloLote);
        NavegadorPagina.AplicarNivel(nivel);
        NavegadorPagina.Oculto = !cabe;
        RotuloAssinarEmLote.Visibility = recolherRotulo ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSearch()
    {
        if (ViewModel.SelectedDocument is not { } doc) return;
        doc.Search.IsOpen = true;
        CurrentViewer()?.FocusSearchBar();
    }

    private void CopySelectedText()
    {
        if (ViewModel.SelectedDocument?.SelectedText is not { Length: > 0 } text) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { /* clipboard preso por outro app — não derrubar o app por causa de uma cópia */ }
    }

    /// Task 4 (SDD desenho-caixa-melhorias): roteamento do Ctrl+C — ver doc XML do KeyBinding acima.
    /// Anotação selecionada (e não-ImageStamp — `CopyAnnotationCommand.CanExecute` já filtra isso)
    /// vence; senão cai pro `CopySelectedText` de sempre. `CanExecute(null)` (não `Execute` direto):
    /// mesmo cuidado de `Undo`/`Redo` acima — sem seleção de anotação válida o comando simplesmente não
    /// dispara (no-op), nunca lança.
    // Fix v2.12.2: Delete apaga a anotação selecionada, com qualquer foco (ver comentário no construtor).
    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Delete) return;
        // Foco numa caixa de texto (busca / edição de FreeText) -> deixa o Delete apagar o texto.
        if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        var doc = ViewModel.SelectedDocument;
        if (doc?.SelectedAnnotation is not null && doc.DeleteSelectedAnnotationCommand.CanExecute(null))
        {
            doc.DeleteSelectedAnnotationCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void CopyOrCopySelectedText()
    {
        if (ViewModel.SelectedDocument?.SelectedAnnotation is not null
            && ViewModel.SelectedDocument.CopyAnnotationCommand.CanExecute(null))
        {
            ViewModel.SelectedDocument.CopyAnnotationCommand.Execute(null);
            return;
        }
        CopySelectedText();
    }

    /// Task 4 (SDD desenho-caixa-melhorias): roteamento do Ctrl+V — ver doc XML do KeyBinding acima.
    private void PasteAnnotation()
    {
        if (ViewModel.SelectedDocument?.PasteAnnotationCommand is { } cmd && cmd.CanExecute(null))
            cmd.Execute(null);
    }

    // Task 4 (Plano 3a): CanExecute checado explicitamente aqui — o RelayCommand do KeyBinding em si
    // (`new RelayCommand(Undo)`) não tem predicado próprio, então SEMPRE "dispara" ao apertar Ctrl+Z;
    // é este guard que faz o atalho respeitar o mesmo CanUndo do botão ↶ da toolbar (sem documento, ou
    // documento sem histórico de undo, o atalho simplesmente não faz nada — mesmo comportamento de um
    // botão desabilitado).
    private void Undo()
    {
        if (ViewModel.SelectedDocument?.UndoCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    private void Redo()
    {
        if (ViewModel.SelectedDocument?.RedoCommand is { } cmd && cmd.CanExecute(null)) cmd.Execute(null);
    }

    // I3 (revisão pós-Task 3, Plano 3a): fechar a JANELA inteira (✕ da barra de título, Alt+F4) tinha
    // o MESMO risco de perda de dados que fechar uma aba (CloseDocument já perguntava; a janela não).
    // ConfirmCloseAll pergunta via o MESMO IConfirmCloseService (por aba com UM pendente; com mais de um,
    // validação 6b, UMA pergunta "Salvar todos… / Descartar todos / Cancelar"); qualquer
    // recusa (Cancelar, ou Salvar que falha) cancela o fechamento da janela inteira — e.Cancel=true
    // PÁRA aqui, ANTES de OnClosed rodar, então nenhum documento é descartado nesse caso.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_semPerguntar && !ViewModel.ConfirmCloseAll())
        {
            e.Cancel = true;
            _fecharDeVerdade = false;
            return;
        }
        // Digitalizar (Tarefa 6): com "Iniciar com o Windows" ligado, fechar ESCONDE — as abas fecham (os pendentes já
        // foram resolvidos acima) e o mPDF continua no ícone da bandeja. "Sair" no menu do ícone fecha de verdade.
        if (!_fecharDeVerdade && EsconderAoFechar?.Invoke() == true)
        {
            e.Cancel = true;
            ViewModel.DescartarTodosDocumentos();
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    /// Digitalizar (Tarefa 6): consultado a cada fechamento (a opção pode mudar com o app aberto). true = esconder.
    /// Null (testes, instância sem bandeja) = fechar normalmente.
    public Func<bool>? EsconderAoFechar { get; set; }

    private bool _fecharDeVerdade, _fechada, _semPerguntar;

    /// "Sair" do menu do ícone: fecha mesmo com a bandeja ligada. false = o usuário cancelou (a janela continua).
    /// `semPerguntar` (revisão final I2/C1): quem chama JÁ resolveu os documentos pendentes (SaidaDoApp pergunta antes
    /// de encerrar a Digitalização rápida; o pedido do instalador só fecha sem pendências) — não pergunta de novo.
    public bool FecharDeVerdade(bool semPerguntar = false)
    {
        if (_fechada) return true;
        _fecharDeVerdade = true;
        _semPerguntar = semPerguntar;
        try { Close(); }
        finally { _fecharDeVerdade = false; _semPerguntar = false; }
        return _fechada;
    }

    protected override void OnClosed(EventArgs e)
    {
        _fechada = true;
        foreach (var doc in ViewModel.Documents.ToArray())
            doc.Dispose();
        // Drena os descartes de sessão descarregados p/ thread-pool (ver PendingDisposals) antes
        // de deixar o processo morrer — teardown nativo do PDFium correndo durante o exit do
        // processo causa access violation. Limitado no tempo: nunca trava o encerramento.
        try { PendingDisposals.WaitAll(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { /* descarte faltoso não pode mascarar o encerramento/falha real; já estamos desligando */ }
        base.OnClosed(e);
    }

    private Views.PdfViewerControl? CurrentViewer()
    {
        // HIPÓTESE de implementação: achar o PdfViewerControl do item selecionado no visual tree.
        // Alternativa mais simples se falhar: guardar referência no Loaded do controle.
        if (Tabs.SelectedItem is null) return null;
        return FindDescendant<Views.PdfViewerControl>(Tabs);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t) return t;
            if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }

    private void FitWidth_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewer() is { } v && ViewModel.SelectedDocument is { } d) d.FitWidth(v.ViewportWidth);
    }

    private void FitPage_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentViewer() is { } v && ViewModel.SelectedDocument is { } d) d.FitPage(v.ViewportWidth, v.ViewportHeight);
    }

    // ═══════════════════ Plano 14 (Task 2): gestão de janela (title bar custom) ═══════════════════

    private void SearchButton_Click(object sender, RoutedEventArgs e) => OpenSearch();

    // Plano 16 (Task 3): fechar o popup de "Exportar" ao escolher Word/Excel (o Command do item já
    // disparou — Click e Command ambos ocorrem no clique). Sem isto o popup ficaria aberto atrás do
    // diálogo modal de exportação.
    private void ExportMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (ExportDocToggle is not null) ExportDocToggle.IsChecked = false;
    }

    // Clicar um ícone do activity rail revela o painel esquerdo (a seleção do painel em si é feita pelo
    // binding TwoWay IsChecked -> PanelTabs.SelectedIndex). ThumbnailsVisible continua sendo a flag de
    // visibilidade do painel do Plano 12 — mantida meaningful aqui.
    private void RailItem_Checked(object sender, RoutedEventArgs e) => ViewModel.ThumbnailsVisible = true;

    // Fix painel recolhível (padrão "activity bar" do VS Code): intercepta o clique ANTES do
    // RadioButton processar a marcação. Cada item do rail carrega Tag = índice do painel (ver
    // MainWindow.xaml). Dois casos do MESMO índice do painel ATIVO precisam ser tratados aqui porque
    // `RailItem_Checked` só dispara quando IsChecked MUDA de false->true — clicar um RadioButton já
    // marcado não gera Checked:
    //   1) painel ativo E visível -> recolhe (e marca Handled pra não reprocessar o clique à toa);
    //   2) painel ativo E recolhido -> reabre (IsChecked não muda, então é só aqui que isso acontece).
    // Clicar um ícone de OUTRO painel não entra em nenhum dos dois ramos: o fluxo normal segue
    // (IsChecked passa a true -> Checked troca o painel e mostra via RailItem_Checked acima).
    private void RailItem_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not RadioButton rb) return;
        if (rb.Tag is not string tagTexto || !int.TryParse(tagTexto, out int indice)) return;
        if (indice != PanelTabs.SelectedIndex) return; // outro painel: fluxo normal (Checked cuida)

        ViewModel.ThumbnailsVisible = !ViewModel.ThumbnailsVisible;
        e.Handled = true;
    }

    // Fix painel recolhível: botão discreto do cabeçalho do painel esquerdo — recolhe direto, sem
    // depender do rail (útil quando o usuário só quer mais espaço pro leitor).
    private void CollapsePanelButton_Click(object sender, RoutedEventArgs e) => ViewModel.ThumbnailsVisible = false;

    // Plano 20: o ⚙ Configurações saiu do pé do rail para a barra superior (ao lado do Sobre), onde é
    // um Button comum ligado direto a `ConfiguracoesCommand` — não precisa mais deste handler de
    // desmarcar RadioButton.

    // Plano 14 (Task 3): "Ver assinaturas" na faixa de validação — revela o painel esquerdo e seleciona
    // a aba "Assinaturas" (índice 3, mesma ordem do PanelTabs/activity rail). O binding TwoWay do rail
    // (IsChecked <-> SelectedIndex) acompanha e marca o ícone de assinaturas.
    private void VerAssinaturas_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ThumbnailsVisible = true;
        PanelTabs.SelectedIndex = 3;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Plano 23: em monitores MENORES que o tamanho de projeto (1200x800), o tamanho de RESTAURAÇÃO
        // (Normal) estourava a tela — ao restaurar, a janela ficava mais alta/larga que o monitor e a
        // barra de título (com min/max/fechar) saía POR CIMA, ficando inacessível. Clampa o tamanho Normal
        // ao work area (~92%) e recentraliza, sem tocar no estado inicial MAXIMIZADO. Assim: abre
        // maximizada (botões no topo, sempre acessíveis) E, ao restaurar, cabe na tela com os botões
        // alcançáveis. Só ENCOLHE (nunca aumenta além do projeto). WorkArea em DIPs = mesma unidade de
        // Width/Height. Como WindowState=Maximized, ajustar Width/Height/Left/Top aqui define o RestoreBounds.
        AjustarTamanhoRestauracaoParaTela();
    }

    private void AjustarTamanhoRestauracaoParaTela()
    {
        var wa = SystemParameters.WorkArea; // work area do monitor primário, em DIPs
        if (wa.Width <= 0 || wa.Height <= 0) return;

        double alvoW = System.Math.Min(Width, wa.Width * 0.92);
        double alvoH = System.Math.Min(Height, wa.Height * 0.92);
        bool mudou = false;
        if (alvoW < Width) { Width = alvoW; mudou = true; }
        if (alvoH < Height) { Height = alvoH; mudou = true; }
        if (!mudou) return; // já cabe — nada a fazer

        // recentraliza o tamanho Normal na work area (WindowStartupLocation não recentraliza após o resize)
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;
    }
}
