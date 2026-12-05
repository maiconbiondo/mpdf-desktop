using mPdf.App.Services.Digitalizacao;
using mPdf.Editing;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// O que a bandeja/o atalho/a aba de configurações enxergam do motor (fake nos testes da bandeja).
public interface IDigitalizacaoRapida
{
    event Action? EstadoMudou;
    EstadoDaDigitalizacaoRapida Estado { get; }
    int PaginasNoLote { get; }
    bool LoteAtivo { get; }
    Task AcionarAsync();
    Task DigitalizarUmaVezAsync(ConfigRapida? config = null);
    Task CancelarLoteAsync();
    Task EncerrarAsync();

    /// A saída foi cancelada depois de <see cref="EncerrarAsync"/> (revisão final I2): o motor volta a atender.
    void Reabrir();
}

public enum EstadoDaDigitalizacaoRapida
{
    Ocioso,
    /// Abrindo o aparelho / fotografando / digitalizando (1 clique), ou ligando a câmera do lote.
    Digitalizando,
    /// Câmera ligada, capturando sozinha a cada folha nova; o próximo clique finaliza.
    LoteAtivo,
    /// Montando o PDF, aplicando o OCR e gravando.
    Salvando,
    /// T7 (revisão M3): a prévia do "Testar agora" está aberta e segura o aparelho (o clique recebe "em andamento").
    Testando,
}

/// Digitalizar (Tarefa 6): o motor da Digitalização rápida — sem VM, sem janela, sem WPF. Quem chama (bandeja, atalho
/// global, "Testar agora") só aciona; o resultado sai pelo <see cref="INotificadorDigitalizacao"/>.
///
/// 1 CLIQUE: câmera = abre, foto (o CameraWinRt já espera 1,5 s de assentamento da exposição antes do quadro), LIBERA a
/// câmera, processa (ProcessadorDeFolha com modo/papel da config) e monta (MontadorDePdfDigitalizado), OCR se ligado
/// (ServicoDeOcr), grava (GravadorDeDigitalizacao). Scanner = vidro ou alimentador conforme a config, mesma montagem.
/// LOTE (só câmera; com scanner o clique faz a digitalização normal — o alimentador já junta todas as folhas num PDF):
/// 1º clique liga a prévia; cada quadro vai ao <see cref="DetectorDeTrocaDeFolha"/>; um disparo fotografa e guarda a
/// página (compactada em JPEG); o 2º clique finaliza num PDF só; "Cancelar lote" descarta. Sem folha nova por
/// <see cref="TempoDeInatividadeDoLote"/> o lote FINALIZA sozinho (salva o que já tem) — decisão: no modo às cegas não há
/// a quem perguntar, e salvar nunca perde nada (um lote vazio só desliga a câmera).
/// NADA SE PERDE: falha da câmera no meio do lote salva as páginas já capturadas ANTES de avisar o erro; falha de
/// gravação cai na pasta de reserva; OCR que falha (exceção OU todas as páginas sem reconhecer) salva sem OCR e avisa;
/// montagem/gravação que falha de vez — ou a saída do mPDF que estoura <see cref="PrazoParaSalvarAoSair"/> — guarda as
/// páginas como imagens ("Lote recuperado …", ver <see cref="GravadorDeDigitalizacao.GuardarPaginasSoltas"/>) e avisa onde.
/// PRAZOS (revisão final I11): a captura de 1 clique tem prazo externo (<see cref="PrazoDoScanner"/>/
/// <see cref="PrazoDaCamera"/>) — um driver travado que ignora o cancelamento não prende o motor em "Digitalizando".
/// REENTRADA: clique com uma digitalização/gravação em curso = aviso "Digitalização em andamento" (nunca duas câmeras).
public sealed class ServicoDigitalizacaoRapida : IDigitalizacaoRapida, IAsyncDisposable
{
    public static readonly TimeSpan TempoDeInatividadeDoLote = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PrazoDaFotoEmCurso = TimeSpan.FromSeconds(20);

    /// Sair do mPDF com um lote/uma digitalização em curso: o tempo que a montagem (sem OCR) tem para gravar o PDF.
    /// Estourou = as páginas vão como imagens (o App.OnExit espera 15 s ao todo; isto cabe dentro).
    public static readonly TimeSpan PrazoParaSalvarAoSair = TimeSpan.FromSeconds(10);

    /// Prazo externo de uma digitalização de 1 clique pelo scanner (alimentador com várias folhas incluído).
    public static readonly TimeSpan PrazoDoScanner = TimeSpan.FromMinutes(3);

