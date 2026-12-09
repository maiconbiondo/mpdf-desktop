using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.Documents;

namespace mPdf.App.ViewModels;

/// Estado do diálogo "Configurações" (Task 2, Plano 17) — governa quais painéis do bloco de atualização
/// a View mostra, mesmo espírito de `SobreEstado`/`BatchSignPhase`: a View nunca compara o enum
/// diretamente no XAML, só os bools computados abaixo (`IsOcioso`/`IsVerificando`/...), sem precisar de
/// nenhum `IValueConverter` novo.
public enum ConfiguracoesEstado
{
    Ocioso,
    Verificando,
    Atualizado,
    Erro,
    Disponivel,
    Baixando,
    /// Download verificado (hash batido) mas a instalação foi ADIADA — usuário recusou o prompt "fechar
    /// e atualizar?" ou cancelou a resolução de documentos sujos. O arquivo baixado é MANTIDO no
    /// disco (nunca apagado só por adiar) e `CaminhoArquivoBaixado` mostra onde.
    AguardandoInstalacao,
}

/// VM do diálogo "Configurações" (Task 2, Plano 17) — MIGRADO de `SobreViewModel` (Task 2, Plano 11 +
/// Plano 13 + Plano 14): hospeda os 3 controles que saíram do "Sobre" — Tema (claro/escuro), Nitidez
/// extra do texto, e o fluxo inteiro de atualização (verificar/baixar/instalar). O "Sobre" fica só com
/// informações do app (versão/licença/links) — ver `SobreViewModel`, agora reduzido a `VersaoAtual`.
///
/// TODA A LÓGICA é a MESMA de antes (nenhum comportamento novo, só mudou de VM/janela) — ver histórico
/// de decisões nos comentários originais de `SobreViewModel` (Planos 11/13/14) pra contexto de cada
/// membro abaixo.
///
/// REDE SÓ POR CLIQUE (restrição estrutural, preservada da migração) — `UpdateService` só é construído
/// DENTRO de `VerificarAtualizacao` (o comando "Verificar atualização"), nunca no construtor deste VM
/// nem em qualquer caminho alcançável sem o usuário clicar explicitamente. `BaixarEInstalar` REUSA a
/// MESMA instância (campo `_service`) em vez de construir uma nova — por isso `new UpdateService(`
/// aparece em EXATAMENTE 1 lugar de todo `src/mPdf.App` (ver
/// `UpdateNetworkConfinementTests.UpdateServiceConstruction_OccursInExactlyOnePlace` — prova textual — e
/// `ConfiguracoesViewModelTests.Construir_NaoInvocaFabricaDeFonte`/
/// `VerificarAtualizacaoCommand_InvocaFabricaExatamenteUmaVezPorExecucao` — prova COMPORTAMENTAL).
///
/// INSTALAÇÃO reusa o fluxo de fechar documentos JÁ EXISTENTE (`confirmCloseAllDocuments`, produção:
/// `MainViewModel.ConfirmCloseAll`) — nunca uma reimplementação paralela que poderia divergir.
/// `startInstaller`/`shutdown`/`confirmCloseAllDocuments` são parâmetros OBRIGATÓRIOS (sem default
/// `??`) — mesma disciplina de `BatchSignViewModel.pickFiles`/`isPathOpen`: uma omissão aqui não pode
/// silenciosamente iniciar um PROCESSO DE VERDADE nem encerrar a aplicação durante um teste headless.
/// `createSource`/`confirmInstall` continuam opcionais via `UiPrompts` (mesmo padrão de risco dos
/// outros diálogos/serviços deste app — ver `UiPrompts.CreateUpdateSource`/`CreateConfirmInstallUpdate`).
public sealed partial class ConfiguracoesViewModel : ObservableObject
{
    private readonly Func<bool> _confirmCloseAllDocuments;
    private readonly Action<string> _startInstaller;

