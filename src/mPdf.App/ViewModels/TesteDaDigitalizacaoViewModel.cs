using System.ComponentModel;
using System.Globalization;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.ViewModels;

/// O que o painel do aparelho da prévia do teste mostra.
public enum EstadoDoTeste
{
    /// Reservando o motor / procurando / ligando o aparelho.
    Ligando,
    /// Câmera ao vivo com o contorno da folha + "Capturar teste".
    Camera,
    /// Scanner pronto + "Digitalizar teste".
    Scanner,
    /// Falha em pt-BR + "Tentar de novo".
    Erro,
}

/// A imagem que vai para o PDF (a mesma montagem da Digitalização rápida) + o que dá para dizer dela.
/// v2.21.0: `TamanhoBytes`/`Formato` = a página codificada (o tamanho estimado por página do ajuste fino).
public sealed record ResultadoDoTeste(BitmapSource? Imagem, double Dpi, int LarguraPx, int AlturaPx, int GiroAutomatico,
    long TamanhoBytes = 0, FormatoDaImagem? Formato = null, double DpiNativo = 0)
{
    /// v2.21.0 (revisão I2): a resolução final mudou o dpi (ampliou ou reduziu a folha da câmera).
    public bool Reamostrada => DpiNativo > 0 && Math.Abs(DpiNativo - Dpi) >= 0.5;

    /// O detalhe real: o menor entre o dpi final e o da câmera (ampliar não cria detalhe).
    public double DpiEfetivo => DpiNativo > 0 ? Math.Min(Dpi, DpiNativo) : Dpi;
}

/// T7: "Testar agora" com PRÉVIA para o ajuste fino (pedido do teste real: "um preview da câmera ou da imagem captada").
/// Câmera: prévia ao vivo (o mesmo <see cref="PintorDePrevia"/> do diálogo) com o contorno da folha detectada
/// (<see cref="DetectorDeFolhaNaPrevia"/>, desenhado pelo mesmo <see cref="Views.EditorDeCantos"/> só leitura); "Capturar
/// teste" mostra o resultado PROCESSADO como vai para o PDF (recorte/perspectiva, cor, papel, giro fixo — e, com OCR +
/// Automático, a orientação pelo texto). Scanner: "Digitalizar teste" lê uma folha e mostra o resultado.
/// AJUSTE FINO SEM RECAPTURAR: Cor, Papel e Girar ficam na própria janela, ligados ao formulário da aba (os valores
/// AINDA NÃO SALVOS); mudar qualquer um (ou o OCR) reprocessa a última captura. A janela é modal sobre as Configurações,
/// por isso os seletores estão nela — e o que for escolhido aqui volta para a aba (Salvar/Descartar de sempre).
/// NADA vai para a pasta sem pedido: o "Testar agora" antigo gravava um PDF de verdade (era o teste de ponta a ponta,
/// pasta + nome + toast) — isso continua, mas só no botão explícito "Salvar este teste".
/// Aparelho: reserva o motor da Digitalização rápida (a bandeja recebe "em andamento" em vez de brigar pela câmera) e é
/// liberado ao fechar e em qualquer erro — a câmera nunca fica ligada. Ao fechar, a reserva só volta DEPOIS de a abertura/
/// foto/scan/gravação em curso terminar (revisão I1), e volta mesmo que algo lance (revisão I4). Reabrir logo depois de
/// fechar espera o fechamento anterior (revisão I2) em vez de dizer "em andamento" por causa da própria prévia.
public sealed partial class TesteDaDigitalizacaoViewModel : ObservableObject
{
    public const string MensagemSemFolha = "Nenhuma folha devolvida pelo scanner. Confira o papel e tente de novo.";
    public const string MensagemFalhaAoTratar = "Não foi possível tratar a imagem do teste. Capture de novo.";
    public const string MensagemFalhaAoSalvar = "Não foi possível salvar o teste.";
    public const string MensagemFechandoACamera = "Fechando a câmera do teste anterior…";
    public const string MensagemAindaFechando =
        "A câmera do teste anterior ainda está sendo fechada. Aguarde alguns segundos e clique em Tentar de novo.";