    /// Prazo externo de abrir a câmera + fotografar (a soma dos prazos internos do CameraWinRt passa de 40 s).
    public static readonly TimeSpan PrazoDaCamera = TimeSpan.FromSeconds(60);

    public const string MensagemEmAndamento = "Digitalização em andamento. Aguarde terminar.";
    public const string MensagemSemAparelho =
        "Nenhuma câmera ou scanner encontrado. Ligue o aparelho e confira em Configurações > Bluetooth e dispositivos.";
    public const string MensagemAparelhoEscolhidoAusente =
        "A câmera ou o scanner escolhido para a Digitalização rápida não está conectado. Ligue o aparelho ou escolha outro em Configurações > Digitalização.";
    public const string MensagemLoteIniciado =
        "Lote iniciado: coloque as folhas uma a uma sob a câmera. Clique de novo no ícone (ou use o atalho) para finalizar.";
    public const string MensagemLoteVazio = "Lote encerrado sem nenhuma página.";
    public const string MensagemLoteInativo = "Lote finalizado depois de 5 minutos sem folha nova.";
    public const string MensagemLoteAoSair = "Lote finalizado ao sair do mPDF.";
    public const string MensagemOcrFalhou = "O texto pesquisável (OCR) não pôde ser aplicado; o PDF foi salvo sem ele.";
    public const string MensagemOcrPuladoAoSair = "O texto pesquisável (OCR) não foi aplicado porque o mPDF estava fechando.";
    public const string MensagemScannerNaoRespondeu =
        "O scanner não respondeu a tempo. Confira se ele está ligado e sem papel preso e tente de novo.";
    public const string MensagemCameraNaoRespondeu =
        "A câmera não respondeu a tempo. Desconecte e conecte de novo a câmera e tente outra vez.";
    public const string MensagemSemTempoAoSair = "O mPDF estava fechando e não houve tempo de montar o PDF.";

    private readonly ICatalogoDeFontes _catalogo;
    private readonly Func<ConfigRapida> _lerConfig;
    private readonly INotificadorDigitalizacao _notificador;
    private readonly IConclusaoDaDigitalizacao _conclusao;
    private readonly GravadorDeDigitalizacao _gravador;
    private readonly IProcessamentoDaDigitalizacao _processamento;
    private readonly IRelogio _relogio;
    private readonly Action<Exception> _registrarFalha;

    private readonly object _trava = new();
    private EstadoDaDigitalizacaoRapida _estado;
    private Lote? _lote;
    private Task _emCurso = Task.CompletedTask;
    private bool _encerrado;
    private PaginasEmRisco? _emRisco;
    /// Cancela a montagem/orientação/OCR em curso quando a saída estoura o prazo (revisão I4: as passadas de orientação
    /// não podem seguir queimando CPU depois de as páginas já terem ido como imagens). Renovado em <see cref="Reabrir"/>.
    private CancellationTokenSource _cancelarConclusao = new();

    public ServicoDigitalizacaoRapida(
        ICatalogoDeFontes catalogo,
        Func<ConfigRapida> lerConfig,
        INotificadorDigitalizacao notificador,
        IConclusaoDaDigitalizacao? conclusao = null,
        GravadorDeDigitalizacao? gravador = null,
        IProcessamentoDaDigitalizacao? processamento = null,
        IRelogio? relogio = null,
        Action<Exception>? registrarFalha = null)
    {
        _catalogo = catalogo ?? throw new ArgumentNullException(nameof(catalogo));
        _lerConfig = lerConfig ?? throw new ArgumentNullException(nameof(lerConfig));
        _notificador = notificador ?? throw new ArgumentNullException(nameof(notificador));
        _conclusao = conclusao ?? ConclusaoPadrao.Instancia;
        _gravador = gravador ?? new GravadorDeDigitalizacao();
        _processamento = processamento ?? ProcessamentoPadrao.Instancia;
        _relogio = relogio ?? RelogioReal.Instancia;
        _registrarFalha = registrarFalha ?? CrashLog.Append;
    }

    /// Mudou o estado ou o nº de páginas do lote (bandeja: tooltip/ícone). Pode vir de qualquer thread.
    public event Action? EstadoMudou;

    public EstadoDaDigitalizacaoRapida Estado { get { lock (_trava) return _estado; } }

    public int PaginasNoLote { get { lock (_trava) return _lote?.Paginas.Count ?? 0; } }

    public bool LoteAtivo { get { lock (_trava) return _lote is { Encerrando: false }; } }

