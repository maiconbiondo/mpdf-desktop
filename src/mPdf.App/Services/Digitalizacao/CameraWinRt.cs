using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace mPdf.App.Services.Digitalizacao;

/// Câmeras que o Windows reconhece (UVC). Listar só ENUMERA — não abre a câmera (o LED não acende).
public sealed class ProvedorDeCamerasWinRt : IProvedorDeFontes
{
    public TipoDeFonte Tipo => TipoDeFonte.Camera;

    public async Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct)
    {
        var devs = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(ct).ConfigureAwait(false);
        return devs.Where(d => d.IsEnabled).Select(d => new DispositivoDeDigitalizacao(d.Id, d.Name, TipoDeFonte.Camera)).ToList();
    }

    // MediaCapture criado e inicializado em thread MTA do pool (medido no spike A; não amarra a UI thread).
    public Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct) =>
        Task.Run<IFonteDeDigitalizacao>(async () => await CameraWinRt.AbrirAsync(dispositivo, ct).ConfigureAwait(false), ct);
}

/// Câmera de documentos via `MediaCapture` + `MediaFrameReader` (spike A §8.1):
/// - leitor SEM subtipo (pedir BGRA/NV12 a uma fonte MJPG dá `OutputFormatNotSupported` por STATUS); o MF entrega
///   NV12, convertido por <see cref="Nv12ParaBgra"/>; outros formatos (YUY2 do modo máximo) via `SoftwareBitmap.Convert`;
/// - todo status é lido (<see cref="VerificadorDeStatus"/>), todo await de evento tem prazo;
/// - exposição/foco/balanço AUTOMÁTICOS pelos controles legados (`vdc.Exposure/Focus/WhiteBalance.TrySetAuto`) — os
///   modernos (`ExposureControl`, `FocusControl`) não são suportados no C925e e LANÇAM; a prévia fica ≤ 1080p porque
///   com pouca luz a exposição automática derruba o fps (14–16 fps a 1080p medido) e o modo máximo tem 2 fps;
/// - antes da foto o stream precisa de ~1,5 s ligado para exposição/foco assentarem; depois, troca para o modo máximo,
///   descarta 1 quadro e volta (<see cref="CapturaNoModoMaximo"/>);
/// - Dispose: leitor parado e liberado, depois `MediaCapture.Dispose` — que solta a câmera de verdade.
internal sealed class CameraWinRt : ICameraDeDocumentos
{
    private static readonly TimeSpan PrazoDeInicializacao = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PrazoDeComando = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan TempoDeAssentamento = TimeSpan.FromMilliseconds(1500);

    private readonly LiberacaoDeRecursos _liberacao = new(CrashLog.Append);
    private readonly Dictionary<ModoDeVideo, VideoEncodingProperties> _propriedades = [];
    private readonly object _travaQuadro = new();
    private readonly List<Espera> _esperas = [];
    private readonly SemaphoreSlim _comandos = new(1, 1);

    private MediaCapture? _captura;
    private MediaFrameSource? _fonte;
    private MediaStreamType _tipoDoStream;
    private MediaFrameReader? _leitor;
    private bool _lendo;
    private readonly Stopwatch _desdeQueLigou = new();
    private volatile ReceptorDeQuadro? _receptor;
    // Revisão final (Minor 5/7): erro por quadro com teto no CrashLog e falha da prévia depois de uma sequência; NV12
    // direto só enquanto o driver entregar o plano compacto (senão, conversão do Windows, que entende o stride).
    private readonly ErrosDeQuadro _errosDeQuadro = new();
    private bool _nv12Direto = true;
    private byte[] _nv12 = [];
    private byte[] _bgra = [];
    private ModoDeVideo? _modoAtual;
    private CapacidadesDaCamera? _capacidades;
    private int _descartada;

    private CameraWinRt(DispositivoDeDigitalizacao dispositivo) => Dispositivo = dispositivo;

    public DispositivoDeDigitalizacao Dispositivo { get; }
    public CapacidadesDaCamera Capacidades => _capacidades ?? throw new ObjectDisposedException(nameof(CameraWinRt));
    private ModoDeVideo ModoAtual => _modoAtual ?? Capacidades.ModoPrevia;

    public event EventHandler<DigitalizacaoException>? Falhou;

    /// Status dos controles automáticos (só diagnóstico — `TrySetAuto` devolve bool, não lança).
    internal (bool Exposicao, bool Foco, bool Balanco) Automaticos { get; private set; }

