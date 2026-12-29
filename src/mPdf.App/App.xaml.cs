using System.Configuration;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using mPdf.App.Services;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Services.Navegadores;
using Microsoft.Toolkit.Uwp.Notifications;

namespace mPdf.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    // Obs 21 (revisão final pré-merge) — helper PURO/testável que decide taxa+reentrância; ver doc XML
    // de CrashDialogGate pros 3 eixos. 1 instância por processo (mesma vida do handler registrado
    // abaixo), nunca recriada entre exceções.
    private readonly CrashDialogGate _crashDialogGate = new();

    // Item 1 (revisão final pré-merge) — 3 redes de ÚLTIMA LINHA contra exceção não tratada, uma por
    // ORIGEM possível num app WPF:
    //   (a) DispatcherUnhandledException — a thread de UI; a mais provável na prática (ex.: um catch
    //       tipado que a revisão não cobriu escapando de um RelayCommand `async void`). Tenta
    //       CONTINUAR (`e.Handled = true`) — deixar propagar mata o processo incondicionalmente, e um
    //       erro de UI isolado não deveria custar um documento inteiro (talvez ainda não salvo).
    //   (b) TaskScheduler.UnobservedTaskException — uma Task fire-and-forget cuja falha ninguém
    //       observou; sem `SetObserved()`, o finalizer relança na thread de finalização, derrubando o
    //       processo de um jeito imprevisível e sem contexto nenhum.
    //   (c) AppDomain.CurrentDomain.UnhandledException — qualquer exceção não tratada em QUALQUER
    //       thread que o CLR já decidiu usar para MATAR o processo (terminating): não há como
    //       continuar nem mostrar UI de forma confiável aqui, só logar best-effort antes do fim.
    // `CrashLog.Append` é a ÚNICA responsável por escrever no disco (nunca lança — ver doc XML lá),
    // então nenhum dos 3 handlers abaixo precisa do próprio try/catch pra proteger o handler em si.
    //
    // NÃO TESTÁVEL headless por natureza: os 3 disparam de dentro do laço de mensagens do WPF (ou de um
    // finalizer/terminação de processo) — não há como provocar `DispatcherUnhandledException` de verdade
    // sem um `Dispatcher.Run()` bombeando a fila (só `ViewerIntegrationTests`/`PrintServiceTests` rodam
    // numa thread STA dedicada assim, e mesmo lá não há um jeito limpo de forçar a exceção ESCAPAR do
    // command até o Dispatcher sem simular o próprio bug que o handler existe para pegar), e um teste
    // não pode provocar `AppDomain.UnhandledException` (terminating) sem matar o PROCESSO DE TESTE
    // inteiro. O que É testável — e testado (`CrashLogTests`) — é o helper de log que os 3 chamam.

    // Task 1 (Plano 6): instância única — ver doc XML de ISingleInstanceService/SingleInstanceService
    // pro protocolo completo (mutex nomeado + pipe nomeado, endurecido). Fica vivo pela vida inteira
    // do PROCESSO primário (Dispose só em OnExit); numa instância SECUNDÁRIA o campo é descartado
    // (Shutdown chamado logo em seguida, ver OnStartup) sem nunca precisar sobreviver além disto.
    private SingleInstanceService? _singleInstance;

    // Plano 18 (Task 2): mutex `Global\` de PRESENÇA que o instalador silencioso (`AppMutex=` do
    // `mpdf.iss`) usa para detectar esta instância e esperá-la fechar (`CloseApplications=yes`) antes de
    // trocar os arquivos do .exe em uso. SEGURADO pela vida inteira do processo (mantido neste campo,
    // liberado em `OnExit`) — enquanto qualquer handle ao objeto nomeado existir, o Inno o vê. INDEPENDENTE
    // do `SingleInstanceService` acima (que é por usuário+sessão e cuja lógica de abrir-por-duplo-clique
    // NÃO é tocada): este é só um farol de presença, não participa de nenhuma decisão de instância única.
    // Best-effort (ver `SilentUpdateInstaller.AcquireAppMutex`): uma falha ao criar o objeto Global NUNCA
    // pode impedir o app de abrir.
    private Mutex? _updateAppMutex;

    // Digitalizar (Tarefa 6): Digitalização rápida (ícone da bandeja, atalho global, Run, notificações) — só na
    // instância primária; null se a montagem falhou (o mPDF abre normalmente sem ela).
    private DigitalizacaoRapidaNoApp? _rapida;

    // Revisão final (C1, I1, I2): a ordem dos passos de saída (Sair do ícone, "Atualizar", pedido do instalador) mora no
    // SaidaDoApp (testado com fakes); aqui só os delegates. O ouvinte escuta o evento GLOBAL "encerrar para atualizar"
    // que o [Code] do mpdf.iss sinaliza antes de conferir o farol `_updateAppMutex`.
    private SaidaDoApp? _saida;
    private OuvinteDeEncerramento? _ouvinteDeEncerramento;

    protected override void OnStartup(StartupEventArgs e)
    {
        // v2.22.0: `--navegadores=ligar|desligar|instalacao` (instalador, desinstalador, RMM como SYSTEM e a chave das
        // Configurações via UAC) grava/apaga as políticas dos navegadores e SAI — antes de qualquer outro modo, sem
        // janela, sem instância única, sem bandeja, sem config do usuário. Precisa de admin: sem ele, código 5.
        var cmdNavegadores = LinhaDeComandoNavegadores.Ler(e.Args);
        if (cmdNavegadores != ComandoNavegadores.Nenhum)
        {
            var r = LinhaDeComandoNavegadores.Executar(cmdNavegadores,
                new GravadorDePoliticas(new RegistroDaMaquinaWindows()));
            if (r.Erro) Services.ConsoleStatus.EscreverErro(r.Linha);
            else Services.ConsoleStatus.Escrever(r.Linha);
            // Revisão (M4): o erros.log é lido como registro de FALHAS — só o erro vai para lá (o sucesso fica no stdout).
            if (r.Erro) { try { CrashLog.Append(new Exception("[navegadores-cli] " + r.Linha)); } catch { } }
            Shutdown(r.Codigo);
            return;
        }

        // Atualizacao por linha de comando (RMM/mTI): /checkupdate (so verifica) e /update (silencioso).
        // ANTES da instancia unica; processo efemero (Shutdown com exit code). Task.Run OBRIGATORIO:
        // durante OnStartup o WPF ja instalou o DispatcherSynchronizationContext e bloquear a async
        // diretamente travaria (deadlock) — Task.Run escapa o contexto de UI.
        var cmdUpdate = e.Args.Length > 0 ? e.Args[0].ToLowerInvariant() : "";
        if (cmdUpdate is "/checkupdate" or "/update")
        {
            var runner = new Services.SilentUpdateRunner();
            var status = System.Threading.Tasks.Task.Run(() => cmdUpdate == "/update"
                ? runner.AtualizarAsync(System.Threading.CancellationToken.None)
                : runner.VerificarAsync(System.Threading.CancellationToken.None)).GetAwaiter().GetResult();
            var linha = Services.SilentUpdateRunner.FormatarStatus(cmdUpdate, status);
            Services.ConsoleStatus.Escrever(linha);
            try { CrashLog.Append(new Exception("[update-cli] " + linha)); } catch { } // trilha no log de diagnostico
            Shutdown(Services.SilentUpdateRunner.MapearExitCode(status.Resultado));
            return;
        }

        // Impressao pelo menu de contexto (/print, /printadv): processo efemero que imprime e encerra,
        // ANTES da instancia unica (nao vira aba de um editor aberto) e SEM materializar a MainWindow
        // (mesmo mecanismo de Shutdown()-antes-de-base.OnStartup ja usado abaixo pro argPath).
        var ctxImpressao = Services.ImpressaoContextoService.Parse(e.Args);
        if (ctxImpressao.Modo != Services.ModoImpressaoContexto.Nenhum)
        {
            try
            {
                // Fechar o dialogo da senha (PDF protegido, v2.24) nao pode encerrar o app antes de imprimir: ele e a
                // unica janela nesta hora. Este bloco sempre termina no Shutdown() explicito.
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                // Aplica o tema persistido (mesma chamada de baixo) ANTES de mostrar qualquer dialogo: esta instancia
                // efemera nunca chega la (Shutdown() logo abaixo), entao sem isto o dialogo de imprimir e o da senha
                // sempre abriam no tema Escuro default. Best-effort (AppConfig.Load trata JsonException) e ja protegido
                // pelo try/catch externo deste bloco -> CrashLog -> Shutdown.
                Services.ThemeService.AplicarNoApp(new mPdf.Documents.AppConfig(mPdf.Documents.AppConfig.DefaultDirectory).ThemeMode);

                if (ctxImpressao.Modo == Services.ModoImpressaoContexto.Silencioso)
                {
                    Services.ImpressaoContextoService.ImprimirSilencioso(
                        ctxImpressao.Caminho, new Services.ImpressoraPadraoReal(),
                        msg => MessageBox.Show(msg, "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning));
                }
                else // Avancado
                {
                    if (string.IsNullOrWhiteSpace(ctxImpressao.Caminho) || !System.IO.File.Exists(ctxImpressao.Caminho))
                        MessageBox.Show("Arquivo PDF nao encontrado ou invalido.", "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
                    else
                    {
                        var session = Services.AberturaComSenha.Abrir(ctxImpressao.Caminho, Services.UiPrompts.CreateSenhaDePdfDialog());
                        if (session is not null) // null = cancelou a senha
                            new Views.DialogoImpressao(session, System.IO.Path.GetFileNameWithoutExtension(ctxImpressao.Caminho)).ShowDialog();
                    }
                }
            }
            catch (System.Exception ex) { CrashLog.Append(ex); MessageBox.Show($"Nao foi possivel imprimir: {ex.Message}", "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning); }
            Shutdown();
            return;
        }

        // Digitalizar (Tarefa 6): argumentos do modo rápido (ver ArgumentosDeInicio). `--limpar-notificacoes` é da
        // desinstalação: limpa e sai, sem instância única nem janela.
        var inicio = ArgumentosDeInicio.Ler(e.Args);
        if (inicio.LimparNotificacoes)
        {
            DigitalizacaoRapidaNoApp.LimparNotificacoes();
            Shutdown();
            return;
        }
        // `-ToastActivated`: o Windows relançou o exe por um clique num toast com o mPDF FECHADO (com ele aberto, o
        // clique chega direto no OnActivated da primária). Espera a ativação (até 5 s): "Abrir pasta" só abre o
        // Explorer e sai; "Abrir arquivo" vira um caminho puro que segue pela instância única como um .pdf do Explorer.
        string? arquivoDoToast = null;
        if (inicio.ToastAtivado)
        {
            var decisao = EsperarAtivacaoDoToast(TimeSpan.FromSeconds(5));
            if (decisao.PastaParaMostrar is { } pasta)
            {
                DigitalizacaoRapidaNoApp.MostrarNaPasta(pasta);
                Shutdown();
                return;
            }
            arquivoDoToast = decisao.LinhaParaPrimaria;
        }

        // v2.13.0 — verbo /assinar <pdf> (chamado pelo mOffice depois de exportar um PDF). Roteado AQUI,
        // na mesma posição do /print (ANTES da instância única), mas NÃO é efêmero: o PDF abre numa aba
        // do editor e o comando de assinar do documento roda em seguida. Sem caminho -> erro e sai. Com
        // caminho: se esta instância virar a primária, abre+assina depois que a janela carregar (ver o
        // BeginInvoke no fim deste método); se já houver uma primária, encaminha pelo pipe a linha de
        // COMANDO `?assinar|<caminho absoluto>` (ver ProtocoloInstanciaUnica) em vez do caminho puro.
        var ctxAssinar = Services.AssinarContextoService.Parse(e.Args);
        if (ctxAssinar.Assinar && ctxAssinar.Caminho is null)
        {
            MessageBox.Show("Informe o arquivo PDF a assinar: mPdf.App.exe /assinar \"arquivo.pdf\"",
                "mPDF", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }
        ComandoInstancia? comandoInicial = ctxAssinar.Assinar
            ? new ComandoInstancia(VerboInstancia.Assinar, Services.AssinarContextoService.CaminhoAbsoluto(ctxAssinar.Caminho!))
            : null;

        // Task 2 (Plano 6, associação .pdf) + Task 2 (Plano 7, imagens): args[0] é o caminho que o
        // Windows passa ao abrir um .pdf/.jpg/.jpeg/.png associado a este .exe (ou uma linha de comando
        // manual) — só aceito se realmente parecer um desses formatos; qualquer outro argumento em
        // args[0] é ignorado (nunca tenta abrir algo que claramente não é PDF nem imagem). Uma imagem
        // forwardada aqui converte+abre pelo MESMO caminho que qualquer outra: `MainWindow.ViewModel.
        // OpenPath` (abaixo, e em `HandleExternalPathAsync`) já ramifica pra conversão sozinho — ver
        // `ImportacaoDeArquivos.TipoDe`/`MainViewModel.OpenConvertedAsNewDocument`, testado no nível de VM
        // (`MainViewModelTests`), nunca aqui (este arquivo não é testável headless — ver doc XML da
        // classe).
        string? argPath = e.Args.Length > 0 && IsSupportedOpenArgument(e.Args[0])
            ? e.Args[0]
            : arquivoDoToast;

        // Instância única ANTES de qualquer outra coisa: se o mutex nomeado já está tomado, esta é uma
        // instância SECUNDÁRIA — `TryAcquire` já encaminha `argPath` (se houver) pro pipe da PRIMÁRIA
        // por dentro. `Shutdown()` chamado AQUI, ANTES de `base.OnStartup(e)`, impede a janela do
        // `StartupUri` de sequer ser criada: o framework só materializa essa janela (`DoStartup`,
        // interno à `Application`) DEPOIS que este `OnStartup` retornar, checando se a aplicação já não
        // está encerrando — `Shutdown()` seta essa flag antes, então nenhuma janela chega a piscar na
        // tela pra uma instância secundária (decisão registrada/fonte no relatório da Task 1).
        _singleInstance = new SingleInstanceService(SingleInstanceNames.MutexName, SingleInstanceNames.PipeName);

        // Item 3 (revisão pós-Task 1): assina PathReceived ANTES de TryAcquire, não depois. TryAcquire
        // já dispara o Task.Run do listener quando vira primária (ver SingleInstanceService) — entre
        // aquele Task.Run começar e uma linha ANTIGA (embaixo, depois de base.OnStartup) assinar o
        // evento, uma 2ª instância que conectasse EXATAMENTE nessa janela minúscula teria seu caminho
        // silenciosamente perdido (PathReceived disparando sem nenhum assinante). Assinar primeiro
        // fecha essa janela — inofensivo pro caso comum (instância PRIMÁRIA de verdade, listener nem
        // começou a aceitar ainda) e pro caso SECUNDÁRIO (TryAcquire abaixo nunca inicia listener
        // nenhum, então PathReceived nunca dispara nesta instância de qualquer forma).
        _singleInstance.PathReceived += OnPathReceivedFromOtherInstance;
        _singleInstance.CommandReceived += OnCommandReceivedFromOtherInstance; // v2.13.0, mesma regra (antes de TryAcquire)

        // Item 1 (revisão pós-Task 1): instância única é BEST-EFFORT — uma falha em TryAcquire (ex.:
        // mutex nomeado já existindo com um tipo de handle incompatível, ou permissão negada) NUNCA
        // pode impedir o app de abrir. `ShouldContinueLaunch` captura qualquer exceção, registra em
        // CrashLog (chamável a qualquer momento, mesmo ANTES dos 3 handlers de crash abaixo serem
        // registrados — ver doc XML da classe) e devolve true — falha ABERTA: segue como lançamento
        // normal (só perde a proteção de instância única NESTA sessão).
        // v2.13.0: com /assinar, o que vai pro pipe é a linha de COMANDO (argPath é null nesse caso —
        // args[0] é "/assinar", que não passa em IsSupportedOpenArgument).
        // Digitalizar (Tarefa 6): sem arquivo nem comando, encaminha `?digitalizar|` / `?bandeja|` / `?mostrar|` (a
        // primária pode estar escondida no ícone — abrir o mPDF de novo mostra a janela).
        string? linhaParaEncaminhar = comandoInicial is { } cmdEnc
            ? ProtocoloInstanciaUnica.MontarLinha(cmdEnc.Verbo, cmdEnc.Caminho)
            : argPath ?? inicio.LinhaParaPrimaria;
        if (!SingleInstanceLaunchGate.ShouldContinueLaunch(_singleInstance, linhaParaEncaminhar, CrashLog.Append))
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // Plano 18 (Task 2): adquire o mutex `Global\` de presença para o instalador silencioso (ver o
        // campo `_updateAppMutex`). Best-effort — captura QUALQUER exceção (ex.: sem privilégio para criar
        // objeto no namespace `Global\`), registra em CrashLog (chamável mesmo antes dos handlers de crash
        // abaixo) e SEGUE: uma falha aqui só significa que o instalador não vai esperar por este mutex
        // (recai no fechamento por janela do `CloseApplications`), nunca impedir o app de abrir.
        AdquirirFarolDoInstalador();

        // Revisão final C1: escuta o pedido do instalador (todas as sessões). Melhor esforço: sem o evento, o mPDF abre
        // do mesmo jeito (só a atualização silenciosa com o mPDF aberto volta a depender do usuário fechar).
        if (SinalDeEncerramentoGlobal.AbrirOuCriar(SingleInstanceNames.EncerrarParaAtualizarEventName) is { } sinal)
            _ouvinteDeEncerramento = new OuvinteDeEncerramento(sinal,
                () => Dispatcher.BeginInvoke(new Action(() => _ = AoPedidoDeAtualizacaoAsync())));

        // Plano 14 (Task 1): aplica o TEMA persistido (AppConfig.ThemeMode, default Escuro) ANTES da
        // MainWindow do StartupUri ser materializada (o framework só a cria DEPOIS que este OnStartup
        // retorna — ver comentário em argPath acima). App.xaml já mescla Tokens.Escuro por padrão, então
        // isto só troca de fato quando o usuário escolheu Claro numa sessão anterior; nos dois casos a
        // janela nasce já com o tema certo, sem flash. Best-effort: uma leitura de config corrompida cai
        // no default seguro (AppConfig.Load trata JsonException), e AplicarNoApp opera sobre
        // Application.Current.Resources (existe neste ponto).
        Services.ThemeService.AplicarNoApp(new mPdf.Documents.AppConfig(mPdf.Documents.AppConfig.DefaultDirectory).ThemeMode);

        // v2.22.0: serviços REAIS dos navegadores/leitor padrão (Configurações e convite) só no lançamento normal; fora
        // dele (testes, sondas) as Configurações usam os inertes.
        ServicosDeNavegadores.Atual = ServicosDeNavegadores.DoWindows();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // Digitalizar (Tarefa 6): a janela é criada AQUI (sem StartupUri) para poder nascer escondida no `--bandeja`
        // / `--digitalizar`. Fecha o app quando ELA fecha (não quando a última janela fecha: o diálogo de
        // configurações aberto pelo ícone, com a janela escondida, não pode encerrar o mPDF ao fechar).
        var janela = new MainWindow();
        MainWindow = janela;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        try
        {
            _rapida = new DigitalizacaoRapidaNoApp(Dispatcher, MostrarJanela,
                () => janela.ViewModel.AbrirConfiguracoes(ViewModels.ConfiguracoesViewModel.AbaDigitalizacao), SairAsync);
            // Revisão final I8: sem ícone (Shell_NotifyIcon falhou) nunca esconde — nem ao fechar, nem no --bandeja.
            janela.EsconderAoFechar = () => _rapida is { } r && PoliticaDaBandeja.EsconderAoFechar(r.LerConfig(), r.TemIcone);
            ToastNotificationManagerCompat.OnActivated += OnToastActivated;
        }
        catch (Exception ex) { CrashLog.Append(ex); _rapida?.Dispose(); _rapida = null; }
        _saida = new SaidaDoApp(_rapida?.Servico,
            confirmarPendentes: () => janela.ViewModel.ConfirmCloseAll(),
            temPendentes: () => janela.ViewModel.TemDocumentosPendentes,
            modalAberto: () => System.Windows.Interop.ComponentDispatcher.IsThreadModal,
            fecharSemPerguntar: () => janela.FecharDeVerdade(semPerguntar: true),
            liberarFarol: LiberarFarolDoInstalador,
            readquirirFarol: AdquirirFarolDoInstalador);
        janela.ViewModel.PrepararParaAtualizar = _saida.PrepararParaAtualizarAsync;
        janela.ViewModel.DesfazerPreparoParaAtualizar = _saida.DesfazerPreparo;
        bool escondida = PoliticaDaBandeja.IniciarEscondida(inicio, argPath is not null || comandoInicial is not null, _rapida?.TemIcone == true);
        // v2.22.0: convite para escolher o mPDF como leitor padrão (nunca na linha de comando — saiu lá em cima — nem
        // com o config isolado de automação). Avaliado TODA vez que a janela passa a visível: no início normal e também
        // na primeira vez que a janela escondida na bandeja ("Iniciar com o Windows") aparece. O adiamento de dias e o
        // "não perguntar" ficam no VM. Some sozinho quando a pessoa volta da tela do Windows com o mPDF escolhido.
        if (ViewModels.ConviteLeitorPadraoViewModel.PermitidoNesteProcesso(Environment.GetEnvironmentVariable))
        {
            try
            {
                var convite = new ViewModels.ConviteLeitorPadraoViewModel(ServicosDeNavegadores.Atual ?? ServicosDeNavegadores.Inertes(),
                    new mPdf.Documents.AppConfig(mPdf.Documents.AppConfig.DefaultDirectory));
                janela.ViewModel.ConviteLeitorPadrao = convite;
                janela.Activated += (_, _) => convite.Reconferir();
                janela.IsVisibleChanged += (_, ev) =>
                {
                    if (ev.NewValue is true)
                        Dispatcher.BeginInvoke(new Action(convite.AoMostrarJanela), DispatcherPriority.ContextIdle);
                };
            }
            catch (Exception ex) { CrashLog.Append(ex); }
        }
        if (!escondida) janela.Show();
        if (inicio.Digitalizar && _rapida is { } rapida)
            Dispatcher.BeginInvoke(new Action(rapida.Acionar), DispatcherPriority.ContextIdle);

        if (argPath is not null)
        {
            // `MainWindow` (do `StartupUri`) ainda NÃO existe neste ponto — só é criada pelo PRÓPRIO
            // framework DEPOIS que este `OnStartup` retornar (mesmo mecanismo de `DoStartup` citado
            // acima). `BeginInvoke` com prioridade `ContextIdle` (mais baixa que `Loaded`/`Render`/
            // `Normal`/`Send`) agenda a continuação pra só rodar DEPOIS que o dispatcher já processou
            // tudo que tem prioridade maior — inclusive a criação/exibição da janela. Único hook
            // ASSÍNCRONO já disponível aqui (Obs 17: nunca fire-and-forget cego dentro de um
            // construtor) — isto É o fluxo correto, só adiado até a janela existir; a checagem
            // `IsLoaded`/`Loaded` dentro de `OpenExternalPathWhenWindowReady` é defesa adicional, não
            // depende cegamente da prioridade do dispatcher pra provar que a janela já carregou.
            Dispatcher.BeginInvoke(new Action(() => OpenExternalPathWhenWindowReady(argPath)), DispatcherPriority.ContextIdle);
        }
        else if (comandoInicial is { } cmdInicial)
        {
            // v2.13.0 (/assinar na 1ª instância): MESMO adiamento do argPath acima (ContextIdle + checagem
            // IsLoaded/Loaded) — só então `ExecutarComandoAsync` abre o PDF e, com o documento carregado
            // (o await de OpenPath só volta depois dele estar em Documents), dispara o SignCommand.
            Dispatcher.BeginInvoke(new Action(() => RunWhenWindowReady(vm => vm.ExecutarComandoAsync(cmdInicial))), DispatcherPriority.ContextIdle);
        }
    }

    /// Roda depois que o `DoStartup` interno do framework já criou e mostrou a `MainWindow` do
    /// `StartupUri` (ver comentário em `OnStartup`) — mesmo assim confere `null`/tipo e `IsLoaded` por
    /// defesa, nunca assume a garantia de prioridade do dispatcher cegamente.
    private void OpenExternalPathWhenWindowReady(string path) => RunWhenWindowReady(vm => vm.OpenPath(path));

    /// v2.13.0: generalização de `OpenExternalPathWhenWindowReady` (mesma checagem, ação qualquer sobre o
    /// VM) — usada também pelo /assinar da 1ª instância.
    private void RunWhenWindowReady(Func<ViewModels.MainViewModel, Task> acao)
    {
        if (Application.Current.MainWindow is not mPdf.App.MainWindow mw) return; // defensivo: não deveria faltar aqui
        if (mw.IsLoaded) { _ = acao(mw.ViewModel); return; }
        mw.Loaded += OnceLoaded;
        void OnceLoaded(object sender, RoutedEventArgs args)
        {
            mw.Loaded -= OnceLoaded;
            _ = acao(mw.ViewModel);
        }
    }

    /// Uma instância SECUNDÁRIA nova chegou (usuário abriu outro .pdf com o app já rodando) — abre
    /// numa aba NOVA (dedupe de `OpenPath` cobre reabrir o mesmo caminho) e tenta trazer a janela pra
    /// frente. Dispara na thread de BACKGROUND do listener do pipe — `BeginInvoke` faz o marshal pra
    /// UI antes de `HandleExternalPathAsync` tocar em `MainWindow`/`ViewModel`.
    private void OnPathReceivedFromOtherInstance(string path) =>
        Dispatcher.BeginInvoke(new Action(() => _ = HandleExternalPathAsync(path)));

    private async Task HandleExternalPathAsync(string path)
    {
        if (Application.Current.MainWindow is not mPdf.App.MainWindow mw) return;
        if (!mw.IsVisible) mw.Show(); // Tarefa 6: pode estar escondida no ícone da bandeja
        await mw.ViewModel.OpenPath(path);
        if (mw.WindowState == WindowState.Minimized) mw.WindowState = WindowState.Normal;
        // Limite do SO (documentado no brief da Task 1): o Windows pode recusar o foreground lock e só
        // piscar a barra de tarefas em vez de trazer a janela pra frente de verdade — aceito, mesmo
        // comportamento de outros leitores de PDF nesse cenário.
        mw.Activate();
    }

    /// v2.13.0: uma instância secundária encaminhou um COMANDO (`/assinar` com o mPDF já aberto). Mesmo
    /// marshal pra UI de `OnPathReceivedFromOtherInstance`.
    private void OnCommandReceivedFromOtherInstance(ComandoInstancia comando) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // Digitalizar (Tarefa 6): verbos sem caminho são do App (janela/ícone), não do MainViewModel.
            switch (comando.Verbo)
            {
                case VerboInstancia.Mostrar: MostrarJanela(); return;
                case VerboInstancia.Bandeja: return; // o ícone já existe nesta primária
                case VerboInstancia.Digitalizar: _rapida?.Acionar(); return;
                default: _ = HandleExternalCommandAsync(comando); return;
            }
        }));

    /// "Abrir mPDF" no menu do ícone e `?mostrar|`: mostra/restaura a janela (escondida no ícone ou minimizada).
    private void MostrarJanela()
    {
        if (Application.Current.MainWindow is not mPdf.App.MainWindow mw) return;
        if (!mw.IsVisible)
        {
            // Revisão final (Minor 16): com o processo vivo por semanas no ícone, a varredura dos temporários órfãos
            // (open-*/scan-*) não pode esperar o próximo login. Escondida não há aba aberta: nada em uso é varrido.
            _ = Task.Run(() =>
            {
                try { mPdf.Documents.DocumentSession.SweepOrphanConvertedImageDirectories(); }
                catch (Exception ex) { CrashLog.Append(ex); }
            });
            mw.Show();
        }
        if (mw.WindowState == WindowState.Minimized) mw.WindowState = WindowState.Normal;
        mw.Activate();
    }

    /// "Sair" no menu do ícone (revisão final I2): pergunta pelos documentos pendentes PRIMEIRO; só então finaliza um
    /// lote em andamento (salva as páginas) e fecha DE VERDADE sem perguntar de novo. Cancelar = o motor nem é encerrado
    /// (ícone e atalho continuam funcionando). Fechar a MainWindow encerra o app (OnMainWindowClose).
    private async Task SairAsync()
    {
        if (_saida is { } s) await s.SairAsync();
        else Shutdown();
    }

    /// Revisão final C1: o instalador pediu (evento global). Instância sem pendências salva o lote, solta tudo e sai.
    private async Task AoPedidoDeAtualizacaoAsync()
    {
        try { if (_saida is { } s) await s.AoPedidoDeAtualizacaoAsync(); }
        catch (Exception ex) { CrashLog.Append(ex); }
    }

    /// Plano 18 (Task 2): farol `Global\` de presença para o instalador. Best-effort — sem privilégio para criar o objeto
    /// `Global\`, o app abre do mesmo jeito.
    private void AdquirirFarolDoInstalador()
    {
        if (_updateAppMutex is not null) return;
        try { _updateAppMutex = SilentUpdateInstaller.AcquireAppMutex(); }
        catch (Exception ex) { CrashLog.Append(ex); }
    }

    /// Revisão final I1/C1: solta o farol ANTES do instalador conferir (o último handle fechado destrói o objeto nomeado).
    private void LiberarFarolDoInstalador()
    {
        var m = _updateAppMutex;
        _updateAppMutex = null;
        m?.Dispose();
    }

    /// Clique num toast com o mPDF aberto (thread do ativador COM): "Abrir pasta" = Explorer; "Abrir arquivo" (botão
    /// ou corpo do toast) = abre na janela, mostrando-a se estiver escondida no ícone.
    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat a)
    {
        var decisao = RoteadorDeAtivacaoDoToast.Decidir(a.Argument);
        if (decisao.PastaParaMostrar is { } pasta) DigitalizacaoRapidaNoApp.MostrarNaPasta(pasta);
        else if (decisao.LinhaParaPrimaria is { } arquivo)
            Dispatcher.BeginInvoke(new Action(() => _ = HandleExternalPathAsync(arquivo)));
    }

    /// `-ToastActivated` (processo novo, mPDF estava fechado): espera o argumento do clique (o ativador COM o entrega
    /// numa thread própria logo depois que alguém assina o evento). Sem nada em 5 s = abre o mPDF normalmente.
    private static RoteadorDeAtivacaoDoToast.Decisao EsperarAtivacaoDoToast(TimeSpan prazo)
    {
        string? argumento = null;
        using var chegou = new ManualResetEventSlim();
        void AoAtivar(ToastNotificationActivatedEventArgsCompat a) { argumento = a.Argument; chegou.Set(); }
        try
        {
            ToastNotificationManagerCompat.OnActivated += AoAtivar;
            chegou.Wait(prazo);
        }
        catch (Exception ex) { CrashLog.Append(ex); }
        finally
        {
            try { ToastNotificationManagerCompat.OnActivated -= AoAtivar; } catch (Exception ex) { CrashLog.Append(ex); }
        }
        return RoteadorDeAtivacaoDoToast.Decidir(argumento);
    }

    private async Task HandleExternalCommandAsync(ComandoInstancia comando)
    {
        if (Application.Current.MainWindow is not mPdf.App.MainWindow mw) return;
        // Traz a janela pra frente ANTES: o diálogo de assinatura é modal e o await abaixo só volta
        // depois dele (e do "Salvar como") — ativar depois deixaria o diálogo atrás de outra janela.
        if (mw.WindowState == WindowState.Minimized) mw.WindowState = WindowState.Normal;
        mw.Activate();
        await mw.ViewModel.ExecutarComandoAsync(comando);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ouvinteDeEncerramento?.Dispose();
        // Revisão final (Minor 2): a instância única sai ANTES de esperar o lote — um duplo clique num PDF (ou o toque
        // num toast) durante a saída sobe uma instância nova em vez de ir para o pipe de quem está morrendo.
        _singleInstance?.Dispose();
        _singleInstance = null;
        // Digitalizar (Tarefa 6): lote em andamento é finalizado (salva, sem OCR; estourou o prazo do motor = imagens)
        // antes de sair; depois some o ícone e o atalho.
        if (_rapida is { } r)
        {
            try { ToastNotificationManagerCompat.OnActivated -= OnToastActivated; } catch (Exception ex) { CrashLog.Append(ex); }
            r.Encerrar(TimeSpan.FromSeconds(15));
            r.Dispose();
        }
        // Plano 18 (Task 2): libera o mutex `Global\` de presença — o último handle a fechar destrói o
        // objeto nomeado, sinalizando ao instalador (que espera por ele via `CloseApplications`) que pode
        // prosseguir com a troca dos arquivos.
        LiberarFarolDoInstalador();
        base.OnExit(e);
    }

    /// Task 2 (Plano 7) + Task 5 (plano 2026-10-17): PDF ou qualquer tipo convertível (imagem, SVG, TXT, CSV, RTF) —
    /// o classificador ÚNICO `ImportacaoDeArquivos` (mesma tabela dos filtros dos diálogos). É o caminho do menu do
    /// Explorer "Converter em PDF com mPDF" ("%1") e da associação .pdf. `internal static` — testável.
    /// Task 6 + revisão final M13: extensão desconhecida passa se o argumento é um caminho COMPLETO (C:\..., \\srv\...)
    /// — SEM ler o arquivo aqui (isto roda na thread da UI antes da janela existir; um compartilhamento inacessível
    /// travava a abertura até o timeout do SMB). Quem decide é o `OpenPath`, fora da UI: conteúdo PDF abre; outro
    /// conteúdo ou inexistente -> aviso pt-BR. "/assinar" e afins (não são caminho completo) continuam recusados.
    internal static bool IsSupportedOpenArgument(string path) =>
        ImportacaoDeArquivos.EhSuportado(path) || PareceCaminhoCompleto(path);

    private static bool PareceCaminhoCompleto(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return System.IO.Path.IsPathFullyQualified(path); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Rede (a) — ver doc XML da classe. `CrashLog.Append` roda SEMPRE, incondicionalmente (cada
    /// exceção é evidência própria, mesmo quando o `MessageBox` abaixo não aparece). O `MessageBox` em
    /// si passa por <see cref="CrashDialogGate"/> primeiro — Obs 21, 3 eixos:
    ///   TAXA: mais de <see cref="CrashDialogGate.MaxDialogsPerWindow"/> caixas em
    ///     <see cref="CrashDialogGate.Window"/> (10s) e o gate para de aprovar caixas novas (só log) —
    ///     protege contra um timer/render-loop que falha em cada tick virando um loop infinito de
    ///     modais empilhados.
    ///   REENTRÂNCIA: `MessageBox.Show` bombeia a fila do Dispatcher enquanto está aberto — uma 2ª
    ///     exceção pode chegar (reentrante DE VERDADE) antes da 1ª caixa fechar; o gate devolve `false`
    ///     incondicionalmente nesse caso, nunca uma 2ª caixa sobreposta.
    ///   RESÍDUO: `Exit()` no `finally` garante que o gate nunca fica travado em "mostrando" mesmo se
    ///     `MessageBox.Show` lançar; a janela deslizante de timestamps se poda sozinha a cada chamada.
    /// </summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        CrashLog.Append(e.Exception);
        if (_crashDialogGate.TryEnter(DateTimeOffset.UtcNow))
        {
            try
            {
                MessageBox.Show(
                    $"Ocorreu um erro inesperado. O aplicativo tentará continuar. Detalhes registrados em: {CrashLog.DefaultPath}",
                    "mPDF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { _crashDialogGate.Exit(); }
        }
        e.Handled = true; // tenta continuar — ver doc XML acima
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLog.Append(e.Exception);
        e.SetObserved(); // evita que o finalizer relance numa thread sem contexto nenhum
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        // TERMINATING: o processo já está morrendo (e.IsTerminating quase sempre true aqui) — só
        // logging best-effort, protegido pelo próprio CrashLog.Append (ver doc XML da classe).
        if (e.ExceptionObject is Exception ex) CrashLog.Append(ex);
    }
}