    /// Teto de páginas de um lote (revisão final, Minor 22): um lote esquecido com a cena "trocando" (ventilador, pessoa
    /// passando) não cresce sem limite — ao chegar aqui ele é finalizado (salvo) e o próximo clique começa outro.
    public int TetoDePaginasDoLote { get; set; } = 200;

    /// Detector do lote em curso (testes/diagnóstico).
    internal DetectorDeTrocaDeFolha? DetectorDoLote { get { lock (_trava) return _lote?.Detector; } }

    /// O clique no ícone / o atalho global. Lote ativo = finaliza; senão, conforme a config.
    public Task AcionarAsync()
    {
        bool finalizar;
        lock (_trava) finalizar = _lote is { Encerrando: false } && _estado == EstadoDaDigitalizacaoRapida.LoteAtivo;
        if (finalizar) return FinalizarLoteAsync();
        var cfg = _lerConfig();
        return cfg.Clique == ComportamentoDoClique.Lote ? IniciarLoteAsync(cfg) : DigitalizarUmaVezAsync(cfg);
    }

    /// 1 clique = 1 PDF, com a config passada (o "Testar agora" passa a config ainda não salva da aba).
    public Task DigitalizarUmaVezAsync(ConfigRapida? config = null)
    {
        if (!TentarOcupar()) return Task.CompletedTask;
        var t = UmaVezAsync(config ?? _lerConfig());
        lock (_trava) _emCurso = t;
        return t;
    }

    public Task IniciarLoteAsync(ConfigRapida? config = null)
    {
        if (!TentarOcupar()) return Task.CompletedTask;
        var t = IniciarLoteInternoAsync(config ?? _lerConfig());
        lock (_trava) _emCurso = t;
        return t;
    }

    /// 2º clique: fecha o lote num PDF só.
    public Task FinalizarLoteAsync() => FinalizarAsync(motivo: null, erro: null);

    /// Menu "Cancelar lote": desliga a câmera e descarta as páginas do lote (pedido explícito do usuário).
    public async Task CancelarLoteAsync()
    {
        Lote? lote;
        lock (_trava)
        {
            lote = _lote;
            if (lote is null || lote.Encerrando) return;
            lote.Encerrando = true;
            _estado = EstadoDaDigitalizacaoRapida.Salvando;
        }
        Avisar();
        lote.Cts.Cancel();
        await EsperarFotoEmCursoAsync(lote).ConfigureAwait(false);
        await LiberarCameraAsync(lote).ConfigureAwait(false);
        int n;
        lock (_trava) { n = lote.Paginas.Count; lote.Paginas.Clear(); _lote = null; _estado = EstadoDaDigitalizacaoRapida.Ocioso; }
        Avisar();
        _notificador.Aviso(n == 0 ? "Lote cancelado." : $"Lote cancelado — {Paginas(n)} descartada{(n == 1 ? "" : "s")}.");
    }

    /// Sair do mPDF: um lote aberto é FINALIZADO (salvo SEM OCR — o OCR não cabe no prazo de saída), uma digitalização
    /// em curso termina; a câmera é liberada. Tudo isso tem <see cref="PrazoParaSalvarAoSair"/>: estourou, as páginas
    /// ainda não gravadas vão como imagens para a pasta de recuperação (revisão final I9 — nunca perder páginas).
    /// Depois disto o motor recusa cliques (o processo está saindo) até <see cref="Reabrir"/>.
    public async Task EncerrarAsync()
    {
        Task emCurso;
        lock (_trava) { _encerrado = true; emCurso = _emCurso; }
        var fim = FinalizarAsync(MensagemLoteAoSair, erro: null, semOcr: true);
        var tudo = Task.WhenAll(fim, emCurso.ContinueWith(static _ => { }, TaskScheduler.Default));
        using var prazo = new CancellationTokenSource();
        var limite = _relogio.Atrasar(PrazoParaSalvarAoSair, prazo.Token);
        bool venceu = await Task.WhenAny(tudo, limite).ConfigureAwait(false) != tudo;
        prazo.Cancel();
        if (venceu)
        {
            GuardarOQueEstaEmRisco(MensagemSemTempoAoSair);
            lock (_trava) _cancelarConclusao.Cancel(); // as páginas já estão salvas: a conclusão atrasada para
        }
    }

    public void Reabrir()
    {
        lock (_trava)
        {
            _encerrado = false;
            if (_cancelarConclusao.IsCancellationRequested) _cancelarConclusao = new CancellationTokenSource();
        }
    }

    public async ValueTask DisposeAsync() => await EncerrarAsync().ConfigureAwait(false);

    // ---------------------------------------------------------------- reserva (prévia do "Testar agora")