    // Revisão final I1: o App encerra a Digitalização rápida (salva o lote) e SOLTA o farol `AppMutex` do instalador
    // ANTES do Process.Start — sem isto o instalador silencioso, lançado com o farol ainda preso pelo OnExit (que
    // esperava o lote), cancelava. `_desfazerPreparo` volta atrás se o instalador nem abriu (UAC recusado).
    private readonly Func<Task>? _prepararParaAtualizar;
    private readonly Action? _desfazerPreparo;
    private readonly Action _shutdown;
    private readonly Func<IUpdateSource> _createSource;
    private readonly IConfirmInstallUpdateService _confirmInstall;
    // AppConfig injetável (mesmo padrão de MainViewModel/DocumentViewModel — testes usam um diretório
    // temporário próprio, nunca tocam %AppData%\mPDF real) e um callback OPCIONAL que o chamador
    // (produção: `MainViewModel.Configuracoes`) usa pra re-renderizar todos os documentos JÁ ABERTOS
    // quando o toggle muda — este VM não conhece `DocumentViewModel`/`Documents` (ficaria acoplado a
    // MainViewModel), só chama o delegate. `null` (default de teste) = nenhum documento pra atualizar,
    // comportamento seguro pra qualquer teste que não passe o callback.
    private readonly AppConfig _config;
    private readonly Action<double> _applySupersampleFactor;
    // Plano 23: abre a tela "Aplicativos padrão" do Windows pra o usuário escolher o mPDF como leitor de
    // PDF (o Windows 11 NÃO deixa um app se auto-definir como padrão — a escolha é sempre do usuário). A
    // associação em si (ProgID/OpenWith/Capabilities/RegisteredApplications) já vem do instalador; isto só
    // leva o usuário até o lugar certo. `Action` simples (namespace System, isento da varredura de
    // cobertura de UiPrompts) com default de produção; teste injeta um espião sem abrir nada de verdade.
    private readonly Action _abrirDefaultApps;
    // Callback que APLICA a posição do menu de anotação AO VIVO (produção: seta
    // `MainViewModel.MenuAnotacaoNaBarraLateral`, cuja mudança troca a Visibility da pílula flutuante e da
    // tira do rail via bindings). Opcional com no-op seguro — mesma classe de risco de `_aplicarTema`/
    // `_applySupersampleFactor` (um teste que não injeta nada nunca toca a MainViewModel/UI).
    private readonly Action<PosicaoMenuAnotacao> _aplicarPosicaoMenuAnotacao;

    private UpdateService? _service;

    public const int AbaGeral = 0;
    public const int AbaDigitalizacao = 1;

    /// v2.22.0: "Navegadores e leitor padrão" (aba Geral).
    public NavegadoresViewModel Navegadores { get; }

    /// Digitalizar (Tarefa 6): a aba "Digitalização" (tem "Salvar" próprio — ver o VM).
    public ConfiguracoesDigitalizacaoViewModel Digitalizacao { get; }

    /// Aba aberta (0 = Geral, 1 = Digitalização). O menu da bandeja abre direto na Digitalização.
    [ObservableProperty] private int abaSelecionada;

    /// Fechar o diálogo (Fechar/Esc/Alt+F4) com alterações pendentes na aba Digitalização: mostra a aba e pergunta
    /// (revisão final, Minor 10 — antes salvava sem perguntar e PRENDIA o diálogo com uma pasta ruim).
    /// Salvar = grava (pasta ruim: false, o erro fica na aba, e fechar de novo pergunta de novo); Descartar = volta ao
    /// salvo e fecha; Cancelar = fica. Sem pendências fecha direto, sem perguntar.
    public async Task<bool> PodeFecharAsync(Func<CloseConfirmation> perguntar)
    {
        if (!Digitalizacao.TemAlteracoes) return true;
        AbaSelecionada = AbaDigitalizacao;
        switch (perguntar())
        {
            case CloseConfirmation.Save:
                return await Digitalizacao.SalvarAsync();
            case CloseConfirmation.Discard:
                Digitalizacao.Descartar();
                return true;
            default:
                return false;
        }
    }

