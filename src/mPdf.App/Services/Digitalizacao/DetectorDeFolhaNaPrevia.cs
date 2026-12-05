namespace mPdf.App.Services.Digitalizacao;

/// T7 ("Testar agora" com prévia): o contorno da folha DESENHADO SOBRE A PRÉVIA AO VIVO, para o ajuste fino da posição
/// da câmera. Os quadros chegam na thread do Media Foundation (~16–30 fps); a detecção (ProcessadorDeFolha.Detectar,
/// reduz a 1000 px) custa dezenas de ms — então só 1 quadro a cada <see cref="Intervalo"/> é copiado e detectado FORA
/// da thread do quadro, e nunca duas detecções ao mesmo tempo (quadro que chega com uma em curso é ignorado). O
/// resultado vai à UI por `naUi`. Depois de <see cref="Parar"/> nada mais é entregue.
public sealed class DetectorDeFolhaNaPrevia
{
    public static readonly TimeSpan IntervaloPadrao = TimeSpan.FromMilliseconds(400);

    private readonly Func<PaginaCapturada, DeteccaoDaFolha> _detectar;
    private readonly Action<Action> _naUi;
    private readonly Func<TimeSpan> _relogio;
    private readonly Action<Exception> _registrarFalha;
    private readonly Func<Action, Task> _emSegundoPlano;
    private int _emCurso;
    private long _ultimoTicks = long.MinValue;
    private volatile bool _parado;

    public DetectorDeFolhaNaPrevia(Action<Action> naUi, Func<PaginaCapturada, DeteccaoDaFolha>? detectar = null,
        Func<TimeSpan>? relogio = null, TimeSpan? intervalo = null, Action<Exception>? registrarFalha = null,
        Func<Action, Task>? emSegundoPlano = null)
    {
        _naUi = naUi ?? throw new ArgumentNullException(nameof(naUi));
        _detectar = detectar ?? ProcessadorDeFolha.Detectar;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _relogio = relogio ?? (() => sw.Elapsed);
        Intervalo = intervalo ?? IntervaloPadrao;
        _registrarFalha = registrarFalha ?? CrashLog.Append;
        _emSegundoPlano = emSegundoPlano ?? Task.Run;
    }

    public TimeSpan Intervalo { get; }

    /// Detecção pronta (na thread da UI). `null` nunca: sem folha vem `Encontrada = false`.
    public event Action<DeteccaoDaFolha>? Detectou;

    /// Detecções iniciadas (testes/diagnóstico).
    public int Deteccoes => Volatile.Read(ref _deteccoes);
    private int _deteccoes;

    public void Parar() => _parado = true;

    /// Revisão M10: pausado (foto/tratamento/gravação do teste em curso), o quadro nem é copiado — 1080p em BGRA são
    /// ~8 MB no LOH a cada detecção, competindo com a captura e o OCR.
    public bool Pausado { get => _pausado; set => _pausado = value; }
    private volatile bool _pausado;

    /// Receptor de quadro (thread do Media Foundation). Copia só o quadro que vai ser detectado.
    public void Receber(ReadOnlySpan<byte> bgra, int largura, int altura)
    {
        if (_parado || _pausado || largura <= 0 || altura <= 0 || bgra.Length < largura * altura * 4) return;
        long agora = _relogio().Ticks;
        long ultimo = Interlocked.Read(ref _ultimoTicks);
        if (ultimo != long.MinValue && agora - ultimo < Intervalo.Ticks) return;
        if (Interlocked.CompareExchange(ref _emCurso, 1, 0) != 0) return;
        Interlocked.Exchange(ref _ultimoTicks, agora);
        Interlocked.Increment(ref _deteccoes);
        var quadro = new PaginaCapturada(bgra[..(largura * altura * 4)].ToArray(), FormatoDaImagem.Bgra32, 0, 0, largura, altura, TipoDeFonte.Camera);
        try
        {
            _ = _emSegundoPlano(() => Detectar(quadro));
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _emCurso, 0);
            _registrarFalha(ex);
        }
    }

    private void Detectar(PaginaCapturada quadro)
    {
        try
        {
            var d = _detectar(quadro);
            if (_parado) return;
            _naUi(() => { if (!_parado) Detectou?.Invoke(d); });
        }
        catch (Exception ex) { _registrarFalha(ex); } // um quadro ruim não derruba a prévia
        finally { Volatile.Write(ref _emCurso, 0); }
    }
}