    public static async Task<CameraWinRt> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct)
    {
        var camera = new CameraWinRt(dispositivo);
        try
        {
            await camera.InicializarAsync(ct).ConfigureAwait(false);
            return camera;
        }
        catch (Exception ex)
        {
            await camera.DisposeAsync().ConfigureAwait(false);
            if (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex)) throw new OperationCanceledException("Abertura cancelada.", ex, ct);
            throw TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Camera);
        }
    }

    private async Task InicializarAsync(CancellationToken ct)
    {
        var captura = new MediaCapture();
        _captura = captura;
        _liberacao.Adicionar("MediaCapture.Dispose", captura.Dispose);
        await Esperar(captura.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = Dispositivo.Id,
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
        }).AsTask(ct), PrazoDeInicializacao, ct).ConfigureAwait(false);

        captura.Failed += AoFalharACaptura;
        _liberacao.Adicionar("MediaCapture.Failed -=", () => captura.Failed -= AoFalharACaptura);

        _fonte = captura.FrameSources.Values.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
              ?? captura.FrameSources.Values.FirstOrDefault(s => s.Info.MediaStreamType == MediaStreamType.VideoRecord)
              ?? throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera);
        _tipoDoStream = _fonte.Info.MediaStreamType;

        foreach (var p in captura.VideoDeviceController.GetAvailableMediaStreamProperties(_tipoDoStream).OfType<VideoEncodingProperties>())
        {
            double fps = p.FrameRate.Denominator == 0 ? 0 : p.FrameRate.Numerator / (double)p.FrameRate.Denominator;
            var modo = new ModoDeVideo((int)p.Width, (int)p.Height, Math.Round(fps, 2), p.Subtype);
            _propriedades.TryAdd(modo, p);
        }
        var modos = _propriedades.Keys.ToList();
        _capacidades = new CapacidadesDaCamera(modos, EscolhaDeModoDeVideo.Previa(modos), EscolhaDeModoDeVideo.Foto(modos));
        LigarAutomaticos(captura.VideoDeviceController);
    }

    private void LigarAutomaticos(Windows.Media.Devices.VideoDeviceController vdc)
    {
        static bool Auto(Windows.Media.Devices.MediaDeviceControl c)
        {
            try { return c.Capabilities.Supported && c.Capabilities.AutoModeSupported && c.TrySetAuto(true); }
            catch (Exception) { return false; } // driver que lança em controle legado: segue sem
        }
        Automaticos = (Auto(vdc.Exposure), Auto(vdc.Focus), Auto(vdc.WhiteBalance));
    }

    // ---- prévia ----

    public Task IniciarPreviaAsync(ReceptorDeQuadro receptor, ModoDeVideo? modo, CancellationToken ct) =>
        Comando(async () =>
        {
            var alvo = modo ?? Capacidades.ModoPrevia;
            if (_modoAtual != alvo) await DefinirModoInternoAsync(alvo, ct).ConfigureAwait(false);
            _receptor = receptor;
            await GarantirLeituraAsync(ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task PararPreviaAsync() =>
        Comando(async () =>
        {
            _receptor = null;
            await PararLeituraAsync().ConfigureAwait(false);
            return true;
        }, CancellationToken.None);

    // ---- foto ----

    public Task<PaginaCapturada> CapturarFotoAsync(IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct) =>
        Comando(async () =>
        {
            progresso?.Report(new(EtapaDaCaptura.Preparando));
            if (_modoAtual is null) await DefinirModoInternoAsync(Capacidades.ModoPrevia, ct).ConfigureAwait(false);
            bool estavaParada = !_lendo;
            await GarantirLeituraAsync(ct).ConfigureAwait(false);
            var falta = TempoDeAssentamento - _desdeQueLigou.Elapsed;
            if (falta > TimeSpan.Zero) await Task.Delay(falta, ct).ConfigureAwait(false);

            var foto = Capacidades.ModoFoto;
            var prazo = TimeSpan.FromSeconds(10) + TimeSpan.FromSeconds(foto.Fps > 0 ? 3 / foto.Fps : 5);
            var quadro = await CapturaNoModoMaximo.ExecutarAsync(new StreamSemTrava(this), foto, prazo, progresso,
                ex => Falhou?.Invoke(this, TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Camera)), ct).ConfigureAwait(false);

            if (estavaParada && _receptor is null) await PararLeituraAsync().ConfigureAwait(false);
            progresso?.Report(new(EtapaDaCaptura.Concluida, 1));
            return new PaginaCapturada(quadro.Pixels, FormatoDaImagem.Bgra32, 0, 0, quadro.Largura, quadro.Altura, TipoDeFonte.Camera);
        }, ct);

    public async Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura opcoes, IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct) =>
        [await CapturarFotoAsync(progresso, ct).ConfigureAwait(false)];

    // ---- quadro para a foto (chamado pela orquestração, já dentro de um Comando) ----

    private Task<QuadroBgra> ProximoQuadroAsync(int descartar, CancellationToken ct)
    {
        var espera = new Espera(descartar);
        lock (_travaQuadro) _esperas.Add(espera);
        if (ct.CanBeCanceled)
        {
            var reg = ct.Register(() =>
            {
                lock (_travaQuadro) _esperas.Remove(espera);
                espera.Tcs.TrySetCanceled(ct);
            });
            espera.Tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        }
        return espera.Tcs.Task;
    }

    private async Task DefinirModoInternoAsync(ModoDeVideo modo, CancellationToken ct)
    {
        if (!_propriedades.TryGetValue(modo, out var p))
            throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera);
        await Esperar(Captura.VideoDeviceController.SetMediaStreamPropertiesAsync(_tipoDoStream, p).AsTask(ct), PrazoDeComando, ct)
            .ConfigureAwait(false);
        _modoAtual = modo;
    }

    private async Task GarantirLeituraAsync(CancellationToken ct)
    {
        if (_leitor is null)
        {
            // SEM subtipo (Gotcha 1 do spike).
            var leitor = await Esperar(Captura.CreateFrameReaderAsync(_fonte!).AsTask(ct), PrazoDeComando, ct).ConfigureAwait(false);
            leitor.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            leitor.FrameArrived += AoChegarQuadro;
            _leitor = leitor;
            _liberacao.Adicionar("MediaFrameReader", async () =>
            {
                leitor.FrameArrived -= AoChegarQuadro;
                try { if (_lendo) await leitor.StopAsync().AsTask().ConfigureAwait(false); }
                finally { leitor.Dispose(); }
            });
        }
        if (_lendo) return;
        var status = await Esperar(_leitor.StartAsync().AsTask(ct), PrazoDeComando, ct).ConfigureAwait(false);
        VerificadorDeStatus.Garantir(status);
        _lendo = true;
        _desdeQueLigou.Restart();
    }

    private async Task PararLeituraAsync()
    {
        if (_leitor is null || !_lendo) return;
        _lendo = false;
        _desdeQueLigou.Reset();
        await Esperar(_leitor.StopAsync().AsTask(), PrazoDeComando, CancellationToken.None).ConfigureAwait(false);
    }

    private MediaCapture Captura => _captura ?? throw new ObjectDisposedException(nameof(CameraWinRt));

    // ---- quadros (thread do Media Foundation) ----

    private void AoChegarQuadro(MediaFrameReader leitor, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var quadro = leitor.TryAcquireLatestFrame();
            var bitmap = quadro?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap is null) { Interlocked.Increment(ref _descartada); return; } // Realtime: quadro perdido, normal
            lock (_travaQuadro)
            {
                int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
                if (!ConverterParaBgra(bitmap, w, h)) return;
                _errosDeQuadro.Sucesso();
                var span = new ReadOnlySpan<byte>(_bgra, 0, w * h * 4);
                try { _receptor?.Invoke(span, w, h); }
                catch (Exception ex) { CrashLog.Append(ex); } // receptor quebrado não derruba a câmera
                for (int i = _esperas.Count - 1; i >= 0; i--)
                {
                    var e = _esperas[i];
                    if (e.Descartar-- > 0) continue;
                    _esperas.RemoveAt(i);
                    e.Tcs.TrySetResult(new QuadroBgra(span.ToArray(), w, h));
                }
            }
        }
        catch (Exception ex)
        {
            bool registrar, falhar;
            lock (_travaQuadro) (registrar, falhar) = _errosDeQuadro.Falha(ex);
            if (registrar) CrashLog.Append(ex);
            if (falhar)
            {
                // A prévia "congelada" sem aviso vira erro pt-BR: o diálogo/motor mostram e soltam a câmera.
                var erro = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera);
                FalharEsperas(erro);
                try { Falhou?.Invoke(this, erro); } catch (Exception ex2) { CrashLog.Append(ex2); }
            }
        }
    }

    private bool ConverterParaBgra(SoftwareBitmap bitmap, int w, int h)
    {
        int n = w * h * 4;
        if (_bgra.Length != n) _bgra = new byte[n];
        if (_nv12Direto && bitmap.BitmapPixelFormat == BitmapPixelFormat.Nv12 && (w & 1) == 0 && (h & 1) == 0)
        {
            int tam = Nv12ParaBgra.TamanhoNv12(w, h, w);
            if (_nv12.Length != tam) _nv12 = new byte[tam];
            try
            {
                bitmap.CopyToBuffer(_nv12.AsBuffer()); // compacto: stride = largura (medido na C925e)
                Nv12ParaBgra.Converter(_nv12, w, h, w, _bgra);
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
            {
                // Driver que alinha o stride (plano maior que o compacto): daqui em diante a conversão do Windows.
                CrashLog.Append(ex);
                _nv12Direto = false;
            }
        }
        if (bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8)
        {
            bitmap.CopyToBuffer(_bgra.AsBuffer());
            return true;
        }
        using var convertido = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        convertido.CopyToBuffer(_bgra.AsBuffer());
        return true;
    }

    private void AoFalharACaptura(MediaCapture sender, MediaCaptureFailedEventArgs args)
    {
        var erro = TradutorDeErrosDeDigitalizacao.DeCodigo(args.Code, TipoDeFonte.Camera);
        FalharEsperas(erro);
        try { Falhou?.Invoke(this, erro); } catch (Exception ex) { CrashLog.Append(ex); }
    }

    private void FalharEsperas(Exception erro)
    {
        lock (_travaQuadro)
        {
            foreach (var e in _esperas) e.Tcs.TrySetException(erro);
            _esperas.Clear();
        }
    }

    // ---- infraestrutura ----

    /// Comandos em série (prévia/foto/parar não se cruzam) + tradução: cancelamento vira OperationCanceled,
    /// o resto vira DigitalizacaoException pt-BR.
    private async Task<T> Comando<T>(Func<Task<T>> acao, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_liberacao.Liberado, this);
        await _comandos.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_liberacao.Liberado, this);
            return await Task.Run(acao, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            throw new OperationCanceledException("Captura cancelada.", ex, ct);
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            throw TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Camera);
        }
        finally
        {
            _comandos.Release();
        }
    }

    private static Task<T> Esperar<T>(Task<T> t, TimeSpan prazo, CancellationToken ct) =>
        EsperaComTempo.AguardarAsync(t, prazo, TipoDeFonte.Camera, ct);

    private static Task Esperar(Task t, TimeSpan prazo, CancellationToken ct) =>
        EsperaComTempo.AguardarAsync(t, prazo, TipoDeFonte.Camera, ct);

    public async ValueTask DisposeAsync()
    {
        if (_liberacao.Liberado) return;
        _receptor = null;
        FalharEsperas(new OperationCanceledException("Câmera fechada."));
        // Espera (com prazo) o comando em curso terminar — a foto pendente acabou de ser cancelada acima.
        bool pegou = await _comandos.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        try
        {
            await Task.Run(() => _liberacao.LiberarAsync(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
            _captura = null;
            _leitor = null;
            _lendo = false;
        }
        finally
        {
            if (pegou) _comandos.Release(); // quem esperava o semáforo acorda e recebe ObjectDisposedException
        }
    }

    /// Bloqueia até liberar (≤ ~1,5 s medido; prazo por passo). Na UI, prefira `DisposeAsync`.
    public void Dispose()
    {
        try { Task.Run(() => DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(15)); }
        catch (Exception ex) { CrashLog.Append(ex); }
    }

    private sealed class Espera(int descartar)
    {
        public int Descartar = descartar;
        public TaskCompletionSource<QuadroBgra> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// A orquestração da foto chama DefinirModo de dentro de um Comando — este adaptador evita reentrar no semáforo.
    private sealed class StreamSemTrava(CameraWinRt c) : IStreamDeCamera
    {
        public ModoDeVideo ModoAtual => c.ModoAtual;
        public Task DefinirModoAsync(ModoDeVideo modo, CancellationToken ct) => c.DefinirModoInternoAsync(modo, ct);
        public Task<QuadroBgra> ProximoQuadroAsync(int descartar, CancellationToken ct) => c.ProximoQuadroAsync(descartar, ct);
    }
}
