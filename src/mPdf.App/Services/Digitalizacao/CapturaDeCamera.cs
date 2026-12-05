using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace mPdf.App.Services.Digitalizacao;

/// Quadro BGRA32 compacto (cópia própria — seguro guardar).
public sealed record QuadroBgra(byte[] Pixels, int Largura, int Altura);

/// O mínimo do stream da câmera que a foto precisa — seam para testar a troca de modo sem hardware.
public interface IStreamDeCamera
{
    ModoDeVideo ModoAtual { get; }
    Task DefinirModoAsync(ModoDeVideo modo, CancellationToken ct);

    /// Ignora `descartar` quadros que chegarem a partir de agora e devolve uma cópia do seguinte.
    Task<QuadroBgra> ProximoQuadroAsync(int descartar, CancellationToken ct);
}

/// Foto na resolução máxima (spike A §8.1, opção A): troca o stream para o modo da foto, descarta o 1º quadro pós-troca
/// (exposição/foco ainda reassentando) e volta ao modo anterior — SEMPRE, mesmo com falha, prazo ou cancelamento,
/// para a prévia não ficar presa num modo de 2 fps.
public static class CapturaNoModoMaximo
{
    public static async Task<QuadroBgra> ExecutarAsync(
        IStreamDeCamera stream, ModoDeVideo modoFoto, TimeSpan prazoDoQuadro,
        IProgress<ProgressoDaCaptura>? progresso, Action<Exception> aoFalharAVolta, CancellationToken ct)
    {
        var anterior = stream.ModoAtual;
        bool trocar = anterior != modoFoto;
        try
        {
            if (trocar)
            {
                progresso?.Report(new(EtapaDaCaptura.TrocandoModo));
                await stream.DefinirModoAsync(modoFoto, ct).ConfigureAwait(false);
            }
            progresso?.Report(new(EtapaDaCaptura.AguardandoImagem));
            using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prazo.CancelAfter(prazoDoQuadro);
            try
            {
                return await EsperaComTempo.AguardarAsync(
                    stream.ProximoQuadroAsync(trocar ? 1 : 0, prazo.Token), prazoDoQuadro, TipoDeFonte.Camera, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, TipoDeFonte.Camera, ex);
            }
        }
        finally
        {
            if (trocar)
            {
                try { await stream.DefinirModoAsync(anterior, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { aoFalharAVolta(ex); }
            }
        }
    }
}

/// Leva os quadros da prévia a um <see cref="WriteableBitmap"/> WPF. Quadro chega em thread do Media Foundation; se a
/// UI ainda está pintando o anterior, o novo é DESCARTADO (spike A: 1080p a ~16 fps com WritePixels de ~2 ms — sem
/// fila, sem atraso acumulado). Copia o quadro para buffer próprio (o da câmera é reaproveitado).
public sealed class PintorDePrevia
{
    private readonly Action<Action> _despachar;
    private byte[]? _buffer;
    private int _pendente;
    private int _recebidos, _pintados, _descartados;

    public PintorDePrevia(Dispatcher dispatcher) : this(a => dispatcher.InvokeAsync(a, DispatcherPriority.Render)) { }

    internal PintorDePrevia(Action<Action> despachar) => _despachar = despachar;

    /// Só lido/trocado na thread da UI.
    public WriteableBitmap? Bitmap { get; private set; }

    /// O bitmap foi (re)criado — a View religa o `Image.Source`. Na thread da UI.
    public event EventHandler? BitmapTrocado;

    public int Recebidos => Volatile.Read(ref _recebidos);
    public int Pintados => Volatile.Read(ref _pintados);
    public int Descartados => Volatile.Read(ref _descartados);

    public ReceptorDeQuadro Receptor => Receber;

    public void Receber(ReadOnlySpan<byte> bgra, int largura, int altura)
    {
        Interlocked.Increment(ref _recebidos);
        int n = largura * altura * 4;
        if (largura <= 0 || altura <= 0 || bgra.Length < n) return;
        if (Interlocked.CompareExchange(ref _pendente, 1, 0) != 0) { Interlocked.Increment(ref _descartados); return; }
        // Com _pendente = 1 só esta thread escreve no buffer e só a UI o lê (até zerar _pendente).
        if (_buffer is null || _buffer.Length != n) _buffer = new byte[n];
        bgra[..n].CopyTo(_buffer);
        var buf = _buffer;
        try
        {
            _despachar(() => Pintar(buf, largura, altura));
        }
        catch
        {
            Volatile.Write(ref _pendente, 0); // dispatcher encerrado (janela fechando)
        }
    }

    private void Pintar(byte[] buf, int w, int h)
    {
        try
        {
            if (Bitmap is null || Bitmap.PixelWidth != w || Bitmap.PixelHeight != h)
            {
                Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                BitmapTrocado?.Invoke(this, EventArgs.Empty);
            }
            Bitmap.WritePixels(new Int32Rect(0, 0, w, h), buf, w * 4, 0);
            Interlocked.Increment(ref _pintados);
        }
        finally
        {
            Volatile.Write(ref _pendente, 0);
        }
    }
}
