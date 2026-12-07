using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

// Digitalizar (Tarefa 4): fakes do diálogo — PRIVACIDADE: nenhum teste abre a câmera ou o scanner reais. As fontes
// guardam contadores (prévia ligada, liberações) para provar o ciclo de vida da câmera.

internal sealed class CatalogoFake : ICatalogoDeFontes
{
    public List<DispositivoDeDigitalizacao> Dispositivos { get; } = [];
    public Dictionary<string, Func<IFonteDeDigitalizacao>> Fabricas { get; } = [];
    public List<IFonteDeDigitalizacao> Abertas { get; } = [];
    public Exception? FalhaAoAbrir { get; set; }
    public TaskCompletionSource? SeguraAbertura { get; set; }
    public int Listagens;

    public static DispositivoDeDigitalizacao Cam(string id = "cam-1", string nome = "Câmera de documentos") => new(id, nome, TipoDeFonte.Camera);
    public static DispositivoDeDigitalizacao Scan(string id = "scan-1", string nome = "Brother DCP-T420W") => new(id, nome, TipoDeFonte.Scanner);

    public Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct = default)
    {
        Listagens++;
        return Task.FromResult<IReadOnlyList<DispositivoDeDigitalizacao>>(Dispositivos.ToList());
    }

    /// Segura a abertura de UM aparelho (por id) até o teste soltar — IGNORANDO o cancelamento: a abertura antiga
    /// chega ao catch depois que a nova já começou (corrida de troca de aparelho).
    public Dictionary<string, TaskCompletionSource> SeguraAberturaDe { get; } = [];

    public async Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao d, CancellationToken ct = default)
    {
        if (SeguraAberturaDe.TryGetValue(d.Id, out var porId)) await porId.Task;
        if (SeguraAbertura is { } s) await s.Task.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (FalhaAoAbrir is { } f) throw f;
        var fonte = Fabricas.TryGetValue(d.Id, out var fab) ? fab()
            : d.Tipo == TipoDeFonte.Camera ? new CameraRoteirizada(d) : new ScannerRoteirizado(d);
        Abertas.Add(fonte);
        return fonte;
    }

    public CameraRoteirizada UltimaCamera => Abertas.OfType<CameraRoteirizada>().Last();
    public ScannerRoteirizado UltimoScanner => Abertas.OfType<ScannerRoteirizado>().Last();
}

internal sealed class CameraRoteirizada(DispositivoDeDigitalizacao d) : ICameraDeDocumentos
{
    public DispositivoDeDigitalizacao Dispositivo { get; } = d;
    public CapacidadesDaCamera Capacidades { get; } =
        new([new(1920, 1080, 30, "MJPG")], new(1920, 1080, 30, "MJPG"), new(1920, 1080, 30, "MJPG"));

    public ReceptorDeQuadro? Receptor { get; private set; }
    public int PreviasIniciadas, PreviasParadas, Liberacoes, Fotos;
    public bool PreviaLigada => Receptor is not null && Liberacoes == 0;
    public bool Liberada => Liberacoes > 0;
    public bool BloquearFoto { get; set; }
    public Exception? FalhaNaFoto { get; set; }
    public Exception? FalhaAoIniciarPrevia { get; set; }
    public Func<PaginaCapturada> Foto { get; set; } = () => QuadroBgra(40, 30);

    /// Segura a foto até o teste soltar — IGNORANDO o cancelamento (driver que demora a desistir).
    public TaskCompletionSource? SeguraFoto { get; set; }

    public event EventHandler<DigitalizacaoException>? Falhou;

    public static PaginaCapturada QuadroBgra(int w, int h) =>
        new(new byte[w * h * 4], FormatoDaImagem.Bgra32, 0, 0, w, h, TipoDeFonte.Camera);

    public Task IniciarPreviaAsync(ReceptorDeQuadro receptor, ModoDeVideo? modo, CancellationToken ct)
    {
        if (FalhaAoIniciarPrevia is { } f) throw f;
        PreviasIniciadas++;
        Receptor = receptor;
        return Task.CompletedTask;
    }

    public Task PararPreviaAsync() { PreviasParadas++; Receptor = null; return Task.CompletedTask; }

    public async Task<PaginaCapturada> CapturarFotoAsync(IProgress<ProgressoDaCaptura>? p, CancellationToken ct)
    {
        Fotos++;
        p?.Report(new ProgressoDaCaptura(EtapaDaCaptura.TrocandoModo));
        if (BloquearFoto) await Task.Delay(Timeout.Infinite, ct);
        if (SeguraFoto is { } s) await s.Task;
        if (FalhaNaFoto is { } f) throw f;
        return Foto();
    }

