using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

// Fakes de hardware — PRIVACIDADE: nenhum teste desta pasta abre a câmera ou o scanner reais.

internal sealed class FakeProvedor(TipoDeFonte tipo, params DispositivoDeDigitalizacao[] dispositivos) : IProvedorDeFontes
{
    public TipoDeFonte Tipo { get; } = tipo;
    public Exception? FalhaAoListar { get; set; }
    public Exception? FalhaAoAbrir { get; set; }
    public Func<DispositivoDeDigitalizacao, IFonteDeDigitalizacao>? Fabrica { get; set; }
    public Action? AntesDeDevolver { get; set; }
    public List<IFonteDeDigitalizacao> Abertas { get; } = [];

    public Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FalhaAoListar is { } f) throw f;
        return Task.FromResult<IReadOnlyList<DispositivoDeDigitalizacao>>(dispositivos);
    }

    public Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao d, CancellationToken ct)
    {
        if (FalhaAoAbrir is { } f) throw f;
        var fonte = Fabrica?.Invoke(d) ?? (d.Tipo == TipoDeFonte.Camera ? new FakeCamera(d) : new FakeScanner(d));
        Abertas.Add(fonte);
        AntesDeDevolver?.Invoke();
        return Task.FromResult(fonte);
    }
}

internal abstract class FakeFonte(DispositivoDeDigitalizacao d) : IFonteDeDigitalizacao
{
    public DispositivoDeDigitalizacao Dispositivo { get; } = d;
    public int Liberacoes;
    public bool Liberada => Liberacoes > 0;

    public abstract Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura o, IProgress<ProgressoDaCaptura>? p, CancellationToken ct);

    public void Dispose() => Interlocked.Increment(ref Liberacoes);
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class FakeScanner(DispositivoDeDigitalizacao d) : FakeFonte(d), IScannerDeDocumentos
{
    public CapacidadesDoScanner Capacidades { get; init; } = new([
        new(OrigemDoScanner.Vidro, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 1200, [150, 200, 300, 600]),
    ]);

    public override Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura o, IProgress<ProgressoDaCaptura>? p, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaginaCapturada>>([new([1, 2, 3], FormatoDaImagem.Png, o.Dpi, o.Dpi, 1, 1, TipoDeFonte.Scanner)]);
}

internal sealed class FakeCamera(DispositivoDeDigitalizacao d) : FakeFonte(d), ICameraDeDocumentos
{
    public CapacidadesDaCamera Capacidades { get; } =
        new([new(1920, 1080, 30, "MJPG")], new(1920, 1080, 30, "MJPG"), new(1920, 1080, 30, "MJPG"));

    public ReceptorDeQuadro? Receptor;
    public event EventHandler<DigitalizacaoException>? Falhou;

    public Task IniciarPreviaAsync(ReceptorDeQuadro receptor, ModoDeVideo? modo, CancellationToken ct) { Receptor = receptor; return Task.CompletedTask; }
    public Task PararPreviaAsync() { Receptor = null; return Task.CompletedTask; }

    public Task<PaginaCapturada> CapturarFotoAsync(IProgress<ProgressoDaCaptura>? p, CancellationToken ct) =>
        Task.FromResult(new PaginaCapturada(new byte[16], FormatoDaImagem.Bgra32, 0, 0, 2, 2, TipoDeFonte.Camera));

    public override async Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura o, IProgress<ProgressoDaCaptura>? p, CancellationToken ct) =>
        [await CapturarFotoAsync(p, ct)];

    public void Falhar(DigitalizacaoException ex) => Falhou?.Invoke(this, ex);
}

/// Stream de câmera roteirizado para a orquestração da foto (troca de modo / quadro / volta).
internal sealed class FakeStreamDeCamera(ModoDeVideo modoInicial) : IStreamDeCamera
{
    public ModoDeVideo ModoAtual { get; private set; } = modoInicial;
    public List<string> Eventos { get; } = [];
    public bool QuadroNuncaChega { get; set; }
    public Exception? FalhaAoTrocarPara { get; set; }
    public ModoDeVideo? ModoQueFalha { get; set; }
    public int? DescarteRecebido;

    public Task DefinirModoAsync(ModoDeVideo modo, CancellationToken ct)
    {
        Eventos.Add($"modo {modo.Largura}x{modo.Altura}");
        if (ModoQueFalha == modo && FalhaAoTrocarPara is { } f) throw f;
        ModoAtual = modo;
        return Task.CompletedTask;
    }

    public async Task<QuadroBgra> ProximoQuadroAsync(int descartar, CancellationToken ct)
    {
        DescarteRecebido = descartar;
        Eventos.Add($"quadro (descartar {descartar})");
        if (QuadroNuncaChega) await Task.Delay(Timeout.Infinite, ct);
        return new QuadroBgra(new byte[ModoAtual.Largura * ModoAtual.Altura * 4], ModoAtual.Largura, ModoAtual.Altura);
    }
}