    /// Estado do toggle "Nitidez extra do texto" — inicializado da config PERSISTIDA
    /// (`AppConfig.NitidezExtra`) no construtor, então reabrir o diálogo sempre mostra o estado real,
    /// não um default hardcoded. `OnNitidezExtraChanged` abaixo persiste E propaga pro callback de
    /// re-render — mesmo padrão "1 propriedade observável, 1 partial void reage" já usado por
    /// `DocumentViewModel.SupersampleFactor`/`OnSupersampleFactorChanged`.
    [ObservableProperty] private bool nitidezExtra;

    /// Estado da opção "Menu de anotação na barra lateral" (Plano 17, Task 3) — inicializado da config
    /// PERSISTIDA (`AppConfig.PosicaoMenuAnotacao`) no construtor. Marcado = BarraLateral (tira vertical no
    /// rail); desmarcado = Flutuante (a pílula do centro-inferior, padrão). `OnMenuAnotacaoNaBarraLateralChanged`
    /// persiste E aplica ao vivo — mesmo padrão de `TemaEscuro`/`NitidezExtra` acima.
    [ObservableProperty] private bool menuAnotacaoNaBarraLateral;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BaixarEInstalarCommand))]
    [NotifyCanExecuteChangedFor(nameof(VerificarAtualizacaoCommand))]
    private ConfiguracoesEstado estado = ConfiguracoesEstado.Ocioso;

    [ObservableProperty] private string? mensagemErro;
    [ObservableProperty] private UpdateInfo? atualizacaoDisponivel;
    [ObservableProperty] private long bytesBaixados;
    [ObservableProperty] private long bytesTotais;
    [ObservableProperty] private string? caminhoArquivoBaixado;

    public bool IsOcioso => Estado == ConfiguracoesEstado.Ocioso;
    public bool IsVerificando => Estado == ConfiguracoesEstado.Verificando;
    public bool IsAtualizado => Estado == ConfiguracoesEstado.Atualizado;
    public bool IsErro => Estado == ConfiguracoesEstado.Erro;
    public bool IsDisponivel => Estado == ConfiguracoesEstado.Disponivel;
    public bool IsBaixando => Estado == ConfiguracoesEstado.Baixando;
    public bool IsAguardandoInstalacao => Estado == ConfiguracoesEstado.AguardandoInstalacao;

    /// "Verificar atualização" continua oferecido depois de um erro ou de já estar atualizado (permite
    /// tentar de novo) — só se esconde enquanto uma verificação/download já está em andamento ou um
    /// resultado que tem seu PRÓPRIO botão de ação (Disponível -> "Baixar e instalar") está em tela.
    public bool PodeVerificar => Estado is ConfiguracoesEstado.Ocioso or ConfiguracoesEstado.Atualizado or ConfiguracoesEstado.Erro;

    private readonly Action<Exception> _logCrash;

    public ConfiguracoesViewModel(
        Func<bool> confirmCloseAllDocuments,
        Action<string> startInstaller,
        Action shutdown,
        Func<IUpdateSource>? createSource = null,
        IConfirmInstallUpdateService? confirmInstall = null,
        Action<Exception>? logCrash = null,
        AppConfig? config = null,
        Action<double>? applySupersampleFactor = null,
        Action<PosicaoMenuAnotacao>? aplicarPosicaoMenuAnotacao = null,
        Action? abrirDefaultApps = null,
        ConfiguracoesDigitalizacaoViewModel? digitalizacao = null,
        int abaInicial = AbaGeral,
        Func<Task>? prepararParaAtualizar = null,
        Action? desfazerPreparo = null,
        NavegadoresViewModel? navegadores = null)
    {
        _prepararParaAtualizar = prepararParaAtualizar;
        _desfazerPreparo = desfazerPreparo;
        _confirmCloseAllDocuments = confirmCloseAllDocuments;
        _startInstaller = startInstaller;
        _shutdown = shutdown;
        _createSource = createSource ?? UiPrompts.CreateUpdateSource;
        _confirmInstall = confirmInstall ?? UiPrompts.CreateConfirmInstallUpdate();
        // I3 (revisão de segurança, herdada da migração): mesmo precedente de
        // `SingleInstanceLaunchGate.ShouldContinueLaunch` (App.xaml.cs) — `CrashLog.Append` passado como
        // DELEGATE, não chamado direto — permite um teste injetar um sink que NÃO escreve no %AppData%
        // real da máquina.
        _logCrash = logCrash ?? CrashLog.Append;
        _config = config ?? new AppConfig(AppConfig.DefaultDirectory);
        _applySupersampleFactor = applySupersampleFactor ?? (_ => { });
        _aplicarPosicaoMenuAnotacao = aplicarPosicaoMenuAnotacao ?? (_ => { });
        // v2.22.0: seção "Navegadores e leitor padrão" — serviços do Windows (ServicosDeNavegadores.Atual, posto pelo App)
        // ou inertes; o botão do leitor padrão abre a tela certa (página do mPDF no Windows 11).
        Navegadores = navegadores ?? NavegadoresViewModel.CriarPadrao();
        _abrirDefaultApps = abrirDefaultApps ?? (() => Navegadores.TornarPadraoCommand.Execute(null));
        // Digitalizar (Tarefa 6): a aba "Digitalização" — dependências do App (ServicosDaConfigDigitalizacao.Atual)
        // ou inertes; tipo de mPdf.App.ViewModels (isento da varredura de UiPrompts: nenhum diálogo real escondido).
        Digitalizacao = digitalizacao ?? ConfiguracoesDigitalizacaoViewModel.CriarPadrao(_config);
        abaSelecionada = abaInicial;
        // Plano 17 (Task 3): estado inicial lido direto no campo -- NÃO dispara OnMenuAnotacaoNaBarraLateralChanged
        // (mesmo raciocínio de nitidezExtra: é o estado INICIAL, não uma mudança de UI).
        menuAnotacaoNaBarraLateral = _config.PosicaoMenuAnotacao == PosicaoMenuAnotacao.BarraLateral;
        nitidezExtra = _config.NitidezExtra; // lido direto no campo -- NÃO dispara OnNitidezExtraChanged
        // (não é uma mudança de UI, é o estado INICIAL; disparar o handler aqui re-gravaria a config com
        // o MESMO valor que acabou de ser lido dela e chamaria o callback de re-render sem necessidade
        // nenhuma -- nenhum documento existe ainda quando este VM é construído por MainViewModel.Configuracoes).
    }

    partial void OnEstadoChanged(ConfiguracoesEstado value)
    {
        OnPropertyChanged(nameof(IsOcioso));
        OnPropertyChanged(nameof(IsVerificando));
        OnPropertyChanged(nameof(IsAtualizado));
        OnPropertyChanged(nameof(IsErro));
        OnPropertyChanged(nameof(IsDisponivel));
        OnPropertyChanged(nameof(IsBaixando));
        OnPropertyChanged(nameof(IsAguardandoInstalacao));
        OnPropertyChanged(nameof(PodeVerificar));
    }

    /// Toggle "Nitidez extra do texto" — persiste na config JÁ (não espera "Fechar") e re-renderiza todo
    /// documento ABERTO agora, via o callback do chamador. Mesmo padrão exato de
    /// `DocumentViewModel.OnSupersampleFactorChanged`.
    partial void OnNitidezExtraChanged(bool value)
    {
        _config.NitidezExtra = value;
        _applySupersampleFactor(value ? DocumentViewModel.NitidezExtraSupersampleFactor : 1.0);
    }

    /// Opção "Menu de anotação na barra lateral" (Plano 17, Task 3) — persiste na config JÁ (não espera
    /// "Fechar") e aplica AO VIVO via o callback (a MainViewModel troca a Visibility da pílula flutuante
    /// e da tira do rail, sem recriar a janela). Mesmo padrão dos demais toggles.
    partial void OnMenuAnotacaoNaBarraLateralChanged(bool value)
    {
        var pos = value ? PosicaoMenuAnotacao.BarraLateral : PosicaoMenuAnotacao.Flutuante;
        _config.PosicaoMenuAnotacao = pos;
        _aplicarPosicaoMenuAnotacao(pos);
    }

    /// Plano 23: "Tornar o mPDF o leitor padrão" — abre a tela de Aplicativos padrão do Windows (o Windows 11 não
    /// permite auto-definir; a escolha é do usuário). v2.22.0: na página do mPDF quando o Windows aceita
    /// (`NavegadoresViewModel.TornarPadrao`).
    [RelayCommand]
    private void DefinirLeitorPadrao() => _abrirDefaultApps();

    // Minor (revisão): reentrância — sem este guard, cliques repetidos em "Verificar atualização"
    // enquanto uma checagem já está em voo (`Estado == Verificando`) disparariam `VerificarAtualizacao`
    // de novo, descartando (`_service?.Dispose()`) o `UpdateService`/`HttpClient` da chamada ANTERIOR
    // ainda em uso pelo `await _service.VerificarAsync()` dela — mesmo risco de corrida que
    // `CanBaixar`/`BaixarEInstalarCommand` já evita pro download (padrão espelhado aqui).
    private bool CanVerificar() => Estado != ConfiguracoesEstado.Verificando;

    /// "Verificar atualização" — ÚNICO comando que constrói `UpdateService` (ver doc XML da classe). Um
    /// `_service` anterior (de uma verificação prévia nesta mesma sessão do diálogo) é descartado antes
    /// de trocar — evita acumular `HttpClient`s vivos a cada "tentar de novo".
    [RelayCommand(CanExecute = nameof(CanVerificar))]
    private async Task VerificarAtualizacao()
    {
        Estado = ConfiguracoesEstado.Verificando;
        MensagemErro = null;
        AtualizacaoDisponivel = null;

        _service?.Dispose();
        _service = new UpdateService(_createSource()); // ÚNICO ponto de construção em todo o app
        var resultado = await _service.VerificarAsync();

        switch (resultado.Status)
        {
            case UpdateCheckStatus.Disponivel:
                AtualizacaoDisponivel = resultado.Info;
                Estado = ConfiguracoesEstado.Disponivel;
                // T3 (Plano 18) — fluxo enxuto: em vez de deixar só a tela (com o botão "Baixar e
                // instalar") esperando um clique, pergunta de cara com um prompt CURTO. Aprovado -> baixa
                // AUTOMATICAMENTE (mesmo caminho de código do botão -- `BaixarEInstalar` abaixo, chamado
                // direto como método comum, não via `ICommand`). Recusado -> Estado permanece Disponivel,
                // e o botão "Baixar e instalar" na tela continua servindo de fallback manual (usuário pode
                // mudar de ideia depois sem precisar clicar "Verificar atualização" de novo).
                if (_confirmInstall.Confirm($"Nova versão {resultado.Info!.TagVersao} disponível — Atualizar agora?"))
                {
                    await BaixarEInstalar();
                }
                break;
            case UpdateCheckStatus.Atualizado:
                Estado = ConfiguracoesEstado.Atualizado;
                break;
            case UpdateCheckStatus.Erro:
            default:
                MensagemErro = resultado.MensagemErro;
                Estado = ConfiguracoesEstado.Erro;
                break;
        }
    }

    private bool CanBaixar() => Estado == ConfiguracoesEstado.Disponivel;

    /// "Baixar e instalar" — reusa `_service` (construído por `VerificarAtualizacao`, nunca reconstruído
    /// aqui). Cancelamento genuíno (se algum dia uma UI de cancelar for oferecida) volta pro estado
    /// Disponível, oferecendo tentar de novo, sem tratar como erro.
    [RelayCommand(CanExecute = nameof(CanBaixar))]
    private async Task BaixarEInstalar()
    {
        if (_service is null || AtualizacaoDisponivel is not { } info) return;

        Estado = ConfiguracoesEstado.Baixando;
        BytesBaixados = 0;
        BytesTotais = info.TamanhoBytes;
        var progresso = new Progress<(long Baixados, long Total)>(p =>
        {
            BytesBaixados = p.Baixados;
            BytesTotais = p.Total;
        });

        DownloadResult resultado;
        try
        {
            resultado = await _service.BaixarEVerificarAsync(info, progresso, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            Estado = ConfiguracoesEstado.Disponivel;
            return;
        }

        if (resultado.Status == DownloadStatus.Recusado)
        {
            MensagemErro = resultado.MensagemErro;
            Estado = ConfiguracoesEstado.Erro;
            return;
        }

        await ProsseguirComInstalacaoAsync(resultado.Arquivo!);
    }

    /// Contínuação pós-download: prompt "fechar e instalar agora?" -> resolver documentos sujos pelo
    /// fluxo JÁ EXISTENTE (`_confirmCloseAllDocuments`) -> iniciar o instalador -> encerrar o app, NESTA
    /// ORDEM (o instalador precisa estar rodando ANTES do processo atual encerrar). Qualquer recusa
    /// (prompt ou documento sujo não resolvido) mantém o arquivo já verificado no disco e avisa onde ele
    /// está — nunca apaga um download que já passou pela verificação de hash só porque a instalação foi
    /// adiada.
    ///
    /// `internal` (não `private`) de propósito: testável DIRETAMENTE com um `UpdateService.
    /// VerifiedUpdateFile` real (obtido pelo caminho legítimo `UpdateService.VerifyAndFinalize` sobre um
    /// arquivo real em disco), sem precisar de rede nenhuma para o passo de DOWNLOAD em si — ver
    /// `ConfiguracoesViewModelTests.ProsseguirComInstalacao_*`.
    internal async Task ProsseguirComInstalacaoAsync(UpdateService.VerifiedUpdateFile arquivo)
    {
        // T3 (Plano 18): mensagem enxuta, mas com a nota discreta do UAC embutida -- o usuário precisa
        // saber que o 1 clique de permissão do Windows que vai aparecer em seguida é ESPERADO (instalador
        // silencioso da T2 ainda passa pelo UAC -- não há bypass de elevação).
        if (!_confirmInstall.Confirm("Fechar e atualizar? Vai aparecer uma permissão do Windows e o mPDF reabre atualizado."))
        {
            CaminhoArquivoBaixado = arquivo.CaminhoArquivo;
            Estado = ConfiguracoesEstado.AguardandoInstalacao;
            return;
        }

        if (!_confirmCloseAllDocuments())
        {
            CaminhoArquivoBaixado = arquivo.CaminhoArquivo;
            Estado = ConfiguracoesEstado.AguardandoInstalacao;
            return;
        }

        if (_prepararParaAtualizar is not null)
        {
            try { await _prepararParaAtualizar(); }
            catch (Exception ex) { _logCrash(ex); }
        }

        // I3 (revisão de segurança/robustez, herdada da migração): `_startInstaller` (produção:
        // `Process.Start`) pode lançar por motivos fora do controle do app — try/catch amplo aceitável
        // aqui pelos mesmos motivos documentados na versão original em `SobreViewModel`.
        try
        {
            _startInstaller(arquivo.CaminhoArquivo);
        }
        catch (Exception ex)
        {
            _logCrash(ex);
            try { _desfazerPreparo?.Invoke(); }
            catch (Exception ex2) { _logCrash(ex2); }
            CaminhoArquivoBaixado = arquivo.CaminhoArquivo;
            MensagemErro = $"Não foi possível iniciar a atualização. O arquivo baixado está em: {arquivo.CaminhoArquivo}";
            Estado = ConfiguracoesEstado.Erro;
            return;
        }

        _shutdown();
    }
}