    public async Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura o, IProgress<ProgressoDaCaptura>? p, CancellationToken ct) =>
        [await CapturarFotoAsync(p, ct)];

    public void Falhar(DigitalizacaoException ex) => Falhou?.Invoke(this, ex);

    public void Dispose() { Liberacoes++; Receptor = null; }
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class ScannerRoteirizado(DispositivoDeDigitalizacao d) : IScannerDeDocumentos
{
    public DispositivoDeDigitalizacao Dispositivo { get; } = d;
    public int Liberacoes;
    public bool Liberada => Liberacoes > 0;
    public bool Bloquear { get; set; }
    public Exception? Falha { get; set; }
    public List<OpcoesDeCaptura> Pedidos { get; } = [];

    public CapacidadesDoScanner Capacidades { get; init; } = new([
        new(OrigemDoScanner.Vidro, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 1200, [150, 200, 300, 600]),
    ]);

    /// Páginas por digitalização: vidro = 1, alimentador = `PaginasNoAlimentador` (limitadas por `MaximoDePaginas`,
    /// como o WIA, salvo `IgnorarMaximoDePaginas` = driver que puxa todas as folhas mesmo assim).
    public int PaginasNoAlimentador { get; set; } = 3;
    public bool IgnorarMaximoDePaginas { get; set; }

    /// Imagem da i-ésima folha (null = PNG falso de 4 bytes começando por i).
    public Func<int, PaginaCapturada>? Gerar { get; set; }

    /// WIA travado: a chamada IGNORA o cancelamento e só volta quando o teste chamar <see cref="Destravar"/>.
    public bool Travar { get; set; }
    private readonly TaskCompletionSource _destravar = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Destravar() => _destravar.TrySetResult();

    public async Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura o, IProgress<ProgressoDaCaptura>? p, CancellationToken ct)
    {
        Pedidos.Add(o);
        p?.Report(new ProgressoDaCaptura(EtapaDaCaptura.Digitalizando));
        if (Travar) await _destravar.Task;
        if (Bloquear) await Task.Delay(Timeout.Infinite, ct);
        if (Falha is { } f) throw f;
        int n = o.Origem == OrigemDoScanner.Vidro ? 1 : PaginasNoAlimentador;
        if (o.MaximoDePaginas > 0 && !IgnorarMaximoDePaginas) n = Math.Min(n, o.MaximoDePaginas);
        return Enumerable.Range(0, n)
            .Select(i => Gerar?.Invoke(i) ?? new PaginaCapturada([(byte)i, 1, 2, 3], FormatoDaImagem.Png, o.Dpi, o.Dpi, 1, 1, TipoDeFonte.Scanner))
            .ToList();
    }

    public void Dispose() => Liberacoes++;
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}

/// Processamento sem OpenCV: devolve uma folha cinza pequena com os flags pedidos e registra as opções recebidas.
internal sealed class ProcessamentoFake : IProcessamentoDaDigitalizacao
{
    public bool BordaEncontrada { get; set; } = true;
    public double Dpi { get; set; } = 205;
    /// Dpi do encaixe antes da Resolução final (0 = igual a `Dpi`).
    public double DpiNativo { get; set; }
    public List<OpcoesDaFolha> Processamentos { get; } = [];
    public int Compactacoes, Deteccoes;

    public static readonly IReadOnlyList<PontoDaFolha> CantosDetectados =
        [new(4, 3), new(36, 3), new(36, 27), new(4, 27)];

    public PaginaCapturada Compactar(PaginaCapturada captura) { Compactacoes++; return captura; }

    public DeteccaoDaFolha Detectar(PaginaCapturada c)
    {
        Deteccoes++;
        return BordaEncontrada
            ? new DeteccaoDaFolha(CantosDetectados, true, c.LarguraPx, c.AlturaPx)
            : new DeteccaoDaFolha([new(0, 0), new(c.LarguraPx, 0), new(c.LarguraPx, c.AlturaPx), new(0, c.AlturaPx)], false, c.LarguraPx, c.AlturaPx);
    }

    public FolhaProcessada Processar(PaginaCapturada c, OpcoesDaFolha o)
    {
        Processamentos.Add(o);
        var det = Detectar(c);
        var cantos = o.CantosManuais ?? det.Cantos;
        int w = 20, h = 28;
        return new FolhaProcessada(new byte[w * h], FormatoDePixels.Cinza8, w, h, Dpi, PapelDaFolha.A4, cantos,
            BordaEncontrada: o.CantosManuais is null && BordaEncontrada, CantosManuais: o.CantosManuais is not null, o.Modo, 0, DpiNativo);
    }
}

/// Montagem + OCR roteirizados (sem PDF de verdade).
internal sealed class ConclusaoFake
{
    public List<IReadOnlyList<PaginaParaMontar>> Montagens { get; } = [];
    public List<bool> Orientacoes { get; } = [];
    public List<byte[]> OcrsPedidos { get; } = [];
    public bool BloquearMontagem { get; set; }
    public bool BloquearOcr { get; set; }
    public Exception? FalhaNaMontagem { get; set; }

    public ResultadoDaMontagem Montar(IReadOnlyList<PaginaParaMontar> paginas, bool orientar, IProgress<int>? progresso, CancellationToken ct)
    {
        Montagens.Add(paginas);
        Orientacoes.Add(orientar);
        for (int i = 0; i < paginas.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progresso?.Report(i + 1);
        }
        if (BloquearMontagem) Task.Delay(Timeout.Infinite, ct).Wait(ct);
        if (FalhaNaMontagem is { } f) throw f;
        return new ResultadoDaMontagem([1, 2, 3], []);
    }

    /// Segura o OCR até o teste soltar (respeita o cancelamento, como o real).
    public TaskCompletionSource? SeguraOcr { get; set; }

    /// Espelha o ServicoDeOcr real: todas as páginas falhando NÃO lança — devolve o mesmo PDF com `Falhas`.
    public bool TodasAsPaginasDoOcrFalham { get; set; }

    public async Task<ResultadoDoOcrEmPdf> Ocr(byte[] pdf, IProgress<OcrProgress>? progresso, CancellationToken ct)
    {
        OcrsPedidos.Add(pdf);
        progresso?.Report(new OcrProgress(1, 1));
        if (BloquearOcr) await Task.Delay(Timeout.Infinite, ct);
        if (SeguraOcr is { } s) await s.Task.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (TodasAsPaginasDoOcrFalham) return new ResultadoDoOcrEmPdf(pdf, 1, 0, 1);
        return new ResultadoDoOcrEmPdf([.. pdf, 9], 1, 1, 0);
    }
}