    /// "Salvar este teste" gravou: o caminho do PDF (revisão I3 — nunca "salvo" sem ter salvo).
    public static string MensagemSalvoEm(string caminho) => $"Teste salvo em \"{caminho}\".";

    /// Quanto o "Testar agora" espera o fechamento da prévia anterior antes de desistir com <see cref="MensagemAindaFechando"/>.
    public static readonly TimeSpan PrazoDoFechamentoAnteriorPadrao = TimeSpan.FromSeconds(10);

    /// Fechar: quanto se espera a abertura/foto/scan/gravação em curso antes de devolver a reserva assim mesmo (um driver
    /// travado que ignora o cancelamento não pode prender a bandeja em "em andamento" até reiniciar o mPDF).
    public static readonly TimeSpan PrazoDoEncerramentoPadrao = TimeSpan.FromSeconds(30);

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private readonly ICatalogoDeFontes _catalogo;
    private readonly IProcessamentoDaDigitalizacao _proc;
    private readonly Func<IReservaDoAparelho?> _reservar;
    private readonly Func<PaginaParaMontar, IOrientadorDePagina?, CancellationToken, PaginaCodificada> _preparar;
    private readonly Func<IOrientadorDePagina> _criarOrientador;
    private readonly Action<Action> _naUi;
    private readonly Action<Exception> _registrarFalha;
    private readonly Func<Task>? _fechamentoAnterior;
    private readonly TimeSpan _prazoDoFechamentoAnterior;
    private readonly TimeSpan _prazoDoEncerramento;
    private readonly CancellationTokenSource _vida = new();
    /// Abertura/captura/gravação/reprocessamento em curso — o fechamento espera todos antes de devolver a reserva.
    private readonly List<Task> _emCurso = [];

    private IReservaDoAparelho? _reserva;
    private IFonteDeDigitalizacao? _fonte;
    private DetectorDeFolhaNaPrevia? _detector;
    private PaginaCapturada? _ultima;
    private CancellationTokenSource? _cancelarProcessamento;
    private Task _processamento = Task.CompletedTask;
    private int _geracao;
    private bool _encerrado;
    private Task? _encerramento;
    /// Abrindo/capturando/salvando: uma troca de Cor/Papel/Girar nesse meio-tempo não roda em paralelo — fica para o
    /// fim da operação (revisão M2: os seletores não são mais desabilitados, para o foco do teclado não cair).
    private bool _emOperacao;
    private bool _reprocessarDepois;

    public TesteDaDigitalizacaoViewModel(
        ConfiguracoesDigitalizacaoViewModel formulario,
        ICatalogoDeFontes catalogo,
        PintorDePrevia pintor,
        Func<IReservaDoAparelho?> reservar,
        IProcessamentoDaDigitalizacao? processamento = null,
        Func<PaginaParaMontar, IOrientadorDePagina?, CancellationToken, PaginaCodificada>? preparar = null,
        Func<IOrientadorDePagina>? criarOrientador = null,
        Action<Action>? naUi = null,
        Action<Exception>? registrarFalha = null,
        Func<Task>? fechamentoAnterior = null,
        TimeSpan? prazoDoFechamentoAnterior = null,
        TimeSpan? prazoDoEncerramento = null)
    {
        Formulario = formulario ?? throw new ArgumentNullException(nameof(formulario));
        _catalogo = catalogo ?? throw new ArgumentNullException(nameof(catalogo));
        Pintor = pintor ?? throw new ArgumentNullException(nameof(pintor));
        _reservar = reservar ?? throw new ArgumentNullException(nameof(reservar));
        _proc = processamento ?? ProcessamentoPadrao.Instancia;
        _preparar = preparar ?? ((p, o, ct) => MontadorDePdfDigitalizado.Preparar(p, o, ct));
        _criarOrientador = criarOrientador ?? (() => new OrientadorPorOcr());
        if (naUi is null)
        {
            var d = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            naUi = a => d.BeginInvoke(a);
        }
        _naUi = naUi;
        _registrarFalha = registrarFalha ?? CrashLog.Append;
        _fechamentoAnterior = fechamentoAnterior;
        _prazoDoFechamentoAnterior = prazoDoFechamentoAnterior ?? PrazoDoFechamentoAnteriorPadrao;
        _prazoDoEncerramento = prazoDoEncerramento ?? PrazoDoEncerramentoPadrao;
        Formulario.PropertyChanged += Formulario_PropertyChanged;
        Pintor.BitmapTrocado += Pintor_BitmapTrocado;
    }