    /// T7: a prévia do "Testar agora" segura a câmera/o scanner enquanto está aberta. Ela RESERVA o motor: um clique na
    /// bandeja/o atalho nesse meio-tempo recebe o aviso de sempre (<see cref="MensagemEmAndamento"/>) em vez de tentar
    /// abrir a câmera ocupada. Null = o motor já está ocupado (digitalização/lote/gravação em curso) — sem aviso aqui
    /// (quem pediu mostra a mensagem na própria janela). A reserva é liberada no Dispose (idempotente).
    public ReservaDoMotor? Reservar()
    {
        lock (_trava)
        {
            if (_encerrado || _estado != EstadoDaDigitalizacaoRapida.Ocioso || _lote is not null || _reserva is not null) return null;
            _estado = EstadoDaDigitalizacaoRapida.Testando;
            _reserva = new ReservaDoMotor(this);
        }
        Avisar();
        return _reserva;
    }

    private ReservaDoMotor? _reserva;

    private void Liberar(ReservaDoMotor reserva)
    {
        lock (_trava)
        {
            if (_reserva != reserva) return;
            _reserva = null;
            if (_estado == EstadoDaDigitalizacaoRapida.Testando) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
        }
        Avisar();
    }

    /// "Salvar este teste": monta, aplica o OCR e grava como uma Digitalização rápida (mesma pasta/nome/avisos), sem
    /// soltar a reserva. Não lança (ver <see cref="ConcluirAsync"/>); devolve o caminho gravado ou o erro (revisão I3).
    private async Task<ResultadoDoSalvamento> SalvarNaReservaAsync(ReservaDoMotor reserva, IReadOnlyList<PaginaParaMontar> paginas,
        ConfigRapida cfg, TipoDeFonte tipo)
    {
        lock (_trava) if (_reserva != reserva) throw new InvalidOperationException("Reserva já liberada.");
        try { return await ConcluirAsync(paginas, cfg, avisoExtra: null, tipo).ConfigureAwait(false); }
        finally
        {
            lock (_trava) _estado = _reserva == reserva ? EstadoDaDigitalizacaoRapida.Testando : EstadoDaDigitalizacaoRapida.Ocioso;
            Avisar();
        }
    }

    public sealed class ReservaDoMotor : IReservaDoAparelho
    {
        private readonly ServicoDigitalizacaoRapida _dono;
        internal ReservaDoMotor(ServicoDigitalizacaoRapida dono) => _dono = dono;

        public Task<ResultadoDoSalvamento> SalvarAsync(IReadOnlyList<PaginaParaMontar> paginas, ConfigRapida cfg, TipoDeFonte tipo) =>
            _dono.SalvarNaReservaAsync(this, paginas, cfg, tipo);

        public void Dispose() => _dono.Liberar(this);
    }

    // ---------------------------------------------------------------- 1 clique

    private async Task UmaVezAsync(ConfigRapida cfg)
    {
        TipoDeFonte tipo = TipoDeFonte.Camera;
        try
        {
            var dispositivo = await EscolherDispositivoAsync(cfg).ConfigureAwait(false);
            tipo = dispositivo.Tipo;
            var paginas = await CapturarUmaVezAsync(dispositivo, cfg).ConfigureAwait(false);
            await ConcluirAsync(paginas, cfg, avisoExtra: null, tipo).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* cancelado: sem erro */ }
        catch (Exception ex) { _notificador.Erro(Traduzir(ex, tipo)); }
        finally
        {
            lock (_trava) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
            Avisar();
        }
    }

