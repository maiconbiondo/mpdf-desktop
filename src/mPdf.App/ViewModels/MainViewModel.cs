using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.Documents;
// Task 5 (Plano 3a): 1º uso de mPdf.Editing dentro de src/mPdf.App — só o CONTRATO neutro
// (IPdfEditor/PdfEditorFactory/PdfSignedDocumentException), nunca um tipo iText (guardado por
// AgplGuardTests + PrivateAssets=compile em mPdf.Editing.csproj).
using mPdf.Editing;
// Task 5 (Plano 4): "Assinar em lote" — 1ª referência de MainViewModel a mPdf.Signing (o contrato
// neutro já usado por DocumentViewModel desde a Task 3, mesmo módulo, nenhuma referência de projeto
// nova — mPdf.App.csproj já referencia mPdf.Signing).
using mPdf.Signing;

namespace mPdf.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IFileDialogService _dialogs;
    private readonly RecentFilesStore _recent;
    // AppConfig (Task 3, Plano 3a): governa DocumentSession.Save (CriarBackup) — mesmo padrão de
    // injeção de RecentFilesStore (diretório configurável, testes nunca tocam %AppData% real).
    private readonly AppConfig _config;
    // Notificação de erro extraída num delegate injetável (Task 7): o único jeito de exercitar o
    // caminho "recente que falha ao abrir" num teste headless sem de fato abrir um MessageBox real
    // (que travaria a sessão de teste esperando um clique que nunca vem). Produção usa o default
    // (DefaultNotifyError, MessageBox de verdade); testes injetam um Action<string> que só captura
    // a mensagem. Escolha registrada: menor mudança possível — não virou uma interface/serviço
    // completo (IMessageService) porque nada mais no VM precisa notificar o usuário ainda.
    private readonly Action<string> _notifyError;
    // Prompt de fechar sujo (Task 3, Plano 3a): mesma disciplina de injeção de _notifyError —
    // produção usa MessageBoxConfirmCloseService (MessageBox de verdade), testes injetam um fake que
    // devolve uma CloseConfirmation fixa, sem travar esperando clique.
    private readonly IConfirmCloseService _confirmClose;
    // Prompt de texto de nota adesiva/caixa de texto (Task 7, Plano 3a): mesma disciplina — propagado
    // pra cada DocumentViewModel que este VM abre (1 janelinha de diálogo, 1 canal, mesmo espírito de
    // _config/_notifyError propagados em OpenPath abaixo).
    private readonly IAnnotationTextDialogService _annotationDialog;
    // Galeria de carimbos de imagem (Task 9, Plano 3a): mesma disciplina de injeção de RecentFilesStore
    // — diretório configurável, testes nunca tocam %AppData%\mPDF\carimbos real. Vive AQUI (não em
    // DocumentViewModel) porque é um recurso GLOBAL do app (compartilhado entre abas), mesmo espírito
    // de RecentFilesStore/AppConfig.
    private readonly StampGallery _stampGallery;
    // Canal de SUCESSO (Task 4, Plano 3b) — mesma disciplina de _notifyError, mas pra confirmações
    // (ex.: "N arquivos criados em X"), não falhas. Também propagado pra DocumentViewModel/
    // OrganizerViewModel (ver OpenPath abaixo) — Extrair vive no organizador, precisa do MESMO canal.
    private readonly Action<string> _notifyInfo;
    // Diálogo "Juntar documentos" (Task 4, Plano 3b) — mesma disciplina de injeção de
    // IConfirmCloseService/IAnnotationTextDialogService: produção abre uma janela WPF real
    // (Views.MergeFilesDialog), testes injetam um fake com uma lista fixa de caminhos.
    private readonly IMergeDialogService _mergeDialog;
    // Diálogo "Dividir documento" (Task 4, Plano 3b) — mesma disciplina, produção abre Views.SplitDialog.
    private readonly ISplitDialogService _splitDialog;
    // Diálogo "Assinar em lote" (Task 5, Plano 4) — mesma disciplina de injeção via UiPrompts.
    private readonly IBatchSignDialogService _batchSignDialog;
    // Catálogo de certificados (Task 5, Plano 4) — mesmo padrão de DocumentViewModel._listSigningCertificates:
    // NÃO passa pela seam UiPrompts (enumerar o repositório do Windows é read-only, sem PIN/senha, não
    // mostra UI nenhuma — ver doc XML de UiPrompts/decisão registrada na Task 3).
    private readonly Func<IReadOnlyList<SigningCertificateInfo>> _listSigningCertificates;
    // Diálogo "Sobre" (Task 2, Plano 11) — mesma disciplina de injeção via UiPrompts.
    private readonly ISobreDialogService _sobreDialog;
    // Diálogo "Configurações" (Task 2, Plano 17) — mesma disciplina de injeção via UiPrompts.
    private readonly IConfiguracoesDialogService _configuracoesDialog;
    // v2.13.0 (verbo /assinar): diálogo "Assinar" repassado a cada DocumentViewModel aberto por OpenPath.
    // null = default do próprio DocumentViewModel (UiPrompts.CreateSignDialog) — produção nunca injeta;
    // existe para testar AbrirEAssinarAsync/pipe com um diálogo FAKE (sem janela real).
    private readonly ISignDialogService? _signDialog;
    // Injetável SÓ para Merge/Split (revisão pós-Task 4, achado "Important"): as demais chamadas a
    // IPdfEditor deste VM (EditCopy) continuam usando `PdfEditorFactory.Create()` INLINE (precedente
    // original, não mexido aqui) — este campo existe especificamente para permitir testar o catch de
    // `ArgumentException` de Merge/Split com um `FakePdfEditor.ThrowOnMergeDocuments`/
    // `ThrowOnSplitByRanges`, sem precisar forçar o motor REAL a lançar (caminho hoje inalcançável em
    // uso normal — ver comentário em Merge/Split abaixo).
    private readonly IPdfEditor _editor;
    // Digitalizar (Tarefa 5): diálogo de digitalização — mesma disciplina de injeção via UiPrompts.
    private readonly IDigitalizarDialogService _digitalizarDialog;

    // Reentrância entre comandos (revisão pós-Task 7): OpenFileCommand e OpenRecentCommand podem
    // disparar pro MESMO caminho dentro da janela assíncrona de OpenAsync (ex.: usuário clica Abrir
    // e clica de novo no mesmo item de Recentes antes da 1ª abertura terminar) — o dedupe por
    // Documents só enxerga uma aba DEPOIS que ela existe; sem guarda, a 2ª chamada corre em paralelo
    // com a 1ª e as duas terminam adicionando uma aba cada. Guarda por CAMINHO em voo, não um lock
    // global: abrir dois arquivos DIFERENTES ao mesmo tempo continua permitido.
    private readonly HashSet<string> _opening = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<DocumentViewModel> Documents { get; } = [];

    /// Versão do app (ex.: "2.11.0"), mostrada ao lado do nome "mPDF" na barra de título. Lida uma
    /// vez, sem rede — mesma fonte de SobreViewModel.VersaoAtual (UpdateService.CurrentVersionText(),
    /// derivada do <Version> do csproj via AssemblyVersion).
    public string VersaoApp { get; } = UpdateService.CurrentVersionText();

    /// Título da janela (barra de título NATIVA do Windows + taskbar), na convenção do Windows:
    /// documento PRIMEIRO e "*" na frente quando há alterações não salvas —
    /// "*arquivo.pdf - mPDF {versão}"; sem aba ativa, só "mPDF {versão}". Montado de Session.FileName
    /// + IsDirty + NeedsSaveAs (NÃO do Title decorado da aba, que usa "•"); "(não salvo)" continua
    /// sinalizando o documento temporário que precisa de "Salvar como". Notificado na troca de aba
    /// (OnSelectedDocumentChanged) e sempre que o Title da aba ATIVA muda (o Title é notificado em
    /// toda mudança de IsDirty/FilePath/NeedsSaveAs — ver OnSelectedDocumentPropertyChanged).
    public string TituloJanela => SelectedDocument is { } doc
        ? $"{(doc.IsDirty ? "*" : "")}{doc.NomeExibido}{(doc.NeedsSaveAs ? " (não salvo)" : "")} - mPDF {VersaoApp}"
        : $"mPDF {VersaoApp}";

    // Task 8: PrintCommand precisa reavaliar CanExecute (botão/atalho desabilitados sem documento)
    // toda vez que a aba ativa muda — NotifyCanExecuteChangedFor dispensa chamar
    // PrintCommand.NotifyCanExecuteChanged() manualmente a cada setter. Task 3 (Plano 3a): mesma
    // dispensa agora cobre também Save/SaveAs — CanSave/CanSaveAs dependem de SelectedDocument.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PrintCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAsCommand))]
    // Task 5 (Plano 3a): EditCopyCommand.CanExecute depende de SelectedDocument.IsSignedDocument —
    // mesma dispensa de NotifyCanExecuteChanged manual usada pelos 3 comandos acima cobre a TROCA de
    // aba; OnSelectedDocumentPropertyChanged (abaixo) cobre o caso complementar (IsSignedDocument que
    // vira true DEPOIS que a aba já está selecionada, quando a checagem em background termina).
    [NotifyCanExecuteChangedFor(nameof(EditCopyCommand))]
    // Task 4 (Plano 3b): CanSplit também depende de SelectedDocument (precisa de um documento aberto).
    [NotifyCanExecuteChangedFor(nameof(SplitCommand))]
    private DocumentViewModel? selectedDocument;

    // Task 3 (Plano 3a): SaveCommand.CanExecute ("enabled when dirty") também precisa reavaliar
    // quando o documento JÁ selecionado fica sujo/limpo (Apply/Save dentro da MESMA aba) — o
    // [NotifyCanExecuteChangedFor] acima só cobre TROCA de aba. Assina/desassina o PropertyChanged
    // do DocumentViewModel corrente sempre que a seleção muda.
    partial void OnSelectedDocumentChanged(DocumentViewModel? oldValue, DocumentViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnSelectedDocumentPropertyChanged;
            // Task 2 (Plano 5): mesma disciplina de assinar/desassinar de PropertyChanged acima, mas pro
            // pino COMPARTILHADO (`Session.IsEditInFlight`) que CanSave/CanSaveAs agora compõem (ver doc
            // XML de CanSave abaixo) — um Rotate/Sign/etc. armado pelo ORGANIZADOR ou pelo leitor da aba
            // ATIVA precisa desabilitar Save/SaveAs aqui tanto quanto `OnSessionEditInFlightChanged` já
            // desabilita os comandos mutadores do próprio DocumentViewModel.
            oldValue.Session.EditInFlightChanged -= OnSelectedSessionEditInFlightChanged;
            // Task 2 (Plano 8): trocar de aba (ou fechar a aba ATIVA — CloseDocument reatribui
            // SelectedDocument, disparando este MESMO handler) com a caixa ajustável do carimbo em
            // Drawing/Adjusting na aba ANTIGA cancela a colocação — mesmo contrato de Esc/botão/troca de
            // ferramenta (CancelStampBox, Task 1/2); Task 1 deixou "troca de documento" registrado como
            // escopo futuro (o gesto de mouse só é alcançável na aba VISÍVEL, então uma colocação nunca
            // fica "presa" numa aba em segundo plano — reseta ANTES de a aba sair de vista, não depois).
            // CancelStampBox() é idempotente/seguro mesmo quando não há nada em andamento.
            oldValue.CancelStampBox();
        }
        if (newValue is not null)
        {
            newValue.PropertyChanged += OnSelectedDocumentPropertyChanged;
            newValue.Session.EditInFlightChanged += OnSelectedSessionEditInFlightChanged;
        }
        // Painel de miniaturas OCULTO por padrão (decisão do usuário 2026-09-01: mais espaço pra
        // página em projetos grandes; quem quiser ver as miniaturas clica no ícone do rail). Abrir um
        // documento NÃO revela mais o painel automaticamente — o estado só muda por ação explícita do
        // usuário (clicar no ícone do rail ou no botão de recolher do cabeçalho).
        OnPropertyChanged(nameof(TituloJanela));
    }

    private void OnSelectedDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.IsDirty) or nameof(DocumentViewModel.NeedsSaveAs)) SaveCommand.NotifyCanExecuteChanged();
        if (e.PropertyName == nameof(DocumentViewModel.Title)) OnPropertyChanged(nameof(TituloJanela));
        // Task 5 (Plano 3a): IsSignedDocument começa false (checagem em voo, ver doc XML na VM) e vira
        // true um pouco DEPOIS que a aba já está selecionada — sem isto, o botão "Editar uma cópia"
        // (banner) ficaria desabilitado até o usuário trocar de aba e voltar.
        if (e.PropertyName == nameof(DocumentViewModel.IsSignedDocument)) EditCopyCommand.NotifyCanExecuteChanged();
    }

    /// Ver comentário em `OnSelectedDocumentChanged` acima — reavalia Save/SaveAs sempre que o pino
    /// compartilhado da aba ATIVA muda de estado (armado OU solto, por QUALQUER comando mutador: o
    /// próprio Save/SaveAs — ver abaixo —, o organizador, ou os comandos do leitor).
    private void OnSelectedSessionEditInFlightChanged(object? sender, EventArgs e)
    {
        SaveCommand.NotifyCanExecuteChanged();
        SaveAsCommand.NotifyCanExecuteChanged();
        PrintCommand.NotifyCanExecuteChanged();
    }

    // Painel de miniaturas / recolhível (fix-painel-recolhivel): controla a Visibility do painel
    // esquerdo de 238px (ver MultiBinding + DocumentoEPainelVisivelConverter em MainWindow.xaml) —
    // recolhido por ícone ativo (toggle) ou pelo botão do cabeçalho do painel, reaberto pelo rail.
    // Default FALSE (Plano 17): o painel vem OCULTO por padrão (decisão do usuário — mais espaço pra
    // página); abrir um documento NÃO o revela, só a ação explícita do usuário (ícone do rail / botão
    // de recolher). Sem documento a Visibility também não depende disto (SelectedDocument==null já colapsa).
    [ObservableProperty]
    private bool thumbnailsVisible = false;

    /// v2.22.0: convite para escolher o mPDF como leitor padrão (faixa no topo da janela). Só o App o cria, no
    /// lançamento normal; null nos testes e sondas (a faixa fica colapsada).
    [ObservableProperty]
    private ConviteLeitorPadraoViewModel? conviteLeitorPadrao;

    // Posição do menu de anotação (Plano 17, Task 3) — true = tira vertical no rail de 58px; false = a
    // pílula flutuante do centro-inferior (padrão). Inicializado da config PERSISTIDA no construtor; a
    // opção do diálogo Configurações troca isto AO VIVO (via o callback aplicarPosicaoMenuAnotacao em
    // Configuracoes()) — os bindings de Visibility da pílula (AnotacaoBar) e da tira do rail
    // (AnotacaoRailStrip) em MainWindow.xaml reagem na hora, sem recriar a janela.
    [ObservableProperty]
    private bool menuAnotacaoNaBarraLateral;

    // Indicador de progresso (Task 7): true durante o await de DocumentSession.OpenAsync — a
    // abertura de um arquivo grande/SMB não é mais instantânea (parse PDFium em Task.Run), então a
    // status bar mostra "Abrindo documento…" pra não parecer que o app travou.
    [ObservableProperty]
    private bool isOpening = false;

    public IReadOnlyList<string> RecentFiles => _recent.Load();

    /// Itens da galeria de carimbos (Task 9, Plano 3a) — nome + miniatura já decodificada, prontos pro
    /// binding do popup da toolbar (ver MainWindow.xaml). Recalculado (`RefreshStampItems`) a cada
    /// Add/Remove — mesmo padrão de `RecentFiles`, só que aqui o VALOR é cacheado num campo (não relido
    /// do disco a cada acesso à propriedade): decodificar N miniaturas a cada binding seria caro à toa.
    [ObservableProperty]
    private ObservableCollection<StampGalleryItem> stampItems = [];

    public MainViewModel(IFileDialogService dialogs) : this(dialogs, new RecentFilesStore(RecentFilesStore.DefaultDirectory)) { }

    // Task 0 (Plano 3c): `DefaultNotifyError` (argumento fixo encadeado, não um parâmetro opcional) virou
    // `UiPrompts.MainNotifyError` — mesma classe de risco que os defaults `?? algumDefault` abaixo (um
    // teste que chama ESTE overload sem saber que ele encadeia num MessageBox real também travaria).
    public MainViewModel(IFileDialogService dialogs, RecentFilesStore recent) : this(dialogs, recent, UiPrompts.MainNotifyError) { }

    // Assinaturas de 1/2/3 argumentos PRESERVADAS byte-a-byte (Task 3, Plano 3a): testes existentes
    // (MainViewModelTests) chamam `new MainViewModel(dialogs, recent, notifyErrorLambda)` — inserir
    // um parâmetro NOVO antes de notifyError quebraria essa posição. AppConfig/IConfirmCloseService
    // entram só no overload de 5 argumentos abaixo; testes que precisam injetá-los chamam ele direto.
    // Task 0 (Plano 3c): `new MessageBoxConfirmCloseService()` encadeado virou `UiPrompts.CreateConfirmClose()`
    // — mesmo raciocínio do NotifyError acima (chamar este overload sem saber invocaria um MessageBox real
    // ao fechar um documento sujo).
    public MainViewModel(IFileDialogService dialogs, RecentFilesStore recent, Action<string> notifyError)
        : this(dialogs, recent, notifyError, new AppConfig(AppConfig.DefaultDirectory), UiPrompts.CreateConfirmClose()) { }

    public MainViewModel(
        IFileDialogService dialogs,
        RecentFilesStore recent,
        Action<string> notifyError,
        AppConfig config,
        IConfirmCloseService confirmClose,
        IAnnotationTextDialogService? annotationDialog = null,
        StampGallery? stampGallery = null,
        Action<string>? notifyInfo = null,
        IMergeDialogService? mergeDialog = null,
        ISplitDialogService? splitDialog = null,
        IPdfEditor? editor = null,
        IBatchSignDialogService? batchSignDialog = null,
        Func<IReadOnlyList<SigningCertificateInfo>>? listSigningCertificates = null,
        ISobreDialogService? sobreDialog = null,
        IConfiguracoesDialogService? configuracoesDialog = null,
        ISignDialogService? signDialog = null,
        IDigitalizarDialogService? digitalizarDialog = null,
        ISenhaDePdfDialogService? senhaDePdfDialog = null)
    {
        _senhaDePdfDialog = senhaDePdfDialog;
        _signDialog = signDialog;
        _digitalizarDialog = digitalizarDialog ?? UiPrompts.CreateDigitalizarDialog();
        _dialogs = dialogs;
        _recent = recent;
        _notifyError = notifyError;
        _config = config;
        _confirmClose = confirmClose;
        // Task 0 (Plano 3c): defaults vêm do seam `UiPrompts` — ver doc XML de UiPrompts.
        _annotationDialog = annotationDialog ?? UiPrompts.CreateAnnotationDialog();
        _stampGallery = stampGallery ?? new StampGallery(StampGallery.DefaultDirectory);
        _notifyInfo = notifyInfo ?? UiPrompts.NotifyInfo;
        _mergeDialog = mergeDialog ?? UiPrompts.CreateMergeDialog();
        _splitDialog = splitDialog ?? UiPrompts.CreateSplitDialog();
        _editor = editor ?? PdfEditorFactory.Create();
        // Task 5 (Plano 4): defaults do lote de assinatura.
        _batchSignDialog = batchSignDialog ?? UiPrompts.CreateBatchSignDialog();
        _listSigningCertificates = listSigningCertificates ?? CertificateCatalog.ListSigningCertificates;
        // Task 2 (Plano 11): diálogo "Sobre" — mesma disciplina de injeção via UiPrompts.
        _sobreDialog = sobreDialog ?? UiPrompts.CreateSobreDialog();
        // Task 2 (Plano 17): diálogo "Configurações" — mesma disciplina de injeção via UiPrompts.
        _configuracoesDialog = configuracoesDialog ?? UiPrompts.CreateConfiguracoesDialog();
        // Plano 17 (Task 3): estado inicial da posição do menu de anotação lido do config PERSISTIDO
        // (mesmo _config das outras preferências) -- setado no CAMPO (não na propriedade) pois é o estado
        // inicial, não uma mudança de UI (nenhum documento/janela existe ainda quando o VM é construído).
        menuAnotacaoNaBarraLateral = _config.PosicaoMenuAnotacao == PosicaoMenuAnotacao.BarraLateral;
        // Plano 23: estado inicial do tema lido do config PERSISTIDO -- setado no CAMPO (não na
        // propriedade), é o estado inicial, não uma troca de UI (nada de aplicar/gravar na construção).
        temaEscuro = _config.ThemeMode == mPdf.Documents.ThemeMode.Escuro;
        RefreshStampItems();
    }

    // ==== Plano 23: alternância de tema na barra superior (movida de Configurações) ==================
    //
    // Bota o toggle claro/escuro DIRETO na barra de comandos, com ícone próprio (sol quando está escuro =
    // "vá pro claro"; lua quando está claro = "vá pro escuro"). Mesmo mecanismo do que estava em
    // Configurações: grava em AppConfig.ThemeMode e aplica AO VIVO via ThemeService (troca o dicionário de
    // tokens; os {DynamicResource Cor.*} re-pintam a UI sem reiniciar). Escuro continua o PADRÃO de fábrica.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TemaGlifo))]
    [NotifyPropertyChangedFor(nameof(TemaTooltip))]
    private bool temaEscuro;

    /// Glifo do botão: SOL quando está escuro (clique = ir pro claro), LUA quando está claro (clique = ir
    /// pro escuro). Ícone = a AÇÃO/destino, casado com o tooltip. Ver Icons/Ph (sun/moon, Phosphor 2.1).
    public string TemaGlifo => TemaEscuro ? Icons.Ph.Glyph("sun") : Icons.Ph.Glyph("moon");
    public string TemaTooltip => TemaEscuro ? "Mudar para tema claro" : "Mudar para tema escuro";

    [RelayCommand]
    private void ToggleTema()
    {
        TemaEscuro = !TemaEscuro;
        var modo = TemaEscuro ? mPdf.Documents.ThemeMode.Escuro : mPdf.Documents.ThemeMode.Claro;
        _config.ThemeMode = modo;
        // Aplica ao vivo (troca o dicionário de tokens). Guarda de teste headless: sem `Application`
        // ativa (`Application.Current == null`), só persiste — a troca visual não faz sentido nem é
        // possível sem app; em produção `Application.Current` nunca é null quando o comando roda.
        if (System.Windows.Application.Current is not null)
            Services.ThemeService.AplicarNoApp(modo);
    }

    // Task 0 (Plano 3c): DefaultNotifyError/DefaultNotifyInfo mudaram de método estático local pra
    // UiPrompts.MainNotifyError/UiPrompts.NotifyInfo (ver ctors acima) — texto/ícone preservados.

    [RelayCommand]
    private async Task OpenFile()
    {
        if (_dialogs.PickPdfToOpen() is { } path) await OpenPath(path);
    }

    /// Prefixo das falhas de ABRIR (revisão I1). Era do canal de erro inteiro (`UiPrompts.MainNotifyError`), que também
    /// recebe erros de salvar/juntar/dividir e de TODO DocumentViewModel — um Salvar travado aparecia como "Não foi
    /// possível abrir o arquivo: Não foi possível salvar…". Agora o canal é cru e só a abertura prefixa.
    internal const string PrefixoErroAbrir = "Não foi possível abrir o arquivo:\n";

    public async Task OpenPath(string path)
    {
        // Task 2 (Plano 7) + Task 5 (plano 2026-10-17): roteamento pelo classificador ÚNICO
        // (`ImportacaoDeArquivos.TipoDe`). Imagem/SVG/TXT/CSV/RTF -> ramo SEPARADO, antes de qualquer lógica de
        // dedupe/abertura de PDF abaixo (ver OpenConvertedAsNewDocument). Roteado por AQUI (não um método público
        // novo) de propósito: todos os chamadores de OpenPath (OpenFileCommand, OpenRecentCommand, arrastar e soltar,
        // App.xaml.cs — args-path e forwarding de instância única) ganham o MESMO comportamento sem saber que um
        // arquivo convertido é um caso diferente de PDF. Tipo não suportado -> mensagem pt-BR, sem ler o arquivo.
        switch (ImportacaoDeArquivos.TipoDe(path))
        {
            case TipoDeArquivo.Pdf:
                await AbrirPdfAsync(path, caminhoRecente: path);
                return;
            case TipoDeArquivo.NaoSuportado:
                // Task 6 (plano 2026-10-17): extensão desconhecida (PDF salvo como ".dat", sem extensão, ".pdf.part"...)
                // mas CONTEÚDO de PDF ("%PDF-" no 1º KB, mesmo critério do Base64) -> abre como PDF comum, com o
                // próprio caminho. Só lê 1 KB, fora da UI (o classificador — revisão M12 — é o mesmo do Juntar/Inserir).
                // Revisão M14: inexistente (recente apagado) -> "não foi encontrado" ANTES de qualquer leitura.
                var (existe, tipo) = await Task.Run(() =>
                    File.Exists(path) ? (true, ImportacaoDeArquivos.TipoComConteudo(path)) : (false, TipoDeArquivo.NaoSuportado));
                if (tipo == TipoDeArquivo.Pdf)
                {
                    await AbrirPdfAsync(path, caminhoRecente: path);
                    return;
                }
                RemoverDosRecentes(path);
                _notifyError(PrefixoErroAbrir + (existe
                    ? ImportacaoDeArquivos.MensagemNaoSuportado(path)
                    : $"'{Path.GetFileName(path)}' não foi encontrado."));
                return;
            default:
                await OpenConvertedAsNewDocument(path);
                return;
        }
    }

    // PDF com senha (v2.24) — null = produção (UiPrompts), resolvido só quando um PDF pede senha.
    private readonly ISenhaDePdfDialogService? _senhaDePdfDialog;

    /// Abre a sessão; PDF com senha -> pergunta até acertar ou cancelar. (null, null) = cancelado. Ver `AberturaComSenha`.
    private async Task<(DocumentSession? Sessao, PdfDestravado? Destravado)> AbrirSessaoAsync(string path, byte[]? senhaConhecida)
    {
        try { return (await DocumentSession.OpenAsync(path, _config.MaxUndoRamBytes, _config.MaxUndoSpillBytes), null); }
        catch (ArgumentException)
        {
            if (await Task.Run(() => AberturaComSenha.LerSePedeSenha(path)) is not { } pdf) throw;
            var aberto = senhaConhecida is null ? null : await Task.Run(() => SenhaDePdf.Destravar(pdf, senhaConhecida));
            for (bool incorreta = false; aberto is null; incorreta = true)
            {
                var dialogo = _senhaDePdfDialog ?? UiPrompts.CreateSenhaDePdfDialog();
                if (dialogo.PedirSenha(Path.GetFileName(path), incorreta) is not { } senha) return (null, null);
                aberto = await Task.Run(() => SenhaDePdf.Destravar(pdf, senha));
            }
            var sessao = await Task.Run(() => AberturaComSenha.CriarSessao(path, aberto, _config.MaxUndoRamBytes, _config.MaxUndoSpillBytes));
            return (sessao, aberto);
        }
    }

    /// Abre um PDF de disco numa aba (ou só seleciona a aba, se já aberto). `caminhoRecente`: o que entra na lista
    /// de recentes (o próprio PDF; numa conversão, o arquivo ORIGINAL — o PDF temporário nunca vai para os recentes).
    /// Devolve a aba (nova ou já existente) ou null se a abertura falhou (já notificada) ou já estava em voo.
    /// `senhaConhecida`: a de um PDF protegido que o próprio app acabou de gravar (não pergunta de novo).
    private async Task<DocumentViewModel?> AbrirPdfAsync(string path, string? caminhoRecente, byte[]? senhaConhecida = null)
    {
        // Dedupe (Task 7): mesmo caminho completo já aberto numa aba -> só seleciona, sem duplicar.
        // ANTES de tocar no arquivo (nem File.Exists) — se já está aberto, a leitura é desnecessária.
        if (Documents.FirstOrDefault(d => string.Equals(d.Session.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            SelectedDocument = existing;
            return existing;
        }

        // Guarda de reentrância: se este caminho já está em voo (outra chamada de OpenPath ainda não
        // terminou), esta chamada não faz nada — a 1ª que terminar é quem adiciona a aba; o dedupe
        // acima cobre chamadas SEQUENCIAIS (aba já existe), este Add cobre as CONCORRENTES (aba ainda
        // não existe, mas já tem uma abertura andando).
        if (!_opening.Add(path)) return null;

        AtualizarIndicadorAbrindo();
        try
        {
            // Task 1 (Plano 5): teto de bytes no undo -- lê os ceilings da MESMA AppConfig já usada pro
            // Autor/CriarBackup desta janela (não um literal hardcoded), em vez de deixar OpenAsync cair
            // nos defaults de produção sempre (que TAMBÉM são 256 MB/2 GB hoje, mas só por coincidência
            // — uma config.json editada manualmente/uma futura tela de Settings precisa ser respeitada).
            var (sessaoOuNull, destravado) = await AbrirSessaoAsync(path, senhaConhecida);
            if (sessaoOuNull is not { } session) return null; // cancelou a senha: não é erro, o recente fica

            // Task 2 (Plano 3c) — `HasXfa` primeiro: o ÚNICO dos métodos de formulário que NUNCA lança
            // por causa de XFA (detector puro de presença da chave) — decide se `ReadFormFields` (que
            // LANÇA em doc XFA, contrato pinado no Task 1 fix) pode ser chamado com segurança.
            var formEditor = PdfEditorFactory.Create();
            bool isXfaForm;
            try { isXfaForm = await Task.Run(() => formEditor.HasXfa(session.Snapshot)); }
            catch { session.Dispose(); throw; }

            // Task 5 (Plano 3a): checagem de assinatura OFF da UI thread — um Task.Run SEGUINTE ao de
            // OpenAsync (não dentro de DocumentSession/DocumentViewModel: nenhum dos dois referencia
            // mPdf.Editing; "durante a abertura" É este método). Se a checagem lançar (ex.: um PDF que
            // o PDFium tolera mas o iText rejeita), a sessão já aberta precisa ser descartada aqui —
            // sem isto, o renderer nativo e a pasta de spill de undo/redo dela vazariam, já que nenhum
            // DocumentViewModel chegaria a existir pra ficar dono do Dispose. O erro em si cai no MESMO
            // catch de qualquer outra falha de abertura logo abaixo — mesma UX, sem caminho especial.
            //
            // Important 2 (revisão do Task 2, Plano 3c) — `HasSignatures` chamado SEM condicionar a
            // `!isXfaForm`: o achado original (`SignatureUtil` lançando em doc XFA) foi corrigido no
            // MOTOR (`PdfEditor.CountSignatures`/`HasXfaKey` — ver mPdf.Editing/PdfEditor.cs), não mais
            // contornado aqui. Um doc XFA-E-assinado agora reporta `isSigned = true` de verdade (banner
            // de assinado aparece, "Editar uma cópia" fica disponível) — `CanEdit` continua falso de
            // qualquer forma pra doc XFA (compõe `IsXfaForm` também, ver doc XML de
            // `DocumentViewModel.CanEdit`), então os DOIS gates convivem sem conflito.
            bool isSigned;
            try { isSigned = await Task.Run(() => PdfEditorFactory.Create().HasSignatures(session.Snapshot)); }
            catch { session.Dispose(); throw; }

            // Task 6 (Plano 4): permissão de preenchimento incremental — só importa (e só custa abrir o
            // PDF de novo) quando o documento JÁ está assinado; `FillPermission.NotSigned` é o default
            // seguro pro caso comum (documento sem assinatura nenhuma, a maioria), mesmo espírito
            // condicional de `formFields` abaixo (só lê quando `!isXfaForm`). Mesma rede de descarte que
            // os 2 checks acima — uma falha aqui não pode vazar a sessão já aberta.
            // Revisão F2 (A7): Linhas/Setas gravadas até a v2.16 não têm /AP e o PDFium não as desenha — ficavam
            // invisíveis. O motor dá o /AP que falta (reescreve o documento: /AP + margem no /Rect da Linha; `ReadAnnotations`
            // igual) e a
            // sessão troca os bytes SEM marcar modificado e SEM desfazer (a normalização não é uma edição do
            // usuário). Fora da UI thread, como os checks acima. Documento assinado: o motor devolve null (reescrever
            // invalidaria a assinatura) — nem chama. Senha de proprietário/PDF que o iText não reescreve: abre como antes.
            if (!isSigned)
            {
                byte[]? regenerado = null;
                try { regenerado = await Task.Run(() => _editor.RegenerarAparenciasAusentes(session.Snapshot)); }
                catch (PdfEditingException) { /* PdfPasswordRequiredException inclusive: abre sem regenerar */ }
                // Anotações que imprimem (mesma normalização de abertura): as gravadas sem /F por um mPDF até a v2.23
                // ganham a flag Print — senão Acrobat e cia. as pulam na impressão. Sobre o resultado da regeneração;
                // assinado/com /Perms o motor devolve null. Qualquer falha do reparo = abre sem ele (ver
                // `ImpressaoDasAnotacoes`). Salvar grava o snapshot tal qual, então o reparo vai para o disco no próximo
                // Salvar/Salvar como.
                var regeneradoOuOriginal = regenerado ?? session.Snapshot;
                byte[]? reparado = await Task.Run(() => ImpressaoDasAnotacoes.Reparar(_editor, regeneradoOuOriginal));
                bool trocou = false;
                if (reparado is not null)
                {
                    try { session.ReplaceSnapshotSilently(reparado); trocou = true; }
                    catch (ArgumentException) { /* bytes que o PDFium recusa: tenta só a regeneração, abaixo */ }
                }
                if (!trocou && regenerado is not null)
                {
                    try { session.ReplaceSnapshotSilently(regenerado); }
                    catch (ArgumentException) { /* bytes que o PDFium recusa: abre o original */ }
                }
            }

            var signedFillPermission = FillPermission.NotSigned;
            // PDF com senha e assinado: preencher acrescentaria a revisão sobre os bytes destravados e, ao gravar com a
            // senha, quebraria a assinatura -> fica só para leitura (NotSigned = não preenchível, ver CanFillForms).
            if (isSigned && destravado is null)
            {
                try { signedFillPermission = await Task.Run(() => SigningEngineFactory.Create().CanFillIncremental(session.Snapshot)); }
                catch { session.Dispose(); throw; }
            }

            // Task 2 (Plano 3c): cache de campos de formulário — computado AQUI, no MESMO fluxo já-async
            // de abertura (Obs 17: "cache de campos computado no caller já-async, NUNCA fire-and-forget
            // em construtor"). Documento XFA -> lista vazia por construção (nunca chama ReadFormFields,
            // que AINDA lança em XFA — contrato pinado, Task 1 fix, INTOCADO por este fix). Mesma rede
            // de descarte que os 2 checks acima: uma falha aqui não pode vazar a sessão já aberta.
            IReadOnlyList<FormFieldData> formFields = Array.Empty<FormFieldData>();
            if (!isXfaForm)
            {
                try { formFields = await Task.Run(() => formEditor.ReadFormFields(session.Snapshot)); }
                catch { session.Dispose(); throw; }
            }

            // Task 6 (Plano 3a): config/notifyError PROPAGADOS pra DocumentViewModel — mesmo AppConfig
            // (Autor das anotações) e mesmo canal de notificação de erro (PdfEditingException do
            // ApplyMarkupCommand) desta janela, em vez de cada documento criar o seu próprio default
            // (que funcionaria, mas duplicaria a leitura de config.json e poderia abrir um 2º
            // MessageBox com estilo diferente do resto do app).
            var doc = new DocumentViewModel(session, config: _config, notifyError: _notifyError, annotationDialog: _annotationDialog, dialogs: _dialogs, notifyInfo: _notifyInfo,
                    openSavedDocument: OpenPath, // fluxo Adobe: assina -> Salvar como -> ABRE o assinado numa aba nova
                    // v2.13.0: o MESMO catálogo de certificados desta janela (default idêntico ao do
                    // DocumentViewModel: CertificateCatalog.ListSigningCertificates) e o diálogo de
                    // assinatura injetável (null = default do DocumentViewModel) — em produção nada muda.
                    signDialog: _signDialog, listSigningCertificates: _listSigningCertificates)
                { IsSignedDocument = isSigned, SignedFillPermission = signedFillPermission };
            // Task 2 (Plano 3c): semeia o cache de campos JÁ CALCULADO acima — ver doc XML de
            // DocumentViewModel.SeedFormFieldsCache (Obs 17).
            doc.SeedFormFieldsCache(isXfaForm, formFields);
            // revisão M12: conversões feitas DENTRO da aba (Inserir no organizador) acendem o mesmo indicador da janela
            doc.IndicadorDeConversao = IniciarIndicadorDeConversao;
            if (destravado is not null) doc.AvisoDeConversao = AberturaComSenha.Aviso(destravado, isSigned);
            Documents.Add(doc);
            SelectedDocument = doc;
            if (caminhoRecente is not null) // Digitalizar T5: a aba digitalizada só entra nos recentes ao ser salva
            {
                _recent.Add(caminhoRecente);
                OnPropertyChanged(nameof(RecentFiles));
            }
            return doc;
        }
        catch (Exception ex)
        {
            // Recente que aponta pra um arquivo que não abre mais (movido/apagado) sai da lista —
            // continuar oferecendo um caminho morto no menu só gera outro erro na próxima tentativa.
            if (caminhoRecente is not null) RemoverDosRecentes(caminhoRecente);
            _notifyError(PrefixoErroAbrir + ex.Message);
            return null;
        }
        finally
        {
            // IsOpening reflete se AINDA HÁ alguma abertura em voo (não necessariamente esta) — com a
            // guarda de reentrância acima, várias aberturas de caminhos DIFERENTES podem estar
            // concorrentes; o indicador só deve sumir quando a ÚLTIMA delas terminar.
            _opening.Remove(path);
            AtualizarIndicadorAbrindo();
        }
    }

    /// Isolado no seu próprio try/catch: um recentes.json travado/corrompido durante a limpeza não pode engolir a
    /// notificação do erro ORIGINAL que trouxe o usuário até aqui.
    private void RemoverDosRecentes(string path)
    {
        try
        {
            _recent.Remove(path);
            OnPropertyChanged(nameof(RecentFiles));
        }
        catch (Exception) { /* limpeza de recentes é best-effort; a notificação de erro é o que importa */ }
    }

    /// Conversões em voo (Task 5, plano 2026-10-17) — somadas às aberturas de PDF em `_opening` para o indicador.
    private int _conversoesEmVoo;

    /// Revisão M12: liga o "Convertendo para PDF…" da barra de status até o `Dispose` do devolvido (uma vez só). Usado
    /// pelas abas (Inserir de um arquivo convertível). Chamar na thread da UI.
    internal IDisposable IniciarIndicadorDeConversao()
    {
        _conversoesEmVoo++;
        AtualizarIndicadorAbrindo();
        return new FimDoIndicador(this);
    }

    private sealed class FimDoIndicador(MainViewModel vm) : IDisposable
    {
        private bool _feito;
        public void Dispose()
        {
            if (_feito) return;
            _feito = true;
            vm._conversoesEmVoo--;
            vm.AtualizarIndicadorAbrindo();
        }
    }

    /// IsOpening = ainda há alguma abertura OU conversão em voo (não necessariamente a que acabou de terminar).
    private void AtualizarIndicadorAbrindo()
    {
        IsOpening = _opening.Count > 0 || _conversoesEmVoo > 0;
        OnPropertyChanged(nameof(TextoAbrindo));
    }

    /// Texto do indicador da barra de status (reaproveita o estado "abrindo"): "Convertendo para PDF…" enquanto
    /// houver uma conversão em voo, senão "Abrindo documento…".
    public string TextoAbrindo => _conversoesEmVoo > 0 ? "Convertendo para PDF…" : "Abrindo documento…";

    /// Task 5 (plano 2026-10-17): arrastar e soltar (tela de boas-vindas e área do documento) — abre TODOS os
    /// arquivos suportados, na ordem em que vieram (cada um pelo mesmo `OpenPath`: PDF numa aba, os demais
    /// convertidos), e avisa UMA vez, em pt-BR, quais foram ignorados por não serem de um tipo suportado.
    public async Task AbrirArrastadosAsync(IReadOnlyList<string> caminhos)
    {
        var ignorados = new List<string>();
        foreach (var caminho in caminhos)
        {
            // Extensão desconhecida com conteúdo de PDF também abre (Task 6) — `OpenPath` decide; aqui só não entra
            // no aviso dos ignorados.
            if (ImportacaoDeArquivos.EhSuportado(caminho)
                || await Task.Run(() => ImportacaoDeArquivos.TipoComConteudo(caminho)) == TipoDeArquivo.Pdf)
                await OpenPath(caminho);
            else ignorados.Add(caminho);
        }
        if (ignorados.Count > 0) _notifyError(ImportacaoDeArquivos.MensagemNaoSuportados(ignorados));
    }

    /// v2.13.0: executa um comando vindo de fora (linha de comando `/assinar` na 1ª instância, ou linha
    /// `?assinar|<caminho>` recebida pelo pipe da instância única). Único ponto de despacho — um verbo
    /// futuro (ex.: `/pdfa`) entra neste switch.
    public Task ExecutarComandoAsync(ComandoInstancia comando) => comando.Verbo switch
    {
        VerboInstancia.Assinar => AbrirEAssinarAsync(comando.Caminho),
        _ => Task.CompletedTask,
    };

    /// v2.13.0 (verbo `/assinar <pdf>`, chamado pelo mOffice depois de exportar um PDF): abre o PDF (ou
    /// só seleciona a aba, se já estiver aberto — dedupe de `OpenPath`) e, com o documento JÁ CARREGADO
    /// (o `await OpenPath` só volta depois de `DocumentSession.OpenAsync` + checagens + `Documents.Add`),
    /// dispara o `SignCommand` dele — daí em diante é o fluxo de sempre (certificado A1/A3, carimbo
    /// opcional, "Salvar como" num arquivo novo que abre numa aba). Arquivo inexistente/não-PDF -> mesma
    /// notificação de erro (`_notifyError`) que `OpenPath` usa numa falha de abertura.
    public async Task AbrirEAssinarAsync(string caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho)
            || !caminho.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(caminho))
        {
            _notifyError($"Não foi possível assinar: o arquivo PDF não foi encontrado ou é inválido.\n{caminho}");
            return;
        }

        await OpenPath(caminho);

        // Falha de abertura já foi notificada por OpenPath (doc nunca entrou em Documents). Mesma
        // comparação do dedupe de OpenPath.
        if (Documents.FirstOrDefault(d => string.Equals(d.Session.FilePath, caminho, StringComparison.OrdinalIgnoreCase)) is not { } doc)
            return;

        SelectedDocument = doc;
        if (!doc.SignCommand.CanExecute(null))
        {
            // CanSign falso: formulário XFA, outra edição em voo ou colocação de carimbo já ativa.
            _notifyError("Este documento não pode ser assinado agora.");
            return;
        }
        await doc.SignCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task OpenRecent(string path) => await OpenPath(path);

    // ---- Task 2 (Plano 7) + Task 5 (plano 2026-10-17): "Abrir" um arquivo CONVERTÍVEL ------------------
    // (imagem, SVG, TXT, CSV, RTF — `ImportacaoDeArquivos`)
    //
    // DESIGN DO DOCUMENTO NÃO-SALVO (Task 2, Plano 7; generalizado a todos os tipos na Task 5): exemplar
    // TRAÇADO é `EditCopy` abaixo — "converte bytes -> DocumentSession.WriteNewFile (mesmo AtomicWrite de
    // Save/SaveAs) -> abre o PDF", a MESMA receita (DocumentSession continua abrindo de um caminho real de disco
    // sempre; aqui o caminho é um arquivo TEMPORÁRIO recém-escrito, nunca um caminho escolhido pelo usuário).
    //
    // POR QUE TEMP (não um arquivo ao lado do original): o usuário só pediu para ABRIR a foto/o texto, não decidiu
    // ainda ONDE o PDF deveria morar — gravar ao lado do original poluiria a pasta com um .pdf que ele não pediu.
    // `NeedsSaveAs = true` impede um "Salvar" (Ctrl+S) de gravar SILENCIOSAMENTE de volta nesse temp; e
    // `ArquivoDeOrigem` faz a aba mostrar o nome do ORIGINAL e o "Salvar como" sugerir MESMA pasta, MESMO nome,
    // extensão .pdf (o original nunca é sobrescrito — ver `SaveAs`). Os RECENTES guardam o ORIGINAL (reabrir pelo
    // menu converte de novo), nunca o PDF temporário.
    //
    // SEM dedupe por caminho ORIGINAL de propósito: cada conversão gera uma pasta temp com GUID novo — abrir a MESMA
    // foto duas vezes produz DOIS documentos (cada import é um rascunho novo).
    private async Task OpenConvertedAsNewDocument(string sourcePath)
    {
        _conversoesEmVoo++;
        AtualizarIndicadorAbrindo();
        try
        {
            // fora da thread da UI (as fachadas convertem no pool / na thread STA do RTF): um CSV de 50 mil linhas
            // ou um TIFF de 200 páginas não congela a janela; a barra de status mostra "Convertendo para PDF…".
            ArquivoConvertido convertido;
            try { convertido = await ImportacaoDeArquivos.ConvertToPdfAsync(sourcePath, _editor); }
            catch (Exception ex)
            {
                RemoverDosRecentes(sourcePath);
                _notifyError(PrefixoErroAbrir + ex.Message);
                return;
            }

            string tempPath = BuildConvertedTempPath(sourcePath);
            string pastaTemp = Path.GetDirectoryName(tempPath)!;
            try
            {
                Directory.CreateDirectory(pastaTemp);
                await Task.Run(() => DocumentSession.WriteNewFile(tempPath, convertido.Pdf));
            }
            catch (Exception ex)
            {
                ConversaoTemporaria.Apagar(pastaTemp); // revisão M9: nada fica para trás
                _notifyError(PrefixoErroAbrir + ex.Message);
                return;
            }

            // A aba devolvida é a DESTA conversão (caminho temp único) — marcada só depois de existir: se a abertura
            // em si falhar (PDFium recusa o resultado), não há aba nenhuma para marcar.
            if (await AbrirPdfAsync(tempPath, caminhoRecente: sourcePath) is not { } doc)
            {
                ConversaoTemporaria.Apagar(pastaTemp);
                return;
            }
            doc.NeedsSaveAs = true;
            doc.ArquivoDeOrigem = sourcePath;
            doc.AvisoDeConversao = convertido.Aviso;
            doc.PastaTemporariaDeConversao = pastaTemp; // revisão M9: apagada no Salvar como e ao fechar a aba
        }
        finally
        {
            _conversoesEmVoo--;
            AtualizarIndicadorAbrindo();
        }
    }

    // "<nome-sem-extensão>.pdf" numa pasta TEMP própria por GUID (nunca reaproveitada — mesmo raciocínio de
    // `DocumentSession.NewUndoSpillDirectory`) — o GUID na pasta (não no nome do arquivo) é o que garante caminhos
    // diferentes em aberturas repetidas do MESMO original, mantendo o nome do PDF limpo ("foto.pdf"): é dele que
    // saem os nomes sugeridos de Extrair/Assinar/PDF-A ("foto (assinado).pdf"), não "foto (convertido) (assinado)".
    private static string BuildConvertedTempPath(string sourcePath)
    {
        string fileName = $"{Path.GetFileNameWithoutExtension(sourcePath)}.pdf";
        return Path.Combine(Path.GetTempPath(), "mPDF", $"open-{Guid.NewGuid():N}", fileName);
    }

    // ---- Digitalizar (Tarefa 5): câmera de documentos / scanner -> aba NOVA -------------------------------
    //
    // Mesma receita das conversões (`OpenConvertedAsNewDocument`): o PDF montado pelo diálogo é gravado num
    // `%TEMP%\mPDF\open-<guid>\` próprio (varrido como os demais `open-*`) e aberto como aba LIMPA, sem caminho do
    // usuário (`NeedsSaveAs`): "Salvar" vira "Salvar como" sugerindo a última pasta salva (ou Documentos) +
    // "<NomeSugerido>.pdf"; fechar sem salvar pergunta (`Pendente`); nada entra nos recentes até ser salvo.
    // Entradas: botão da tela inicial, botão da barra (ícone "camera" — o "scan" é o OCR) e Ctrl+Shift+D.

    /// Verdadeiro enquanto o diálogo de digitalização (ou a abertura do resultado) está em curso — desabilita o
    /// comando em todas as entradas (nunca 2 diálogos / 2 câmeras).
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DigitalizarCommand))]
    private bool isDigitalizando;

    private bool CanDigitalizar() => !IsDigitalizando;

    [RelayCommand(CanExecute = nameof(CanDigitalizar))]
    private async Task Digitalizar()
    {
        if (IsDigitalizando) return; // defesa em profundidade: chamada direta contornando o CanExecute
        IsDigitalizando = true;
        try
        {
            if (_digitalizarDialog.Digitalizar(_config) is not { } resultado) return; // cancelado: nada abre
            await AbrirDigitalizacaoAsync(resultado);
        }
        finally { IsDigitalizando = false; }
    }

    /// Abre o resultado de uma digitalização numa aba nova (ver bloco acima). Devolve a aba, ou null se a gravação
    /// temporária ou a abertura falharam (já notificadas em pt-BR).
    internal const string MensagemFalhaAoAbrirDigitalizacao =
        "Não foi possível abrir a digitalização: a pasta temporária do Windows está cheia ou sem permissão de gravação.";

    internal async Task<DocumentViewModel?> AbrirDigitalizacaoAsync(ResultadoDigitalizacao resultado)
    {
        string nome = NomeDeArquivoSeguro(resultado.NomeSugerido);
        string pastaTemp = Path.Combine(Path.GetTempPath(), "mPDF", $"open-{Guid.NewGuid():N}");
        string tempPath = Path.Combine(pastaTemp, nome + ".pdf");
        try
        {
            Directory.CreateDirectory(pastaTemp);
            await Task.Run(() => DocumentSession.WriteNewFile(tempPath, resultado.Pdf));
        }
        catch (Exception ex)
        {
            // Revisão final (Minor 8): nada de ex.Message cru (pode vir em inglês) — frase do produto + CrashLog.
            CrashLog.Append(ex);
            ConversaoTemporaria.Apagar(pastaTemp);
            _notifyError(MensagemFalhaAoAbrirDigitalizacao);
            return null;
        }
        if (await AbrirPdfAsync(tempPath, caminhoRecente: null) is not { } doc)
        {
            ConversaoTemporaria.Apagar(pastaTemp);
            return null;
        }
        if (resultado.OcrFalhou) _notifyInfo(Services.DigitalizacaoRapida.ServicoDigitalizacaoRapida.MensagemOcrFalhou);
        doc.NeedsSaveAs = true;
        doc.NomeSemArquivo = nome;
        doc.PastaSugeridaParaSalvar = PastaParaSalvar();
        doc.PastaTemporariaDeConversao = pastaTemp;
        return doc;
    }

    /// Pasta sugerida no Salvar de uma aba sem arquivo: a do último "Salvar como" (se ainda existe), senão Documentos.
    private string PastaParaSalvar()
    {
        try
        {
            if (_config.UltimaPastaSalvar is { Length: > 0 } ultima && Directory.Exists(ultima)) return ultima;
        }
        catch (Exception) { /* config ilegível: cai em Documentos */ }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// Lembra a pasta de um "Salvar como" bem-sucedido (best-effort: config travado não derruba o salvar).
    private void LembrarPastaSalva(string caminho)
    {
        try { if (Path.GetDirectoryName(caminho) is { Length: > 0 } pasta) _config.UltimaPastaSalvar = pasta; }
        catch (Exception) { /* preferência; o arquivo já foi salvo */ }
    }

    private static string NomeDeArquivoSeguro(string nome)
    {
        var invalidos = Path.GetInvalidFileNameChars();
        var limpo = new string(nome.Select(c => invalidos.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        return limpo.Length > 0 ? limpo : "Digitalização";
    }

    // ---- Task 5 (Plano 3a): "Editar uma cópia" -------------------------------------------------------
    //
    // Único caminho de edição pra um documento assinado: a precondição em
    // IPdfEditor.AddAnnotation/RemoveAnnotation RECUSA editar o assinado (spec ICP-Brasil §5.2) — a
    // cópia SEM assinatura nenhuma é o que Tasks 6-9 vão realmente editar. StripSignatures roda em
    // Task.Run (parse iText é CPU-bound, não pode rodar na UI thread); a gravação em disco reaproveita
    // DocumentSession.WriteNewFile (a MESMA AtomicWrite de Save/SaveAs — ver doc XML lá pra por que NÃO
    // instanciamos uma DocumentSession descartável só pra gravar: vazaria um renderer nativo + uma
    // pasta de spill de undo/redo por clique). Termina abrindo a cópia numa aba NOVA via OpenPath (o
    // dedupe de lá já cobre clicar duas vezes rápido).
    [RelayCommand(CanExecute = nameof(CanEditCopy))]
    private async Task EditCopy()
    {
        if (SelectedDocument is not { IsSignedDocument: true } doc) return;

        byte[] snapshot = doc.Session.Snapshot;
        string originalPath = doc.Session.FilePath;
        string newPath;
        try
        {
            newPath = await Task.Run(() =>
            {
                var stripped = PdfEditorFactory.Create().StripSignatures(snapshot);
                // Anotações que imprimem: a cópia (sem assinatura) já sai com a flag Print nas anotações de mPDF antigo
                // (o assinado nunca é reparado) — ver `ImpressaoDasAnotacoes`.
                stripped = ImpressaoDasAnotacoes.Reparar(_editor, stripped) ?? stripped;
                var path = BuildEditableCopyPath(originalPath);
                DocumentSession.WriteNewFile(path, doc.Session.ComProtecao(stripped)); // PDF com senha: a cópia mantém a senha
                return path;
            });
        }
        catch (Exception ex) { _notifyError(ex.Message); return; }

        await AbrirPdfAsync(newPath, caminhoRecente: newPath, doc.Session.Protecao?.Senha);
    }

    private bool CanEditCopy() => SelectedDocument is { IsSignedDocument: true };

    // "<nome> (cópia editável).pdf" AO LADO do original (brief, Task 5); colisão de nome -> " (2)",
    // " (3)"... Varredura simples por File.Exists — aceitável: sem concorrência real entre a checagem e
    // a escrita (mesma classe de aceitação já usada em DocumentSession.SweepOrphanTempFiles).
    private static string BuildEditableCopyPath(string originalPath)
    {
        string dir = Path.GetDirectoryName(originalPath)
            ?? throw new IOException($"Não foi possível determinar o diretório de '{originalPath}'.");
        string baseName = $"{Path.GetFileNameWithoutExtension(originalPath)} (cópia editável)";
        string ext = Path.GetExtension(originalPath);

        string candidate = Path.Combine(dir, baseName + ext);
        for (int n = 2; File.Exists(candidate); n++)
            candidate = Path.Combine(dir, $"{baseName} ({n}){ext}");
        return candidate;
    }

    // Task 3 (Plano 3a): documento SUJO pede confirmação (Salvar/Descartar/Cancelar, pt-BR) antes de
    // fechar — via _confirmClose (injetável, ver doc XML de IConfirmCloseService). Documento LIMPO
    // fecha direto, sem prompt (comportamento antigo preservado). "Salvar" que FALHA (ex.: destino
    // travado) não fecha a aba — o usuário não pode perder a edição por um erro de I/O silencioso.
    [RelayCommand]
    private void CloseDocument(DocumentViewModel doc)
    {
        if (!TryResolveDirtyDocument(doc)) return;
        Documents.Remove(doc);
        if (SelectedDocument == doc) SelectedDocument = Documents.LastOrDefault();
        doc.Dispose();
    }

    // Extraído (I3, revisão pós-Task 3) de dentro de CloseDocument — a MESMA decisão (perguntar só se
    // sujo; Cancelar recusa; Salvar que falha recusa e notifica; Descartar aceita sem tocar o arquivo)
    // agora é reutilizada tanto pra fechar UMA aba (CloseDocument) quanto pra fechar a JANELA inteira
    // (ConfirmCloseAll, abaixo) — um único lugar decide "posso descartar este documento sem perder
    // dados do usuário?", nunca duas implementações que podem divergir com o tempo.
    internal const string AguardeOperacaoNotice = "Aguarde: uma operação no arquivo ainda está em andamento.";

    private bool TryResolveDirtyDocument(DocumentViewModel doc)
    {
        // Revisão M2/N2: Salvar ou QUALQUER operação com o pino armado (consertar, edição, OCR…) em voo -> NÃO fecha
        // (aba nem janela). Perguntar levaria a um 2º `TrySaveSync` gravando o MESMO arquivo junto com a operação, e
        // ao Dispose da sessão com o pino armado. Fechar volta a funcionar quando a operação termina.
        if (EmVoo(doc)) { _notifyInfo(AguardeOperacaoNotice); return false; }
        // Revisão M17: aba CONVERTIDA nunca salva ("foto.jpg (não salvo)") também pergunta — limpa, mas o PDF ainda
        // não existe em lugar nenhum (o verbo "Converter em PDF com mPDF" promete um arquivo).
        if (!Pendente(doc)) return true;
        var choice = _confirmClose.Confirm(doc.NomeExibido);
        switch (choice)
        {
            case CloseConfirmation.Cancel:
                return false;
            case CloseConfirmation.Save:
                // Task 2 (Plano 7): mesma desvio de "Salvar" pra "Salvar como" que `MainViewModel.Save`
                // aplica no comando síncrono — sem isto, escolher "Salvar" aqui pra um documento
                // temp-backed gravaria silenciosamente de volta em %TEMP%, violando a MESMA garantia
                // pelo caminho de fechar aba em vez do Ctrl+S.
                return doc.NeedsSaveAs ? TrySaveAsSync(doc) : TrySaveSync(doc);
            case CloseConfirmation.Discard:
            default:
                return true;
        }
    }

    private bool TrySaveSync(DocumentViewModel doc)
    {
        try { doc.Session.Save(_config); return true; }
        catch (Exception ex) { _notifyError(ex.Message); return false; }
    }

    // Contraparte SÍNCRONA de `SaveAs` (o comando é `async` — arma `TryBeginEdit`/`Task.Run` — mas
    // `TryResolveDirtyDocument` é chamado de contextos síncronos, `CloseDocument`/`ConfirmCloseAll`; o
    // diálogo em si (`PickPdfToSaveAs`) já é síncrono, e a escrita de um único documento não justifica
    // sair pra uma Task só pra este caminho residual). Diálogo CANCELADO -> `false` (mesma semântica de
    // "Save que falha": a aba NÃO fecha, sem notificar erro nenhum — cancelar não é uma falha).
    private bool TrySaveAsSync(DocumentViewModel doc)
    {
        if (_dialogs.PickPdfToSaveAs(doc.CaminhoSugeridoParaSalvar) is not { } path) return false;
        if (RecusaSobrescreverOriginal(doc, path)) return false;
        try
        {
            doc.Session.SaveAs(path);
            doc.NeedsSaveAs = false;
            ApagarTemporariaDaConversao(doc);
            LembrarPastaSalva(path);
            _recent.Add(path);
            OnPropertyChanged(nameof(RecentFiles));
            return true;
        }
        catch (Exception ex) { _notifyError(ex.Message); return false; }
    }

    // I3 (revisão pós-Task 3): chamado por MainWindow.OnClosing ao fechar a JANELA inteira (✕ da
    // barra de título, Alt+F4) — sem isso, fechar a janela com abas sujas descartava tudo em silêncio
    // (só CloseDocument, por clique no ✕ da aba, perguntava). Um prompt POR documento sujo, na ORDEM
    // de Documents (mesma consistência de UX de CloseDocument — não um prompt combinado "existem N
    // documentos não salvos"). Devolve `false` na PRIMEIRA negativa (Cancelar, ou Salvar que falha) —
    // a janela NÃO deve fechar nesse caso; documentos que já foram resolvidos (salvos/descartados)
    // ANTES da negativa continuam com o efeito já aplicado (não há como "desfazer" um Save que já
    // escreveu no disco, e não faria sentido reverter uma decisão de Descartar já tomada pelo
    // usuário) — comportamento aceito, mesma limitação de qualquer app que processa uma lista
    // sequencialmente. NÃO faz Dispose de nada — quem descarta os DocumentViewModel continua sendo
    // MainWindow.OnClosed, chamado pelo WPF só depois que OnClosing deixa a janela fechar de fato.
    //
    // Validação 6b (2026-10-18): o "um prompt POR documento" acima virou 24 prompts seguidos ao fechar a janela com
    // 24 abas convertidas. Agora, com MAIS DE UM documento pendente (sujo, ou convertido nunca salvo — `Pendente`),
    // a janela pergunta UMA vez (`IConfirmCloseService.ConfirmAll`, com a lista): Salvar todos… / Descartar todos /
    // Cancelar. PDF comum e convertido seguem a MESMA regra (nenhum tipo pergunta por aba ao fechar a janela).
    // "Salvar todos" percorre os pendentes em ordem pelo MESMO caminho do prompt por aba (`SalvarParaFechar`: PDF
    // comum grava no lugar; convertido abre o "Salvar como" dele, com a aba selecionada para o usuário ver qual é);
    // o 1º cancelamento ou falha cancela a saída (os já salvos ficam salvos — mesma limitação aceita acima). Com UM
    // pendente, o prompt por aba de sempre; fechar UMA aba (`CloseDocument`) também continua por aba. Operação em voo
    // em QUALQUER aba bloqueia antes de perguntar qualquer coisa.
    public bool ConfirmCloseAll()
    {
        if (Documents.Any(EmVoo)) { _notifyInfo(AguardeOperacaoNotice); return false; }
        var pendentes = Documents.Where(Pendente).ToList();
        if (pendentes.Count == 0) return true;
        if (pendentes.Count == 1) return TryResolveDirtyDocument(pendentes[0]);

        switch (_confirmClose.ConfirmAll(pendentes.Select(d => d.NomeExibido).ToList()))
        {
            case CloseConfirmation.Save:
                foreach (var doc in pendentes)
                    if (!SalvarParaFechar(doc)) return false;
                return true;
            case CloseConfirmation.Discard:
                return true;
            case CloseConfirmation.Cancel:
            default:
                return false;
        }
    }

    /// Digitalizar (Tarefa 6): fechar a janela com o ícone da bandeja ligado — DEPOIS do `ConfirmCloseAll` (que já
    /// resolveu cada documento pendente), fecha todas as abas sem perguntar de novo e a janela só se esconde. Escondida
    /// sem documento: nada fica preso em memória (sessão do PDFium, miniaturas) enquanto o mPDF mora no ícone.
    public void DescartarTodosDocumentos()
    {
        foreach (var doc in Documents.ToArray())
        {
            Documents.Remove(doc);
            doc.Dispose();
        }
        SelectedDocument = null;
    }

    private static bool EmVoo(DocumentViewModel doc) => doc.IsSaving || doc.Session.IsEditInFlight;

    /// Revisão final C1: algum documento exige o usuário (sujo, convertido/digitalizado sem arquivo, salvando) — o
    /// pedido de encerramento do instalador é ignorado nesse caso (nunca descarta trabalho sem perguntar).
    public bool TemDocumentosPendentes => Documents.Any(d => EmVoo(d) || Pendente(d));

    /// Revisão final I1: ligados pelo App — encerram a Digitalização rápida e soltam o farol do instalador antes do
    /// Process.Start do "Atualizar" (e voltam atrás se o instalador não abrir). Null nos testes.
    public Func<Task>? PrepararParaAtualizar { get; set; }

    public Action? DesfazerPreparoParaAtualizar { get; set; }

    /// Precisa de uma decisão do usuário antes de fechar (mesma regra de `TryResolveDirtyDocument`).
    private static bool Pendente(DocumentViewModel doc) => doc.IsDirty || doc.NeedsSaveAs;

    private bool SalvarParaFechar(DocumentViewModel doc)
    {
        if (!doc.NeedsSaveAs) return TrySaveSync(doc);
        SelectedDocument = doc; // o "Salvar como" que abre é desta aba — deixá-la à vista
        return TrySaveAsSync(doc);
    }

    // Task 8: chama o WPF PrintDialog nativo diretamente do VM — mesmo precedente já aberto por
    // DefaultNotifyError (MessageBox.Show direto no VM); nada mais no app precisa mediar isso hoje.
    [RelayCommand(CanExecute = nameof(CanPrint))]
    private void Print() => PrintService.Print(SelectedDocument!);

    // Revisão impressao-paginas (I-1): com edição em voo o diálogo abriria sobre um documento que muda
    // logo depois (a seleção de páginas ficaria falando de outro documento) — mesma regra de CanSaveAs.
    private bool CanPrint() => SelectedDocument is not null && !SelectedDocument.Session.IsEditInFlight;

    // Task 3 (Plano 3a): 💾 Salvar (Ctrl+S) — só habilitado quando o documento ATIVO está sujo (não
    // faz sentido reescrever um arquivo idêntico ao que já está em disco). Reaproveita
    // DocumentSession.Save (temp + File.Replace + .bak condicional — ver doc XML lá); erro de I/O
    // (ex.: destino travado por outro processo) vira notificação pt-BR, documento continua sujo.
    //
    // Task 2 (Plano 5): ASSÍNCRONO — gravar um snapshot de centenas de MB em `Task.Run` congelava a UI
    // por segundos inteiros (ledger: gate #3 pré-rollout, medido em 525 MB). O pipeline atômico em si
    // (`DocumentSession.Save`, temp+`File.Replace`+`.bak`) continua INTOCADO — só passou a rodar fora da
    // UI thread. `TryBeginEdit()` arma o funil SÍNCRONO, ANTES do primeiro `await` (mesmo contrato de
    // `Sign`/`ConfirmSignatureStampAsync` em `DocumentViewModel` — ver doc XML de
    // `DocumentSession.TryBeginEdit`): salvar agora É uma operação exclusiva de sessão, então NENHUMA
    // edição (organizador OU leitor, o pino é compartilhado) pode aterrissar entre a leitura de
    // `Session.Snapshot` (dentro de `Save`, no Task.Run) e a escrita em disco — sem isso, um Rotate
    // concorrente com um Save em voo escreveria um arquivo cujo conteúdo diverge do que o `IsDirty`
    // (limpo por `MarkSaved`) afirma ter sido persistido. `CanSave` (abaixo) compõe
    // `!Session.IsEditInFlight` pelo MESMO motivo, E fecha o minor do 3b pela via inversa: uma edição
    // JÁ em voo agora desabilita Save também (antes, salvar durante uma edição em voo gravava o snapshot
    // PRÉ-edição e limpava o "•" por ~1s até a edição aplicar por cima, sujando de novo).
    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task Save()
    {
        if (SelectedDocument is not { } doc) return;
        // Task 2 (Plano 7): documento TEMP-BACKED (aberto de uma imagem convertida — ver
        // OpenConvertedAsNewDocument) NUNCA pode ser salvo silenciosamente de volta no arquivo em %TEMP% —
        // "Salvar" vira "Salvar como" até o usuário escolher um destino real. Reusa o MESMO método
        // `SaveAs` (não uma cópia da lógica): `doc == SelectedDocument` aqui, então chamar o corpo do
        // comando direto (sem passar por `SaveAsCommand.ExecuteAsync`) já tem as mesmas precondições que
        // `CanSave` já garantiu (documento selecionado, sem edição em voo).
        if (doc.NeedsSaveAs) { await SaveAs(); return; }
        if (!doc.Session.TryBeginEdit()) return; // outra edição em voo — mesmo funil de qualquer outro comando
        doc.IsSaving = true;
        // Só o DISCO no pool; o estado da sessão (IsDirty/FilePath + eventos -> SaveCommand.NotifyCanExecuteChanged ->
        // Button da MainWindow) volta na UI thread — ver doc XML de `DocumentSession.GravarSalvar`.
        try
        {
            var gravacao = await Task.Run(() => doc.Session.GravarSalvar(_config));
            doc.Session.ConcluirGravacao(gravacao);
        }
        catch (Exception ex) { _notifyError(ex.Message); }
        finally
        {
            doc.Session.EndEdit();
            doc.IsSaving = false;
        }
    }

    // Task 2 (Plano 5): agora também composto por `!Session.IsEditInFlight` — mesmo raciocínio de
    // `CanApplyMarkup`/`CanSign`/etc. em `DocumentViewModel` (o pino é COMPARTILHADO entre leitor,
    // organizador e, a partir de agora, o próprio Save/SaveAs). `OnSelectedSessionEditInFlightChanged`
    // (acima) e `OnSelectedDocumentPropertyChanged` (IsDirty) mantêm isto reavaliado.
    // Task 5 (plano 2026-10-17): aba CONVERTIDA (NeedsSaveAs) também habilita Salvar mesmo limpa — é o jeito de
    // "salvar a foto/o texto em PDF" (Ctrl+S vira Salvar como, ver `Save`).
    private bool CanSave() => SelectedDocument is { } doc && (doc.IsDirty || doc.NeedsSaveAs) && !doc.Session.IsEditInFlight;

    /// Task 5 (plano 2026-10-17): nunca grava o PDF POR CIMA do arquivo original de uma aba convertida (ex.: o usuário
    /// digitou "foto.jpg" no Salvar como). Recusa notificada em pt-BR; o documento continua como estava.
    /// Revisão M2: além da grafia do caminho, a IDENTIDADE do arquivo (volume + índice do NTFS) quando o destino
    /// existe — link físico, UNC x unidade, `subst` e junções escapavam da comparação de texto.
    private bool RecusaSobrescreverOriginal(DocumentViewModel doc, string destino)
    {
        if (doc.ArquivoDeOrigem is not { } origem) return false;
        bool mesmo;
        try { mesmo = string.Equals(Path.GetFullPath(origem), Path.GetFullPath(destino), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { mesmo = string.Equals(origem, destino, StringComparison.OrdinalIgnoreCase); }
        if (!mesmo) mesmo = IdentidadeDeArquivo.MesmoArquivo(origem, destino);
        if (!mesmo) return false;
        _notifyError($"O PDF não pode ser salvo por cima do arquivo original '{Path.GetFileName(origem)}'. Escolha outro nome.");
        return true;
    }

    /// Revisão M9: depois de um Salvar como bem-sucedido o PDF temporário da conversão não serve mais.
    private static void ApagarTemporariaDaConversao(DocumentViewModel doc)
    {
        if (doc.PastaTemporariaDeConversao is not { } pasta) return;
        doc.PastaTemporariaDeConversao = null;
        ConversaoTemporaria.Apagar(pasta);
    }

    // Task 3 (Plano 3a): "Salvar como…" — sempre disponível havendo um documento (mesmo limpo,
    // diferente de Save). Escrita atômica simples (sem .bak — ver doc XML de DocumentSession.SaveAs);
    // sucesso adiciona o NOVO caminho aos recentes (decisão de camada: SaveAs em si não conhece
    // RecentFilesStore, só a VM).
    //
    // Task 2 (Plano 5): ASSÍNCRONO — mesmo motivo/contrato de `Save` acima. `PickPdfToSaveAs` (diálogo
    // modal, síncrono) roda ANTES de armar o funil — mesma ordem de `SaveAs`/`Sign` (UI bloqueante
    // primeiro, funil só imediatamente antes do trabalho de verdade), nunca o inverso (armar e SÓ DEPOIS
    // abrir um diálogo prenderia o funil pelo tempo inteiro que o usuário leva decidindo o caminho).
    [RelayCommand(CanExecute = nameof(CanSaveAs))]
    private async Task SaveAs()
    {
        if (SelectedDocument is not { } doc) return;
        // Task 5 (plano 2026-10-17): aba convertida sugere a pasta/nome do ORIGINAL com .pdf (foto.jpg -> foto.pdf);
        // se esse PDF já existir, o próprio diálogo pergunta se substitui (OverwritePrompt padrão do SaveFileDialog).
        if (_dialogs.PickPdfToSaveAs(doc.CaminhoSugeridoParaSalvar) is not { } path) return;
        if (RecusaSobrescreverOriginal(doc, path)) return;
        if (!doc.Session.TryBeginEdit()) return; // outra edição em voo — mesmo funil de qualquer outro comando
        doc.IsSaving = true;
        try
        {
            var gravacao = await Task.Run(() => doc.Session.GravarSalvarComo(path)); // disco no pool
            doc.Session.ConcluirGravacao(gravacao); // estado + eventos na UI thread (ver `Save` acima)
            // Task 2 (Plano 7): documento ganhou um "lar" definitivo — o próximo Save já pode gravar
            // direto ali (sem desviar de novo pra este mesmo diálogo). No-op para um documento que já
            // não era temp-backed (o caso comum, `NeedsSaveAs` já false).
            doc.NeedsSaveAs = false;
            ApagarTemporariaDaConversao(doc);
            LembrarPastaSalva(path);
            _recent.Add(path);
            OnPropertyChanged(nameof(RecentFiles));
        }
        catch (Exception ex) { _notifyError(ex.Message); }
        finally
        {
            doc.Session.EndEdit();
            doc.IsSaving = false;
        }
    }

    private bool CanSaveAs() => SelectedDocument is not null && !SelectedDocument.Session.IsEditInFlight;

    // ---- Task 4 (Plano 3b): Juntar / Dividir documentos ----------------------------------------------
    //
    // Vivem AQUI (não em OrganizerViewModel, como Extrair/Inserir) por decisão do brief: Juntar funciona
    // SEM nenhum documento aberto (concatena arquivos escolhidos no diálogo, nada a ver com uma sessão
    // corrente) e Dividir opera sobre o documento da aba ATIVA, mas produz N arquivos NOVOS em disco —
    // nenhuma das duas MUTA `SelectedDocument.Session` (diferente de Rotate/Delete/Move/Inserir, que
    // vivem no organizador porque editam a sessão aberta ali). Usam `_editor` (injetável — ver doc XML
    // do campo), não `PdfEditorFactory.Create()` inline como `EditCopy` — só pra Merge/Split, adicionado
    // na revisão pós-Task 4 pra permitir testar o catch de `ArgumentException` abaixo sem o motor real.

    /// Revisão N3 + Task 5 (plano 2026-10-17): lê UM arquivo escolhido no Juntar — PDF como está, os demais tipos
    /// convertidos pelo classificador único (`ImportacaoDeArquivos.ConvertToPdf`) — com TODA falha em pt-BR NOMEANDO o
    /// arquivo (inexistente, travado, sem permissão, tipo não suportado, conversão recusada): sem o nome, o usuário
    /// não saberia QUAL dos vários falhou.
    private ArquivoConvertido LerParaJuntar(string path) => ImportacaoDeArquivos.ConvertToPdf(path, _editor);

    /// ➕ Juntar (brief) — SEMPRE habilitado (nenhum `CanExecute`), mesmo sem documento algum aberto.
    /// Diálogo devolve os caminhos JÁ na ordem de concatenação; lê os bytes (convertendo cada entrada de
    /// IMAGEM/SVG/TXT/CSV/RTF pra PDF na fronteira — `ImportacaoDeArquivos.ConvertToPdf`, ANTES de
    /// `MergeDocuments`; o motor só enxerga PDFs, nunca uma entrada de imagem crua), concatena via
    /// `MergeDocuments`, grava como arquivo NOVO (SaveFileDialog) e abre o resultado numa aba nova —
    /// `OpenPath` (mesmo caminho de abrir qualquer PDF, dedupe/seleção de aba inclusos de graça).
    ///
    /// ATÔMICO (decisão registrada no relatório, Task 2 Plano 7): a conversão de CADA imagem roda dentro
    /// do MESMO `Task.Run`/`try` que já lia os bytes brutos — se QUALQUER arquivo (imagem ou PDF) falhar
    /// (arquivo ausente, imagem corrompida/CMYK/acima do teto de pixels — `ImageImport.ConvertToPdf` já
    /// nomeia o arquivo na mensagem), o `Select(...).ToArray()` propaga a exceção do PRIMEIRO item que
    /// falhar e o `catch` abaixo aborta o comando INTEIRO antes de tocar `MergeDocuments`/o SaveFileDialog
    /// — nenhum arquivo parcial é escrito, nenhuma aba abre. Alternativa cogitada (juntar só os arquivos
    /// que converteram, pular os que falharam com um aviso) foi rejeitada: um "documento unificado" que
    /// silenciosamente perde páginas que o usuário pediu é uma corrupção de intenção pior do que só
    /// recusar a operação inteira e deixar o usuário corrigir a entrada problemática.
    [RelayCommand]
    private async Task Merge()
    {
        if (_mergeDialog.PickFilesToMerge() is not { Count: > 0 } paths) return;

        byte[][] inputs;
        List<string> avisos;
        // Task 5 (plano 2026-10-17): converter imagens/textos pode levar segundos — mesmo indicador "Convertendo para
        // PDF…" da barra de status (o lote roda no pool, a janela segue respondendo).
        bool converte = paths.Any(ImportacaoDeArquivos.PrecisaConverter);
        if (converte) { _conversoesEmVoo++; AtualizarIndicadorAbrindo(); }
        try
        {
            var lidos = await Task.Run(() => paths.Select(LerParaJuntar).ToArray());
            inputs = lidos.Select(l => l.Pdf).ToArray();
            avisos = lidos.Where(l => l.Aviso is not null).Select(l => l.Aviso!).ToList();
        }
        catch (Exception ex) { _notifyError(PrefixoErroAbrir + ex.Message); return; }
        finally { if (converte) { _conversoesEmVoo--; AtualizarIndicadorAbrindo(); } }

        // PDF com senha (v2.25): destrava cada um; o arquivo unificado leva a senha do PRIMEIRO protegido (nunca sai
        // desprotegido sem o usuário saber). Desistir de uma senha cancela tudo: o resultado sairia sem páginas pedidas.
        PdfDestravado? protecao = null;
        string? nomeDaProtecao = null;
        var outrosProtegidos = new List<PdfDestravado>();
        var senhas = new SenhasDaOperacao(_senhaDePdfDialog);
        try
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                if (ImportacaoDeArquivos.PrecisaConverter(paths[i])) continue; // PDF gerado aqui mesmo
                string nome = Path.GetFileName(paths[i]);
                var (cancelado, aberto) = await senhas.DestravarAsync(nome, inputs[i]);
                if (cancelado) return;
                if (aberto is null) continue;
                inputs[i] = aberto.Bytes;
                if (protecao is null) (protecao, nomeDaProtecao) = (aberto, nome);
                else outrosProtegidos.Add(aberto);
            }
        }
        catch (PdfEditingException ex) { _notifyError(ex.Message); return; }

        // C1 (revisão final pré-merge): `MergeDocuments` agora tira o widget visual de assinatura de
        // CADA fonte antes de mesclar (ver `PdfEditor.MergeDocuments`) — o arquivo unificado NUNCA fica
        // com um carimbo "assinado" órfão, mas se uma ou mais fontes ESTAVAM assinadas, o resultado sai
        // genuinamente SEM assinatura nenhuma; o usuário precisa saber disso (mesmo aviso de
        // `OrganizerViewModel.ExtractSelected`, plural porque aqui há VÁRIAS fontes possíveis).
        bool anySourceSigned;
        try { anySourceSigned = await Task.Run(() => inputs.Any(_editor.HasSignatures)); }
        catch (PdfEditingException ex) { _notifyError(ex.Message); return; }

        byte[] merged;
        // Revisão pós-Task 4 (achado "Important"): `ArgumentException` também é capturada aqui, mesmo
        // par de catches de `OrganizerViewModel.TryRunEditAsync` pra Rotate/Delete/Move — `MergeDocuments`
        // lança `ArgumentException` CRUA pra lista vazia (ver `Contract.cs`). HOJE esse caminho é
        // INALCANÇÁVEL em uso normal (o guard `{ Count: > 0 }` acima já impede `inputs` de chegar vazio
        // aqui) — mas essa é uma coincidência de acoplamento IMPLÍCITO entre o guard e o motor, não um
        // invariante reforçado pelo tipo; defesa em profundidade, mesmo espírito da precondição
        // redundante já documentada em `PdfEditor.GuardAgainstSignedDocument`.
        // Anotações que imprimem: o arquivo novo sai com a flag Print nas anotações de mPDF antigo das fontes (falha do
        // reparo = grava sem ele — ver `ImpressaoDasAnotacoes`).
        try
        {
            merged = await Task.Run(() =>
            {
                var m = _editor.MergeDocuments(inputs);
                m = ImpressaoDasAnotacoes.Reparar(_editor, m) ?? m;
                return protecao?.ProtegerJunto(m, outrosProtegidos) ?? m;
            });
        }
        catch (PdfEditingException ex) { _notifyError(ex.Message); return; }
        catch (ArgumentException ex) { _notifyError(ex.Message); return; }

        if (_dialogs.PickPdfToSave("documento unificado.pdf") is not { } savePath) return;
        try { await Task.Run(() => DocumentSession.WriteNewFile(savePath, merged)); }
        catch (Exception ex) { _notifyError(ex.Message); return; }

        // R3 (revisão pós-branch, rider): ponto final ANTES de "Atenção:" — sem ele, as 2 frases
        // concatenavam sem separador ("...unificado.pdf Atenção: ...").
        string message = $"Documento unificado salvo em {Path.GetFileName(savePath)}.";
        if (anySourceSigned)
            message += " Atenção: um ou mais documentos de origem estavam assinados. O arquivo gerado NÃO está assinado.";
        // Task 5 (plano 2026-10-17): o que a conversão deixou de fora (imagens do RTF) — junto da confirmação.
        foreach (var aviso in avisos) message += " " + aviso;
        if (protecao is not null)
        {
            message += $" Ele abre com a mesma senha que você digitou para '{nomeDaProtecao}'.";
            if (protecao.SenhaDeAberturaDesconhecida)
                message += " É a senha de permissões do autor: a outra senha, a de abertura, não abre o arquivo novo.";
        }
        _notifyInfo(message);
        if (protecao is null) await OpenPath(savePath);
        else await AbrirPdfAsync(savePath, savePath, protecao.SenhaUsada); // não pergunta de novo
    }

    /// 🔀 Dividir (brief) — precisa de um documento ABERTO (a fonte das páginas). Diálogo coleta a
    /// string de intervalos crua + pasta de destino; `PageRangeParser.Parse` (puro, testável sem WPF)
    /// converte pra 0-based e valida ANTES de tocar o motor — um erro de digitação vira notificação
    /// pt-BR sem sequer chamar `SplitByRanges`. Cada parte vira `nome (parte K).pdf` na pasta escolhida,
    /// com sufixo de colisão (exemplar: `BuildEditableCopyPath`/`StampGallery.Add`).
    [RelayCommand(CanExecute = nameof(CanSplit))]
    private async Task Split()
    {
        if (SelectedDocument is not { } doc) return;
        if (_splitDialog.PickSplitOptions() is not { } opts) return;

        IReadOnlyList<(int from, int to)> ranges;
        try { ranges = PageRangeParser.Parse(opts.Ranges, doc.Session.Renderer.PageCount); }
        catch (ArgumentException ex) { _notifyError(ex.Message); return; }

        // R3.2 (revisão pós-branch, Rodada 2 — achado registrado no relatório): `Split` NÃO precisa do
        // pino `Session.TryBeginEdit`/`IsEditInFlight` (ao contrário dos 6 mutadores do organizador e
        // dos 6 pontos de `ApplyEdit` do leitor) por DOIS motivos combinados: (1) esta linha —
        // `doc.Session.Snapshot` — é lida SINCRONAMENTE, ANTES de qualquer `await` deste método
        // (`PickSplitOptions`/`PageRangeParser.Parse` acima são ambos síncronos) — a captura é atômica
        // por construção, nunca pode "rasgar" um snapshot em transição (`Snapshot` só é TROCADO por
        // referência nova em `Apply`, nunca mutado in-place — ver doc XML de `DocumentSession.Snapshot`);
        // (2) `Split` NUNCA escreve de volta em `doc.Session` (só lê esta cópia local `snapshot` e grava
        // ARQUIVOS NOVOS em disco) — não há "sobrescrita silenciosa" possível, só o mesmo risco de
        // "snapshot desatualizado" que `OrganizerViewModel.ExtractSelected` também aceita implicitamente
        // (extrair/dividir a partir do estado de ANTES de uma edição concorrente é uma leitura VÁLIDA de
        // um instante real do documento, não um dado corrompido). `Merge` (acima) nem chega a ler
        // `Session` de um documento aberto — concatena arquivos do DISCO e abre o resultado numa aba
        // NOVA — dispensa a mesma análise por não tocar sessão nenhuma já existente.
        byte[] snapshot = doc.Session.Snapshot;

        // C1 (revisão final pré-merge): `SplitByRanges` agora tira o widget visual de assinatura da
        // ORIGEM antes de copiar QUALQUER parte (ver `PdfEditor.SplitByRanges`) — nenhuma parte gerada
        // fica com um carimbo "assinado" órfão, mas se a origem ESTAVA assinada, TODAS as partes saem
        // genuinamente SEM assinatura; mesmo aviso de `OrganizerViewModel.ExtractSelected` (1 fonte só,
        // singular).
        bool sourceWasSigned;
        try { sourceWasSigned = await Task.Run(() => _editor.HasSignatures(snapshot)); }
        catch (PdfEditingException ex) { _notifyError(ex.Message); return; }

        IReadOnlyList<byte[]> parts;
        // Revisão pós-Task 4 (mesmo achado "Important" de Merge acima): `ArgumentException` (índice
        // inválido, `to < from`) também é capturada — `PageRangeParser.Parse` já valida os DOIS antes de
        // chegar aqui usando a MESMA `doc.Session.Renderer.PageCount` que `SplitByRanges` valida
        // internamente (mesmos bytes, `snapshot` == origem de `PageCount`), então este caminho é
        // INALCANÇÁVEL hoje — mas é um acoplamento IMPLÍCITO (2 leituras separadas do mesmo estado),
        // não uma garantia de tipo; defesa em profundidade, mesmo par de catches de
        // `OrganizerViewModel.TryRunEditAsync`.
        // Anotações que imprimem: cada parte sai com a flag Print nas anotações de mPDF antigo (ver `ImpressaoDasAnotacoes`).
        try
        {
            parts = await Task.Run(() => _editor.SplitByRanges(snapshot, ranges)
                .Select(p => doc.Session.ComProtecao(ImpressaoDasAnotacoes.Reparar(_editor, p) ?? p)).ToList());
        }
        catch (PdfEditingException ex) { _notifyError(ex.Message); return; }
        catch (ArgumentException ex) { _notifyError(ex.Message); return; }

        string baseName = Path.GetFileNameWithoutExtension(doc.Session.FileName);
        string folder = opts.DestinationFolder;
        try
        {
            await Task.Run(() =>
            {
                for (int i = 0; i < parts.Count; i++)
                    DocumentSession.WriteNewFile(BuildSplitPartPath(folder, baseName, i + 1), parts[i]);
            });
        }
        catch (Exception ex) { _notifyError(ex.Message); return; }

        // Rider: singular quando só 1 arquivo (mesma disciplina de OrganizerViewModel.ExtractSelected).
        // R3 (revisão pós-branch): ponto final ANTES de "Atenção:" — ver mesmo fix em Merge acima.
        string countText = parts.Count == 1 ? "1 arquivo criado" : $"{parts.Count} arquivos criados";
        string message = $"{countText} em {folder}.";
        if (sourceWasSigned)
            message += parts.Count == 1
                ? " Atenção: o documento de origem estava assinado. O arquivo gerado NÃO está assinado."
                : " Atenção: o documento de origem estava assinado. Os arquivos gerados NÃO estão assinados.";
        _notifyInfo(message);
    }

    private bool CanSplit() => SelectedDocument is not null;

    // Colisão de nome -> " (2)", " (3)"... (mesma convenção de `BuildEditableCopyPath`/`StampGallery.Add`
    // acima/StampGallery — varredura simples por `File.Exists`, mesma aceitação de concorrência já
    // documentada nos dois exemplares).
    private static string BuildSplitPartPath(string folder, string baseName, int partNumber)
    {
        string candidate = Path.Combine(folder, $"{baseName} (parte {partNumber}).pdf");
        for (int n = 2; File.Exists(candidate); n++)
            candidate = Path.Combine(folder, $"{baseName} (parte {partNumber}) ({n}).pdf");
        return candidate;
    }

    // ---- Task 5 (Plano 4): 🖊 Assinar em lote ---------------------------------------------------------
    //
    // Opera sobre ARQUIVOS EXTERNOS (mesmo espírito de Merge acima) — nenhuma mutação de Session nenhuma
    // aba, por isso SEM funil (`TryBeginEdit`/`EndEdit`) e SEMPRE habilitado (nenhum `CanExecute`), mesmo
    // sem documento algum aberto. Este comando só COORDENA: constrói o `BatchSignViewModel` (com o
    // catálogo de certificados e o predicado "este caminho está aberto numa aba?") e delega TODA a lógica
    // — adicionar/remover arquivos, assinar em background, progresso, cancelar, resultados — pro VM/
    // diálogo (ver `BatchSignViewModel`, testável sem esta VM/sem janela nenhuma).

    /// 🖊 Assinar em lote (brief) — mesmo padrão SEMPRE-habilitado de `Merge`.
    [RelayCommand]
    private void BatchSign()
    {
        var vm = new BatchSignViewModel(
            _listSigningCertificates(),
            isPathOpen: IsPathOpenInAnyTab,
            pickFiles: PickPdfFilesForBatch,
            senhaDePdfDialog: _senhaDePdfDialog);
        // A costura de rotação do carimbo do lote agora vive inteiramente no motor
        // (PadesSigningEngine + DisplayFrame, que lê o /Rotate sozinho) — o BatchSignViewModel não precisa
        // mais de IPdfEditor.
        _batchSignDialog.ShowBatchSignDialog(vm);
    }

    /// Predicado "este caminho está aberto em alguma aba agora?" — MESMA comparação (caminho completo,
    /// `OrdinalIgnoreCase`) do dedupe de `OpenPath` acima. Risco do plano: assinar por baixo um arquivo
    /// que o usuário tem aberto (possivelmente com edições não salvas na aba) deixaria a aba/o disco
    /// divergentes — a recusa existe mesmo o lote NUNCA sobrescrevendo o original (sempre grava
    /// "nome (assinado).pdf" ao lado): o usuário provavelmente quer revisar a versão que está editando
    /// na aba antes de assiná-la, não uma cópia em disco que já pode estar desatualizada.
    /// `internal` (mesmo precedente de `ApplyEditToSelectedDocument`): testável direto contra `Documents`
    /// de verdade, sem precisar abrir a janela do diálogo de lote nem recorrer a reflexão.
    internal bool IsPathOpenInAnyTab(string path) =>
        Documents.Any(d => string.Equals(d.Session.FilePath, path, StringComparison.OrdinalIgnoreCase));

    /// Multi-seleção de PDFs (mesmo filtro/título de `MergeFilesDialog.Add_Click`) — vive AQUI (não
    /// atrás da seam `UiPrompts`) porque é passado como delegate OBRIGATÓRIO ao `BatchSignViewModel` (ver
    /// doc XML da classe: nenhum default implícito, o compilador recusa esquecer de injetar um fake em
    /// teste). `static` porque não depende de estado nenhum deste VM.
    private static IReadOnlyList<string>? PickPdfFilesForBatch()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Adicionar arquivos ao lote",
            Filter = "Documentos PDF (*.pdf)|*.pdf",
            Multiselect = true,
        };
        return dlg.ShowDialog() == true ? dlg.FileNames : null;
    }

    // ---- Task 2 (Plano 11; reduzido na Task 2 do Plano 17): "ℹ Sobre" — só informações do app agora ----
    //
    // SEMPRE habilitado (nenhum CanExecute), mesmo espírito de Merge/BatchSign acima — não depende de
    // documento algum aberto. `SobreViewModel` não tem mais estado/comando nenhum (só `VersaoAtual`) —
    // Tema/Nitidez/Atualização migraram pro `ConfiguracoesCommand` abaixo.
    [RelayCommand]
    private void Sobre()
    {
        _sobreDialog.ShowSobreDialog(new SobreViewModel());
    }

    // ---- Task 2 (Plano 17): "⚙ Configurações" — Tema, Nitidez extra e Verificar atualização ------------
    //
    // MIGRADO de `Sobre()` (ver histórico acima) — mesma coordenação exata: constrói o
    // `ConfiguracoesViewModel` com os 3 delegates de produção do fluxo de instalação (fechar sujos pelo
    // MESMO `ConfirmCloseAll` que fechar a janela já usa, iniciar o instalador via `Process.Start`, e
    // encerrar via `Application.Current.Shutdown()`) e delega toda a lógica pro VM/diálogo (ver
    // `ConfiguracoesViewModel`, testável sem esta VM/sem janela nenhuma). SEMPRE habilitado, mesmo
    // espírito de `Sobre()`.
    //
    // Plano 18 (Task 2): o launch agora é SILENCIOSO — `SilentUpdateInstaller.BuildStartInfo` acrescenta
    // `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` ao MESMO caminho já verificado por SHA-256 (a guarda "só
    // o VerifiedUpdateFile chega ao Process.Start" continua intacta — só muda os argumentos, não a escolha
    // do caminho). O UAC (1 clique) permanece: `UseShellExecute=true` faz o manifesto de admin do
    // instalador disparar a elevação. O relaunch do app pós-instalação é da seção `[Run]` do `mpdf.iss`
    // (`runasoriginaluser`), por isso `/NORESTART`.
    [RelayCommand]
    private void Configuracoes() => AbrirConfiguracoes(ConfiguracoesViewModel.AbaGeral);

    /// Digitalizar (Tarefa 6): o menu do ícone da bandeja abre direto na aba "Digitalização".
    public void AbrirConfiguracoes(int aba)
    {
        var vm = new ConfiguracoesViewModel(
            confirmCloseAllDocuments: ConfirmCloseAll,
            startInstaller: path => Process.Start(SilentUpdateInstaller.BuildStartInfo(path)),
            shutdown: () => Application.Current.Shutdown(),
            // Task 2 (Plano 13): MESMA AppConfig desta janela (não uma nova instância) — o toggle lê/
            // grava o mesmo config.json que já governa CriarBackup/Autor/tetos de undo, e o callback
            // aplica o fator a TODO documento já aberto nesta janela (`DocumentViewModel.SupersampleFactor`
            // já tem seu próprio re-render via `OnSupersampleFactorChanged`, Task 1 — este VM só seta o
            // valor em cada aba aberta).
            config: _config,
            applySupersampleFactor: factor =>
            {
                foreach (var doc in Documents) doc.SupersampleFactor = factor;
            },
            // Plano 17 (Task 3): a opção de posição do menu de anotação aplica AO VIVO setando a flag
            // desta VM -- os bindings de Visibility da pílula flutuante e da tira do rail reagem na hora.
            aplicarPosicaoMenuAnotacao: pos => MenuAnotacaoNaBarraLateral = pos == PosicaoMenuAnotacao.BarraLateral,
            abaInicial: aba,
            prepararParaAtualizar: PrepararParaAtualizar,
            desfazerPreparo: DesfazerPreparoParaAtualizar);
        _configuracoesDialog.ShowConfiguracoesDialog(vm);
    }

    // ---- Task 9 (Plano 3a): galeria de carimbos de imagem --------------------------------------------

    // "➕ Adicionar carimbo…" (brief) — abre o diálogo injetável (exemplar: OpenFileCommand/PickPdfToOpen),
    // copia o arquivo escolhido pra dentro da galeria. Extensão fora de PNG/JPG -> StampGallery.Add
    // lança ArgumentException, notificada pt-BR (mesmo canal de qualquer outro erro deste VM); nenhuma
    // cópia acontece nesse caso.
    [RelayCommand]
    private void AddStamp()
    {
        if (_dialogs.PickImageToImport() is not { } path) return;
        try { _stampGallery.Add(path); }
        catch (ArgumentException ex) { _notifyError(ex.Message); return; }
        RefreshStampItems();
    }

    // "x"/remover (brief) — apaga o carimbo da galeria pelo nome (CommandParameter, mesmo padrão de
    // CloseDocumentCommand/OpenRecentCommand).
    [RelayCommand]
    private void RemoveStamp(string name)
    {
        _stampGallery.Remove(name);
        RefreshStampItems();
    }

    // Clique numa miniatura da galeria (brief: "click a stamp -> tool mode") — MainViewModel é quem lê
    // os bytes (StampGallery vive aqui, não em DocumentViewModel — ver doc XML do campo); a ferramenta
    // em si é ativada/desligada por DocumentViewModel.ToggleStampTool (mesmo desacoplamento de
    // ApplyEditToSelectedDocument acima: este VM decide O QUE, o documento decide COMO). Sem documento
    // selecionado: no-op (não há onde armar a ferramenta).
    [RelayCommand]
    private void SelectStamp(string name)
    {
        if (SelectedDocument is not { } doc) return;
        doc.ToggleStampTool(_stampGallery.LoadBytes(name));
    }

    // Miniatura DECODIFICADA em resolução BAIXA (DecodePixelWidth) — a galeria é só uma lista de nomes
    // pequena, decodificar em resolução total só pra um preview de ~32px seria desperdício. Congelado
    // (Freeze): construído aqui, consumido pelo binding na UI thread — mesmo padrão de
    // BitmapConverter.ToBitmapSource.
    private void RefreshStampItems()
    {
        var items = new ObservableCollection<StampGalleryItem>();
        foreach (var name in _stampGallery.Load())
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 40;
            bmp.StreamSource = new MemoryStream(_stampGallery.LoadBytes(name));
            bmp.EndInit();
            bmp.Freeze();
            items.Add(new StampGalleryItem(name, bmp));
        }
        StampItems = items;
    }
}

/// Item da galeria de carimbos pronto pro binding (Task 9, Plano 3a) — nome (identidade, usado como
/// CommandParameter de SelectStamp/RemoveStamp) + miniatura já decodificada. `sealed record`: só dados,
/// nenhum tipo do iText (ImageSource é WPF puro).
public sealed record StampGalleryItem(string Name, ImageSource Thumbnail);