    /// A aba das Configurações (valores ainda não salvos): os seletores Cor/Papel/Girar da janela ligam direto nela.
    public ConfiguracoesDigitalizacaoViewModel Formulario { get; }

    public PintorDePrevia Pintor { get; }

    /// Testes: a última abertura/captura/reprocessamento.
    public Task Trabalho { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EhCamera), nameof(EhScanner), nameof(TextoCapturar), nameof(Processando))]
    private EstadoDoTeste estado = EstadoDoTeste.Ligando;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeSalvar), nameof(Livre), nameof(Processando))]
    [NotifyCanExecuteChangedFor(nameof(CapturarCommand), nameof(SalvarTesteCommand), nameof(TentarDeNovoCommand))]
    private bool ocupado;

    [ObservableProperty] private string? textoDoProgresso;
    [ObservableProperty] private string? mensagemDeErro;

    /// Rodapé: "Teste salvo…" / falha ao tratar a imagem / falha ao salvar.
    [ObservableProperty] private string? mensagem;

    /// A mensagem do rodapé é uma falha (cor de erro do tema — revisão M8).
    [ObservableProperty] private bool mensagemEhErro;

    /// Prévia ao vivo: tamanho do quadro (px) e cantos da folha detectada (null = nenhuma).
    [ObservableProperty] private double larguraDoQuadro;
    [ObservableProperty] private double alturaDoQuadro;
    [ObservableProperty] private IReadOnlyList<PontoDaFolha>? cantosAoVivo;
    [ObservableProperty] private string textoDaFolhaAoVivo = "Procurando a folha…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TemResultado), nameof(SemResultado), nameof(PodeSalvar), nameof(TextoDoResultado), nameof(TextoDoTamanho))]
    [NotifyCanExecuteChangedFor(nameof(SalvarTesteCommand))]
    private ResultadoDoTeste? resultado;

    /// Câmera: a folha foi encontrada na captura do teste (null = scanner / sem captura).
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDoResultado))]
    private bool? bordaDaCaptura;

    public bool EhCamera => Estado == EstadoDoTeste.Camera;
    public bool EhScanner => Estado == EstadoDoTeste.Scanner;
    public bool Livre => !Ocupado;

    /// Captura/tratamento/gravação do teste em curso (o painel do resultado mostra o progresso).
    public bool Processando => Ocupado && Estado != EstadoDoTeste.Ligando;
    public bool TemResultado => Resultado is not null;
    public bool SemResultado => Resultado is null;
    public bool PodeSalvar => TemResultado && !Ocupado && _reserva is not null;
    public string TextoCapturar => Estado == EstadoDoTeste.Scanner ? "Digitalizar teste" : "Capturar teste";
    public BitmapSource? ImagemAoVivo => Pintor.Bitmap;

    /// "≈ 210 dpi · 21,0 × 29,7 cm · folha encontrada · girada 90° à direita".
    public string? TextoDoResultado
    {
        get
        {
            if (Resultado is not { } r) return null;
            var partes = new List<string>();
            if (r.Dpi > 0)
            {
                partes.Add(r.Reamostrada
                    ? $"≈ {r.DpiNativo.ToString("0", PtBr)} dpi da câmera → {r.Dpi.ToString("0", PtBr)} dpi"
                    : $"≈ {r.Dpi.ToString("0", PtBr)} dpi");
                partes.Add($"{(r.LarguraPx / r.Dpi * 2.54).ToString("0.0", PtBr)} × {(r.AlturaPx / r.Dpi * 2.54).ToString("0.0", PtBr)} cm");
            }
            if (BordaDaCaptura is { } b) partes.Add(b ? "folha encontrada" : "borda não encontrada — imagem inteira");
            var cfg = Formulario.Montar();
            if (cfg.Giro != GiroDaPagina.Automatico)
            {
                if (cfg.GrausFixos != 0) partes.Add("girada " + RotuloDoGiro(cfg.GrausFixos));
            }
            else if (cfg.Ocr)
                partes.Add(r.GiroAutomatico == 0 ? "orientação pelo texto: sem giro" : "girada pelo texto: " + RotuloDoGiro(r.GiroAutomatico));
            if (cfg.Ocr && r.Dpi > 0 && r.DpiEfetivo < ProcessadorDeFolha.DpiMinimoParaOcr) partes.Add("resolução baixa — o OCR pode falhar");
            return string.Join(" · ", partes);
        }
    }

    /// v2.21.0: "≈ 450 KB por página (JPEG)" — o tamanho da página codificada com a Compressão/Resolução atuais.
    public string? TextoDoTamanho => Resultado is { TamanhoBytes: > 0 } r
        ? $"{QualidadeDaImagem.TextoDoTamanho(r.TamanhoBytes)} por página{(r.Formato is { } f ? $" ({(f == FormatoDaImagem.Jpeg ? "JPEG" : f.ToString().ToUpperInvariant())})" : "")}"
        : null;

    private static string RotuloDoGiro(int graus) => (((graus % 360) + 360) % 360) switch
    {
        90 => "90° à direita",
        180 => "180°",
        270 => "90° à esquerda",
        _ => "0°",
    };

    // ---------------------------------------------------------------- aparelho

    /// Reserva o motor, escolhe o aparelho da config (a mesma regra da bandeja) e o abre. Chamado quando a janela aparece.
    public Task IniciarAsync() => Acompanhar(EmOperacaoAsync(AbrirAsync));

    /// Testes: guarda como <see cref="Trabalho"/> e na lista do que o fechamento espera.
    private Task Acompanhar(Task t)
    {
        lock (_emCurso) _emCurso.Add(t);
        _ = t.ContinueWith(x => { lock (_emCurso) _emCurso.Remove(x); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return Trabalho = t;
    }

    /// Abrir/capturar/salvar: marca a operação; uma troca de valores pedida no meio é aplicada no fim (e a captura que
    /// deu certo pede o processamento por aqui também).
    private async Task EmOperacaoAsync(Func<Task> corpo)
    {
        _emOperacao = true;
        _reprocessarDepois = false;
        try { await corpo(); }
        finally { _emOperacao = false; }
        if (_reprocessarDepois && !_encerrado)
        {
            _reprocessarDepois = false;
            await ReprocessarAsync();
        }
    }

    private async Task AbrirAsync()
    {
        if (_encerrado) return;
        MensagemDeErro = null;
        if (_reserva is null)
        {
            if (!await EsperarOFechamentoAnteriorAsync()) return;
            _reserva = _reservar();
            if (_reserva is null) { MostrarErro(ServicoDigitalizacaoRapida.MensagemEmAndamento); return; }
            OnPropertyChanged(nameof(PodeSalvar));
        }
        Estado = EstadoDoTeste.Ligando;
        Ocupado = true;
        TextoDoProgresso = "Procurando o aparelho…";
        var tipo = TipoDeFonte.Camera;
        IFonteDeDigitalizacao? fonte = null;
        try
        {
            var cfg = Formulario.Montar();
            var d = ServicoDigitalizacaoRapida.EscolherDispositivo(await _catalogo.ListarAsync(_vida.Token), cfg);
            tipo = d.Tipo;
            TextoDoProgresso = tipo == TipoDeFonte.Camera ? "Ligando a câmera…" : "Conectando ao scanner…";
            fonte = await _catalogo.AbrirAsync(d, _vida.Token);
            _vida.Token.ThrowIfCancellationRequested();
            _fonte = fonte;
            if (fonte is ICameraDeDocumentos cam)
            {
                cam.Falhou += Camera_Falhou;
                var detector = _detector = new DetectorDeFolhaNaPrevia(_naUi, _proc.Detectar, registrarFalha: _registrarFalha) { Pausado = Ocupado };
                detector.Detectou += Detector_Detectou;
                TextoDaFolhaAoVivo = "Procurando a folha…";
                CantosAoVivo = null;
                await cam.IniciarPreviaAsync((q, w, h) => { Pintor.Receber(q, w, h); detector.Receber(q, w, h); }, null, _vida.Token);
                _vida.Token.ThrowIfCancellationRequested();
                Estado = EstadoDoTeste.Camera;
            }
            else Estado = EstadoDoTeste.Scanner;
            Ocupado = false;
        }
        // Revisão M5: só o cancelamento do FECHAMENTO é silencioso; um "cancelado" de biblioteca é falha (erro + Tentar de
        // novo — não pode deixar a prévia presa em "Ligando a câmera…").
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex) && _vida.IsCancellationRequested)
        {
            Ocupado = false;
            await LiberarFonteAsync(fonte);
        }
        catch (Exception ex)
        {
            Ocupado = false;
            await LiberarFonteAsync(fonte);
            MostrarErro(ex, tipo);
        }
    }

    /// Revisão I2: fechar a prévia e clicar logo em "Testar agora" — a anterior ainda está desligando a câmera e segura a
    /// reserva. Espera (com prazo) em vez de mostrar "em andamento" por causa da própria prévia. False = não seguir.
    private async Task<bool> EsperarOFechamentoAnteriorAsync()
    {
        Task? anterior;
        try { anterior = _fechamentoAnterior?.Invoke(); }
        catch (Exception ex) { _registrarFalha(ex); anterior = null; }
        if (anterior is null || anterior.IsCompleted) return true;
        Estado = EstadoDoTeste.Ligando;
        Ocupado = true;
        TextoDoProgresso = MensagemFechandoACamera;
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(_vida.Token);
        bool fechou = await Task.WhenAny(anterior, Task.Delay(_prazoDoFechamentoAnterior, prazo.Token)) == anterior;
        prazo.Cancel();
        Ocupado = false;
        if (_encerrado) return false;
        if (!fechou) { MostrarErro(MensagemAindaFechando); return false; }
        return true;
    }

    private void Camera_Falhou(object? sender, DigitalizacaoException ex) => _naUi(() => Acompanhar(FalhaDaCameraAsync(sender, ex)));

    private async Task FalhaDaCameraAsync(object? camera, DigitalizacaoException ex)
    {
        if (_encerrado || camera is null || !ReferenceEquals(camera, _fonte)) return;
        await LiberarFonteAsync();
        MostrarErro(ex.Message);
    }

    private void Detector_Detectou(DeteccaoDaFolha d)
    {
        if (_encerrado || _detector is null) return;
        LarguraDoQuadro = d.LarguraPx;
        AlturaDoQuadro = d.AlturaPx;
        CantosAoVivo = d.Encontrada ? d.Cantos : null;
        TextoDaFolhaAoVivo = d.Encontrada
            ? "Folha encontrada."
            : "Folha não encontrada — posicione a folha inteira na imagem, com um pouco de fundo em volta.";
    }

    private void Pintor_BitmapTrocado(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ImagemAoVivo));
        if (Pintor.Bitmap is { } b) { LarguraDoQuadro = b.PixelWidth; AlturaDoQuadro = b.PixelHeight; }
    }

    /// Libera o aparelho aberto (ou o indicado, que ainda não virou o atual). Nunca lança.
    private async Task LiberarFonteAsync(IFonteDeDigitalizacao? alvo = null)
    {
        var f = alvo ?? _fonte;
        if (f is null) return;
        if (ReferenceEquals(f, _fonte)) _fonte = null;
        if (_detector is { } det) { det.Parar(); det.Detectou -= Detector_Detectou; _detector = null; }
        if (f is ICameraDeDocumentos cam)
        {
            cam.Falhou -= Camera_Falhou;
            try { await cam.PararPreviaAsync(); }
            catch (Exception ex) { _registrarFalha(ex); }
        }
        try { await f.DisposeAsync(); }
        catch (Exception ex) { _registrarFalha(ex); }
    }

    [RelayCommand(CanExecute = nameof(Livre))]
    private Task TentarDeNovo() => IniciarAsync();

    // ---------------------------------------------------------------- captura e processamento

    private bool PodeCapturar() => !Ocupado;

    [RelayCommand(CanExecute = nameof(PodeCapturar))]
    private Task Capturar() => Ocupado || _encerrado ? Task.CompletedTask : Acompanhar(EmOperacaoAsync(CapturarInternoAsync));

    private async Task CapturarInternoAsync()
    {
        if (_encerrado || _fonte is not { } fonte) return;
        var cfg = Formulario.Montar();
        bool camera = fonte is ICameraDeDocumentos;
        Ocupado = true;
        Rodape(null);
        TextoDoProgresso = camera ? "Capturando a foto…" : "Digitalizando…";
        PaginaCapturada captura;
        bool? borda;
        try
        {
            if (fonte is ICameraDeDocumentos cam)
            {
                var foto = await cam.CapturarFotoAsync(null, _vida.Token);
                TextoDoProgresso = "Tratando a imagem…";
                (captura, borda) = await Task.Run(() =>
                {
                    var compacta = _proc.Compactar(foto);
                    return (compacta, (bool?)_proc.Detectar(compacta).Encontrada);
                }, _vida.Token);
            }
            else
            {
                // Uma folha basta para o teste (o alimentador não puxa a pilha inteira).
                var lidas = await fonte.CapturarAsync(new OpcoesDeCaptura(cfg.Origem, cfg.Modo, cfg.DpiEfetivo, MaximoDePaginas: 1), null, _vida.Token);
                captura = lidas.FirstOrDefault() ?? throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.AlimentadorVazio, MensagemSemFolha);
                borda = null;
            }
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex) && _vida.IsCancellationRequested)
        {
            Ocupado = false;
            return;
        }
        catch (Exception ex)
        {
            Ocupado = false;
            var tipo = camera ? TipoDeFonte.Camera : TipoDeFonte.Scanner;
            await LiberarFonteAsync(); // erro do aparelho: a câmera não fica ligada
            MostrarErro(ex, tipo);
            return;
        }
        if (_encerrado) return;
        _ultima = captura;
        BordaDaCaptura = borda;
        _reprocessarDepois = true; // o EmOperacaoAsync processa com os valores do formulário de AGORA
    }

    private void Formulario_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConfiguracoesDigitalizacaoViewModel.Modo) or nameof(ConfiguracoesDigitalizacaoViewModel.Papel)
            or nameof(ConfiguracoesDigitalizacaoViewModel.Giro) or nameof(ConfiguracoesDigitalizacaoViewModel.Ocr)
            or nameof(ConfiguracoesDigitalizacaoViewModel.ResolucaoFinal) or nameof(ConfiguracoesDigitalizacaoViewModel.Realce)
            or nameof(ConfiguracoesDigitalizacaoViewModel.Nitidez) or nameof(ConfiguracoesDigitalizacaoViewModel.Compressao))
        {
            if (_ultima is null || _encerrado) return;
            // Revisão M6: no scanner só a Compressão vale (resolução final, realce e nitidez são da câmera) — mexer
            // neles daria um resultado idêntico, e com OCR ainda rodaria a orientação de novo.
            if (_ultima.Fonte == TipoDeFonte.Scanner && e.PropertyName is nameof(ConfiguracoesDigitalizacaoViewModel.ResolucaoFinal)
                    or nameof(ConfiguracoesDigitalizacaoViewModel.Realce) or nameof(ConfiguracoesDigitalizacaoViewModel.Nitidez))
                return;
            if (_emOperacao) { _reprocessarDepois = true; return; }
            Acompanhar(ReprocessarAsync());
        }
    }

    /// Processa a ÚLTIMA captura com os valores atuais do formulário (a mesma montagem do PDF). Um reprocessamento novo
    /// cancela o anterior; eles rodam um depois do outro (o orientador por OCR não é reentrante); só o último aparece.
    private Task ReprocessarAsync()
    {
        if (_ultima is not { } captura || _encerrado) return Task.CompletedTask;
        _cancelarProcessamento?.Cancel();
        var cts = _cancelarProcessamento = CancellationTokenSource.CreateLinkedTokenSource(_vida.Token);
        int geracao = ++_geracao;
        var cfg = Formulario.Montar();
        bool orientar = cfg.Ocr && cfg.Giro == GiroDaPagina.Automatico;
        Ocupado = true;
        TextoDoProgresso = orientar ? "Conferindo a orientação pelo texto…" : "Tratando a imagem…";
        var anterior = _processamento;
        return _processamento = ProcessarAsync(anterior, captura, cfg, orientar, cts, geracao);
    }

    private async Task ProcessarAsync(Task anterior, PaginaCapturada captura, ConfigRapida cfg, bool orientar,
        CancellationTokenSource cts, int geracao)
    {
        try { await anterior; } catch { /* o anterior já tratou */ }
        ResultadoDoTeste? r = null;
        Exception? falha = null;
        try
        {
            cts.Token.ThrowIfCancellationRequested();
            r = await Task.Run(() => Processar(captura, cfg, orientar, cts.Token), cts.Token);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex) && cts.IsCancellationRequested) { }
        catch (Exception ex) { falha = ex; }
        // Só o ÚLTIMO pedido mexe na tela: um velho que termina depois não solta o "ocupado" nem troca o resultado.
        if (geracao != _geracao || _encerrado) return;
        Ocupado = false;
        if (falha is not null)
        {
            _registrarFalha(falha);
            // Revisão M1: o resultado anterior foi feito com OUTROS valores — não pode ficar na tela nem ir para o PDF.
            Resultado = null;
            Rodape(MensagemFalhaAoTratar, erro: true);
            return;
        }
        if (r is not null)
        {
            Resultado = r;
            if (Mensagem == MensagemFalhaAoTratar) Rodape(null);
            OnPropertyChanged(nameof(TextoDoResultado));
        }
    }

    /// Revisão M4: um orientador NOVO a cada processamento (ele guarda o giro anterior, que muda a ordem das passadas e
    /// foi feito para valer por UMA montagem — como a bandeja e o "Salvar este teste" fazem), descartado no fim.
    private ResultadoDoTeste Processar(PaginaCapturada captura, ConfigRapida cfg, bool orientar, CancellationToken ct)
    {
        var orientador = orientar ? _criarOrientador() : null;
        try
        {
            var anotador = orientador is null ? null : new OrientadorQueAnota(orientador);
            var codificada = _preparar(cfg.ParaMontar(captura), anotador, ct);
            ct.ThrowIfCancellationRequested();
            var imagem = ImagensDaDigitalizacao.DaCaptura(new PaginaCapturada(codificada.Imagem, codificada.Formato, codificada.Dpi,
                codificada.Dpi, codificada.Largura, codificada.Altura, captura.Fonte));
            return new ResultadoDoTeste(imagem, codificada.Dpi, codificada.Largura, codificada.Altura, anotador?.Giro ?? 0,
                codificada.Imagem.LongLength, codificada.Formato, codificada.DpiNativo);
        }
        finally
        {
            try { (orientador as IDisposable)?.Dispose(); }
            catch (Exception ex) { _registrarFalha(ex); }
        }
    }

    /// Guarda o giro que o orientador pediu (para dizer na janela "girada pelo texto").
    private sealed class OrientadorQueAnota(IOrientadorDePagina interno) : IOrientadorDePagina
    {
        public int Giro { get; private set; }

        public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct)
        {
            Giro = (((interno.RotacaoParaEndireitar(pagina, ct) % 360) + 360) % 360) is var g && g % 90 == 0 ? g : 0;
            return Giro;
        }
    }

    // ---------------------------------------------------------------- salvar / fechar

    private bool PodeSalvarTeste() => PodeSalvar;

    /// "Salvar este teste": grava a última captura com os valores atuais como uma Digitalização rápida (pasta, nome, OCR,
    /// toast) — o único caminho pelo qual o teste escreve na pasta.
    [RelayCommand(CanExecute = nameof(PodeSalvarTeste))]
    private Task SalvarTeste() => Ocupado || _encerrado ? Task.CompletedTask : Acompanhar(EmOperacaoAsync(SalvarInternoAsync));

    private async Task SalvarInternoAsync()
    {
        if (_ultima is not { } captura || _reserva is not { } reserva || _encerrado) return;
        var cfg = Formulario.Montar();
        Ocupado = true;
        Rodape(null);
        TextoDoProgresso = cfg.Ocr ? "Salvando o teste (com OCR)…" : "Salvando o teste…";
        try
        {
            // Revisão I3: o motor não lança — guarda a página como imagem e devolve o erro; o rodapé diz o que houve.
            var r = await reserva.SalvarAsync([cfg.ParaMontar(captura)], cfg, captura.Fonte);
            if (r.Caminho is { } caminho) Rodape(MensagemSalvoEm(caminho));
            else Rodape(string.IsNullOrWhiteSpace(r.Erro) ? MensagemFalhaAoSalvar : MensagemFalhaAoSalvar + " " + r.Erro, erro: true);
        }
        catch (Exception ex)
        {
            _registrarFalha(ex);
            Rodape(MensagemFalhaAoSalvar, erro: true);
        }
        finally { Ocupado = false; }
    }

    private void Rodape(string? texto, bool erro = false)
    {
        Mensagem = texto;
        MensagemEhErro = erro && texto is not null;
    }

    /// Revisão M10: o detector da prévia não copia nem detecta quadros enquanto a foto/o tratamento/a gravação correm.
    partial void OnOcupadoChanged(bool value)
    {
        if (_detector is { } d) d.Pausado = value;
    }

    /// Para o observador do Closing (a janela não espera o encerramento): registra no mesmo lugar das outras falhas.
    internal void RegistrarFalha(Exception ex) => _registrarFalha(ex);

    /// Janela fechando: cancela o que estiver em curso, LIBERA o aparelho e, só depois de a abertura/foto/scan/gravação
    /// em curso terminar (revisão I1; com <see cref="PrazoDoEncerramentoPadrao"/>), devolve a reserva — sempre, mesmo que
    /// algum passo lance (revisão I4). Idempotente: devolve o mesmo encerramento.
    public Task EncerrarAsync() => _encerramento ??= EncerrarInternoAsync();

    private async Task EncerrarInternoAsync()
    {
        _encerrado = true;
        try
        {
            Formulario.PropertyChanged -= Formulario_PropertyChanged;
            Pintor.BitmapTrocado -= Pintor_BitmapTrocado;
            // Cada Cancel() roda os callbacks registrados (ex.: o AsTask(ct) do WinRT) e pode lançar: um não pula o outro.
            Cancelar(_vida);
            Cancelar(_cancelarProcessamento);
            _detector?.Parar();
            await LiberarFonteAsync();
            await EsperarOQueEstaEmCursoAsync();
            await LiberarFonteAsync(); // uma abertura que terminou depois do cancelamento
        }
        catch (Exception ex) { _registrarFalha(ex); }
        finally
        {
            var reserva = _reserva;
            _reserva = null;
            try { reserva?.Dispose(); }
            catch (Exception ex) { _registrarFalha(ex); }
        }
    }

    private void Cancelar(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (Exception ex) { _registrarFalha(ex); }
    }

    private async Task EsperarOQueEstaEmCursoAsync()
    {
        Task[] pendentes;
        lock (_emCurso) pendentes = [.. _emCurso, _processamento];
        var todas = Task.WhenAll(pendentes);
        using var prazo = new CancellationTokenSource();
        bool terminou = await Task.WhenAny(todas, Task.Delay(_prazoDoEncerramento, prazo.Token)) == todas;
        prazo.Cancel();
        if (!terminou)
        {
            _registrarFalha(new TimeoutException(
                $"Prévia do teste: o trabalho em curso não terminou em {_prazoDoEncerramento.TotalSeconds:0} s; a reserva foi devolvida assim mesmo."));
            _ = todas.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        else if (todas.Exception is { } ex) _registrarFalha(ex);
    }

    private void MostrarErro(Exception ex, TipoDeFonte tipo) =>
        MostrarErro(ex is DigitalizacaoException d ? d.Message : TradutorDeErrosDeDigitalizacao.Traduzir(ex, tipo).Message);

    private void MostrarErro(string mensagem)
    {
        MensagemDeErro = mensagem;
        Estado = EstadoDoTeste.Erro;
    }
}