    /// Abre, captura e libera o aparelho com PRAZO EXTERNO (revisão final I11). Estourou: pede o cancelamento, deixa de
    /// esperar e avisa em pt-BR; o aparelho só é liberado quando a chamada travada enfim voltar (liberar no meio de uma
    /// transferência WIA/Media Foundation em curso é pedir outro travamento).
    private async Task<List<PaginaParaMontar>> CapturarUmaVezAsync(DispositivoDeDigitalizacao dispositivo, ConfigRapida cfg)
    {
        bool scanner = dispositivo.Tipo == TipoDeFonte.Scanner;
        using var cancelar = new CancellationTokenSource();
        var trabalho = CapturarComOAparelhoAsync(dispositivo, cfg, cancelar.Token);
        using var fimDoPrazo = new CancellationTokenSource();
        var limite = _relogio.Atrasar(scanner ? PrazoDoScanner : PrazoDaCamera, fimDoPrazo.Token);
        if (await Task.WhenAny(trabalho, limite).ConfigureAwait(false) == trabalho)
        {
            fimDoPrazo.Cancel();
            return await trabalho.ConfigureAwait(false);
        }
        cancelar.Cancel();
        _ = trabalho.ContinueWith(t => { if (t.Exception is { } e) _registrarFalha(e); }, TaskScheduler.Default);
        throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.TempoEsgotado,
            scanner ? MensagemScannerNaoRespondeu : MensagemCameraNaoRespondeu);
    }

    private async Task<List<PaginaParaMontar>> CapturarComOAparelhoAsync(DispositivoDeDigitalizacao dispositivo, ConfigRapida cfg,
        CancellationToken ct)
    {
        // O aparelho é liberado ao sair deste bloco — ANTES da montagem/OCR (a câmera não fica acesa à toa).
        await using var fonte = await _catalogo.AbrirAsync(dispositivo, ct).ConfigureAwait(false);
        if (fonte is ICameraDeDocumentos camera)
        {
            var foto = await camera.CapturarFotoAsync(null, ct).ConfigureAwait(false);
            return [cfg.ParaMontar(foto)];
        }
        var capturas = await fonte.CapturarAsync(new OpcoesDeCaptura(cfg.Origem, cfg.Modo, cfg.DpiEfetivo), null, ct)
            .ConfigureAwait(false);
        return capturas.Select(cfg.ParaMontar).ToList();
    }

    // ---------------------------------------------------------------- lote

    private async Task IniciarLoteInternoAsync(ConfigRapida cfg)
    {
        TipoDeFonte tipo = TipoDeFonte.Camera;
        Lote? lote = null;
        try
        {
            var dispositivo = await EscolherDispositivoAsync(cfg).ConfigureAwait(false);
            tipo = dispositivo.Tipo;
            if (dispositivo.Tipo != TipoDeFonte.Camera)
            {
                // Scanner no modo Lote: o alimentador já devolve todas as folhas de uma vez — 1 clique, 1 PDF.
                var paginas = await CapturarUmaVezAsync(dispositivo, cfg).ConfigureAwait(false);
                await ConcluirAsync(paginas, cfg, avisoExtra: null, tipo).ConfigureAwait(false);
                lock (_trava) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
                Avisar();
                return;
            }
            var fonte = await _catalogo.AbrirAsync(dispositivo).ConfigureAwait(false);
            if (fonte is not ICameraDeDocumentos camera)
            {
                await fonte.DisposeAsync().ConfigureAwait(false);
                throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera);
            }
            bool encerrado;
            lock (_trava)
            {
                // Revisão final I3: "Sair" chegou enquanto a câmera abria — o lote nem começa.
                encerrado = _encerrado;
                if (!encerrado) _lote = lote = new Lote(camera, cfg, new DetectorDeTrocaDeFolha(cfg.Sensibilidade));
            }
            if (encerrado || lote is null)
            {
                await camera.DisposeAsync().ConfigureAwait(false);
                lock (_trava) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
                Avisar();
                return;
            }
            camera.Falhou += lote.AoFalhar = (_, ex) => _ = FalharLoteAsync(lote, ex);
            await camera.IniciarPreviaAsync((q, w, h) => AoReceberQuadro(lote, q, w, h), null, lote.Cts.Token).ConfigureAwait(false);
            lock (_trava)
            {
                if (lote.Encerrando) return; // falhou/cancelou/finalizou enquanto ligava (quem marcou é quem desliga)
                if (_encerrado)
                {
                    // Revisão final I3: "Sair" chegou enquanto a prévia ligava — desliga aqui (ninguém mais vai fazê-lo).
                    lote.Encerrando = true;
                    _lote = null;
                    encerrado = true;
                }
                else _estado = EstadoDaDigitalizacaoRapida.LoteAtivo;
            }
            if (encerrado)
            {
                lote.Cts.Cancel();
                await LiberarCameraAsync(lote).ConfigureAwait(false);
                lock (_trava) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
                Avisar();
                return;
            }
            ReiniciarInatividade(lote);
            Avisar();
            _notificador.Aviso(MensagemLoteIniciado);
        }
        catch (Exception ex)
        {
            if (lote is not null)
            {
                lock (_trava) { lote.Encerrando = true; _lote = null; }
                lote.Cts.Cancel();
                await LiberarCameraAsync(lote).ConfigureAwait(false);
            }
            lock (_trava) _estado = EstadoDaDigitalizacaoRapida.Ocioso;
            Avisar();
            if (ex is not OperationCanceledException) _notificador.Erro(Traduzir(ex, tipo));
        }
    }

    /// Thread do Media Foundation: miniatura + detector; um disparo agenda a foto (nunca duas ao mesmo tempo).
    private void AoReceberQuadro(Lote lote, ReadOnlySpan<byte> bgra, int largura, int altura)
    {
        byte[] miniatura;
        try { miniatura = DetectorDeTrocaDeFolha.Miniatura(bgra, largura, altura); }
        catch (ArgumentException) { return; }
        lock (_trava)
        {
            if (lote.Encerrando || _estado != EstadoDaDigitalizacaoRapida.LoteAtivo || lote.FotoEmCurso is not null) return;
            if (!lote.Detector.Alimentar(miniatura, _relogio.Decorrido)) return;
            lote.FotoEmCurso = FotografarNoLoteAsync(lote);
        }
    }

    private async Task FotografarNoLoteAsync(Lote lote)
    {
        await Task.Yield(); // sai da thread do quadro (e do lock de quem chamou)
        bool noTeto;
        try
        {
            var foto = await lote.Camera.CapturarFotoAsync(null, lote.Cts.Token).ConfigureAwait(false);
            var guardada = _processamento.Compactar(foto);
            lock (_trava)
            {
                // A página entra e a foto deixa de estar "em curso" no MESMO passo: o próximo quadro já pode disparar.
                lote.FotoEmCurso = null;
                if (lote.Encerrando && lote.Cts.IsCancellationRequested) return; // cancelado: descarta
                lote.Paginas.Add(lote.Config.ParaMontar(guardada));
                lote.Detector.ConfirmarCaptura();
                noTeto = lote.Paginas.Count >= TetoDePaginasDoLote;
            }
            Avisar();
            if (noTeto) { _ = FinalizarAsync($"Lote finalizado ao chegar a {Paginas(TetoDePaginasDoLote)}.", erro: null); return; }
            ReiniciarInatividade(lote);
        }
        catch (OperationCanceledException) { lock (_trava) { lote.Detector.CapturaFalhou(); lote.FotoEmCurso = null; } }
        catch (Exception ex)
        {
            // Limpa ANTES de finalizar: o FinalizarAsync espera a foto em curso, e esta é ela mesma.
            lock (_trava) { lote.Detector.CapturaFalhou(); lote.FotoEmCurso = null; }
            await FalharLoteAsync(lote, ex).ConfigureAwait(false);
        }
    }

    /// Há uma foto do lote em curso (testes/diagnóstico).
    internal bool FotografandoNoLote { get { lock (_trava) return _lote?.FotoEmCurso is not null; } }

    private Task FalharLoteAsync(Lote lote, Exception ex)
    {
        lock (_trava) if (_lote != lote) return Task.CompletedTask;
        return FinalizarAsync(motivo: null, erro: Traduzir(ex, TipoDeFonte.Camera));
    }

    private void ReiniciarInatividade(Lote lote)
    {
        CancellationTokenSource nova;
        lock (_trava)
        {
            if (lote.Encerrando) return;
            lote.Inatividade?.Cancel();
            lote.Inatividade = nova = new CancellationTokenSource();
        }
        _ = VigiarInatividadeAsync(lote, nova.Token);
    }

    private async Task VigiarInatividadeAsync(Lote lote, CancellationToken ct)
    {
        try { await _relogio.Atrasar(TempoDeInatividadeDoLote, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_trava) if (_lote != lote || ct.IsCancellationRequested) return;
        await FinalizarAsync(MensagemLoteInativo, erro: null).ConfigureAwait(false);
    }

    /// Finaliza o lote corrente (2º clique, inatividade, falha da câmera, teto, Sair). `erro` é avisado DEPOIS de salvar.
    /// `semOcr`: a saída do mPDF (o OCR não cabe no prazo de saída; o aviso diz que ficou de fora).
    private async Task FinalizarAsync(string? motivo, string? erro, bool semOcr = false)
    {
        Lote? lote;
        lock (_trava)
        {
            lote = _lote;
            if (lote is null || lote.Encerrando) return;
            lote.Encerrando = true;
            _estado = EstadoDaDigitalizacaoRapida.Salvando;
        }
        Avisar();
        lote.Inatividade?.Cancel();
        await EsperarFotoEmCursoAsync(lote).ConfigureAwait(false);
        lote.Cts.Cancel();
        await LiberarCameraAsync(lote).ConfigureAwait(false);
        List<PaginaParaMontar> paginas;
        lock (_trava) paginas = [.. lote.Paginas];
        try
        {
            if (paginas.Count == 0)
            {
                if (erro is null) _notificador.Aviso(motivo == MensagemLoteInativo ? "Lote encerrado: nenhuma folha em 5 minutos." : MensagemLoteVazio);
            }
            else
            {
                await ConcluirAsync(paginas, lote.Config, motivo, TipoDeFonte.Camera, semOcr).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notificador.Erro(Traduzir(ex, TipoDeFonte.Camera));
        }
        finally
        {
            lock (_trava) { lote.Paginas.Clear(); if (_lote == lote) _lote = null; _estado = EstadoDaDigitalizacaoRapida.Ocioso; }
            Avisar();
            if (erro is not null) _notificador.Erro(erro);
        }
    }

    private async Task EsperarFotoEmCursoAsync(Lote lote)
    {
        Task? foto;
        lock (_trava) foto = lote.FotoEmCurso;
        if (foto is null) return;
        using var prazo = new CancellationTokenSource();
        var limite = _relogio.Atrasar(PrazoDaFotoEmCurso, prazo.Token);
        if (await Task.WhenAny(foto, limite).ConfigureAwait(false) != foto) lote.Cts.Cancel();
        prazo.Cancel();
        try { await foto.ConfigureAwait(false); } catch { /* a própria foto já tratou/registrou */ }
    }

    private async Task LiberarCameraAsync(Lote lote)
    {
        if (lote.AoFalhar is { } h) lote.Camera.Falhou -= h;
        try { await lote.Camera.PararPreviaAsync().ConfigureAwait(false); }
        catch (Exception ex) { _registrarFalha(ex); }
        try { await lote.Camera.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { _registrarFalha(ex); }
    }

    // ---------------------------------------------------------------- comum

    private bool TentarOcupar()
    {
        bool ok;
        lock (_trava)
        {
            ok = !_encerrado && _estado == EstadoDaDigitalizacaoRapida.Ocioso && _lote is null && _reserva is null;
            if (ok) _estado = EstadoDaDigitalizacaoRapida.Digitalizando;
        }
        if (ok) Avisar();
        else if (!_encerrado) _notificador.Aviso(MensagemEmAndamento);
        return ok;
    }

    private async Task<DispositivoDeDigitalizacao> EscolherDispositivoAsync(ConfigRapida cfg) =>
        EscolherDispositivo(await _catalogo.ListarAsync().ConfigureAwait(false), cfg);

    /// O aparelho da config (ou a 1ª câmera, senão o 1º da lista) — a prévia do "Testar agora" usa a mesma escolha.
    /// Erros em pt-BR: <see cref="MensagemSemAparelho"/> / <see cref="MensagemAparelhoEscolhidoAusente"/>.
    public static DispositivoDeDigitalizacao EscolherDispositivo(IReadOnlyList<DispositivoDeDigitalizacao> lista, ConfigRapida cfg)
    {
        if (lista.Count == 0) throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.AparelhoAusente, MensagemSemAparelho);
        if (cfg.DispositivoId is { } id)
            return lista.FirstOrDefault(d => d.Id == id)
                ?? throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.AparelhoAusente, MensagemAparelhoEscolhidoAusente);
        return lista.FirstOrDefault(d => d.Tipo == TipoDeFonte.Camera) ?? lista[0];
    }

    /// Monta, aplica o OCR e grava. NUNCA perde as páginas: montagem/gravação que falha guarda as páginas como imagens
    /// (<see cref="GuardarSoltas"/>) e avisa onde; não lança (só cancelamento). Devolve o desfecho (o "Salvar este teste"
    /// mostra na prévia; os outros chamadores só notificam).
    private async Task<ResultadoDoSalvamento> ConcluirAsync(IReadOnlyList<PaginaParaMontar> paginas, ConfigRapida cfg, string? avisoExtra,
        TipoDeFonte tipo, bool semOcr = false)
    {
        var risco = new PaginasEmRisco(paginas);
        CancellationToken ct;
        lock (_trava) { _estado = EstadoDaDigitalizacaoRapida.Salvando; _emRisco = risco; ct = _cancelarConclusao.Token; }
        Avisar();
        try
        {
            // Com OCR, a montagem endireita as páginas deitadas antes (o OCR não lê texto de lado/de ponta-cabeça).
            bool orientar = cfg.Ocr && !semOcr;
            var pdf = await Task.Run(() => _conclusao.Montar(paginas, orientar, ct)).ConfigureAwait(false);
            string? aviso = avisoExtra;
            if (cfg.Ocr && semOcr) aviso = Juntar(aviso, MensagemOcrPuladoAoSair);
            else if (cfg.Ocr)
            {
                try
                {
                    var r = await _conclusao.AplicarOcrAsync(pdf, ct).ConfigureAwait(false);
                    pdf = r.Pdf;
                    // Revisão final I5: o ServicoDeOcr NÃO lança quando cada página falha — conta. Nada reconhecido com
                    // falhas = o PDF não é pesquisável, e o usuário precisa saber.
                    if (r.PaginasReconhecidas == 0 && r.Falhas > 0)
                    {
                        _registrarFalha(new InvalidOperationException($"OCR: {r.Falhas} página(s) falharam, nenhuma reconhecida."));
                        aviso = Juntar(aviso, MensagemOcrFalhou);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _registrarFalha(ex); // revisão M4: cancelamento sem o token cancelado = falha do OCR, não da saída
                    aviso = Juntar(aviso, MensagemOcrFalhou);
                }
            }
            var gravado = _gravador.Gravar(pdf, cfg.Pasta, cfg.PadraoNome, _relogio.Agora);
            lock (_trava) risco.Resolvido = true;
            _notificador.Salva(gravado.Caminho, Juntar(aviso, gravado.Aviso));
            return new ResultadoDoSalvamento(gravado.Caminho, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _registrarFalha(ex);
            var motivo = Traduzir(ex, tipo);
            return new ResultadoDoSalvamento(null, GuardarSoltas(risco, motivo) ?? motivo);
        }
        finally
        {
            lock (_trava) if (_emRisco == risco) _emRisco = null;
        }
    }

    /// Saída que estourou o prazo: guarda como imagens o que ainda não virou PDF (a conclusão em curso, ou o lote que
    /// ainda nem chegou nela).
    private void GuardarOQueEstaEmRisco(string motivo)
    {
        PaginasEmRisco? alvo;
        lock (_trava)
        {
            alvo = _emRisco is { Resolvido: false } r ? r
                : _lote is { Paginas.Count: > 0 } l ? (_emRisco = new PaginasEmRisco([.. l.Paginas])) : null;
        }
        if (alvo is not null) GuardarSoltas(alvo, motivo);
    }

    /// Grava as páginas como imagens e avisa onde (uma vez só por conjunto de páginas). Devolve o aviso dado (null = já
    /// tinham sido guardadas).
    private string? GuardarSoltas(PaginasEmRisco risco, string motivo)
    {
        lock (_trava)
        {
            if (risco.Resolvido) return null;
            risco.Resolvido = true;
        }
        int n = risco.Paginas.Count;
        string erro;
        try
        {
            var pasta = _gravador.GuardarPaginasSoltas(risco.Paginas.Select(p => p.Captura).ToList(), _relogio.Agora);
            erro = n == 1
                ? $"{motivo} A página capturada foi guardada como imagem em \"{pasta}\"."
                : $"{motivo} As {Paginas(n)} capturadas foram guardadas como imagens em \"{pasta}\".";
        }
        catch (Exception ex)
        {
            _registrarFalha(ex);
            erro = motivo + " " + Traduzir(ex, TipoDeFonte.Camera);
        }
        _notificador.Erro(erro);
        return erro;
    }

    private string Traduzir(Exception ex, TipoDeFonte tipo) => ex switch
    {
        DigitalizacaoException d => d.Message,
        PdfEditingException p => p.Message,
        _ => TradutorDeErrosDeDigitalizacao.Traduzir(ex, tipo).Message,
    };

    private static string? Juntar(string? a, string? b) =>
        string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + " " + b;

    private static string Paginas(int n) => n == 1 ? "1 página" : $"{n} páginas";

    private void Avisar()
    {
        try { EstadoMudou?.Invoke(); }
        catch (Exception ex) { _registrarFalha(ex); }
    }

    /// Páginas que ainda não viraram PDF gravado. `Resolvido` = gravadas (como PDF ou como imagens) — sob a trava.
    private sealed class PaginasEmRisco(IReadOnlyList<PaginaParaMontar> paginas)
    {
        public IReadOnlyList<PaginaParaMontar> Paginas { get; } = paginas;
        public bool Resolvido { get; set; }
    }

    private sealed class Lote(ICameraDeDocumentos camera, ConfigRapida config, DetectorDeTrocaDeFolha detector)
    {
        public ICameraDeDocumentos Camera { get; } = camera;
        public ConfigRapida Config { get; } = config;
        public DetectorDeTrocaDeFolha Detector { get; } = detector;
        public List<PaginaParaMontar> Paginas { get; } = [];
        public CancellationTokenSource Cts { get; } = new();
        public CancellationTokenSource? Inatividade { get; set; }
        public Task? FotoEmCurso { get; set; }
        public bool Encerrando { get; set; }
        public EventHandler<DigitalizacaoException>? AoFalhar { get; set; }
    }
}
