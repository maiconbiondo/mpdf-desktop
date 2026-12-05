using mPdf.Editing;
using mPdf.Ocr;

namespace mPdf.App.Services;

/// Camadas reconhecidas (px topo-esquerda, na resolução do bitmap de OCR) + páginas que FALHARAM (não abortam as
/// demais).
public sealed record ResultadoDoReconhecimento(List<OcrTextLayer> Camadas, int Falhas);

/// PDF depois do OCR. `PaginasAnalisadas` = páginas sem texto (alvos); `PaginasReconhecidas` = as que ganharam camada.
/// Sem alvo ou sem nada reconhecido, `Pdf` é a MESMA referência da entrada.
public sealed record ResultadoDoOcrEmPdf(byte[] Pdf, int PaginasAnalisadas, int PaginasReconhecidas, int Falhas);

/// Digitalizar (Tarefa 3): núcleo do "Reconhecer texto (OCR)" extraído do `DocumentViewModel` para um serviço SEM VM
/// (PDF -> PDF): páginas sem texto -> rasteriza 300 dpi -> `IOcrEngine.Recognize` -> `OcrTextLayer` ->
/// `IPdfEditor.ApplyOcrTextLayer`. O VM usa as peças (`PaginasSemTexto`/`Reconhecer`/`AplicarCamadas`) e mantém o seu
/// fluxo (funil de edição, faixa de progresso, avisos); o modo rápido da Digitalização usa `AplicarOcrAsync` antes de
/// existir aba (o PDF já sai pesquisável e a aba nasce limpa).
public sealed class ServicoDeOcr : IDisposable
{
    public const string Idiomas = TesseractOcrEngine.DefaultLanguages;

    private readonly IPdfEditor _editor;
    private readonly Func<IOcrEngine>? _motorEmprestado;
    private readonly Func<IOcrEngine> _criarMotorProprio;
    private readonly Func<byte[], IOcrPageRasterizer> _rasterizador;
    private readonly object _trava = new();
    private IOcrEngine? _motorProprio;

    /// `motor`: motor EMPRESTADO (quem passa cuida da vida dele — o VM passa o seu `GetOcrEngine`). Sem ele, o serviço
    /// cria o próprio (`motorProprio`, padrão `TesseractOcrEngine`) só no 1º reconhecimento e o libera no `Dispose`.
    /// `rasterizador` padrão = `OcrPageRasterizer` (render nativo próprio, separado do visualizador).
    public ServicoDeOcr(IPdfEditor editor, Func<IOcrEngine>? motor = null,
        Func<byte[], IOcrPageRasterizer>? rasterizador = null, Func<IOcrEngine>? motorProprio = null)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _motorEmprestado = motor;
        _criarMotorProprio = motorProprio ?? (() => new TesseractOcrEngine());
        _rasterizador = rasterizador ?? (pdf => new OcrPageRasterizer(pdf));
    }

    /// Páginas SEM texto extraível (alvos do OCR). Abre e descarta um rasterizador próprio.
    public int[] PaginasSemTexto(byte[] pdf)
    {
        using var raster = _rasterizador(pdf);
        var alvos = new List<int>();
        for (int i = 0; i < raster.PageCount; i++)
            if (!raster.PaginaTemTexto(i)) alvos.Add(i);
        return alvos.ToArray();
    }

    /// Laço de reconhecimento (chamar fora da UI thread): 1 página por vez, liberando o bitmap antes da próxima.
    /// Reporta "página N de M" ANTES de cada página; cancelamento checado no topo — o laço PARA sem lançar (quem chama
    /// decide pelo token e descarta as camadas parciais). Uma página que falha conta em `Falhas` e o laço segue.
    public ResultadoDoReconhecimento Reconhecer(byte[] pdf, int[] alvos, IProgress<OcrProgress>? progresso, CancellationToken ct)
    {
        var camadas = new List<OcrTextLayer>();
        int falhas = 0;
        if (alvos.Length == 0) return new ResultadoDoReconhecimento(camadas, 0);
        var motor = Motor();
        using var raster = _rasterizador(pdf);
        for (int i = 0; i < alvos.Length; i++)
        {
            if (ct.IsCancellationRequested) break;
            progresso?.Report(new OcrProgress(i + 1, alvos.Length));
            int pagina = alvos[i];
            try
            {
                var renderizada = raster.RasterizeForOcr(pagina);
                var res = motor.Recognize(renderizada.Bgra, renderizada.WidthPx, renderizada.HeightPx, Idiomas);
                var caixas = new List<OcrTextBox>();
                foreach (var w in res.Words)
                    if (!string.IsNullOrWhiteSpace(w.Text))
                        caixas.Add(new OcrTextBox(w.Text, w.LeftPx, w.TopPx, w.WidthPx, w.HeightPx));
                if (caixas.Count > 0)
                    camadas.Add(new OcrTextLayer(pagina, renderizada.WidthPx, renderizada.HeightPx, caixas));
            }
            catch (Exception) { falhas++; } // uma página que falha não aborta as outras
        }
        return new ResultadoDoReconhecimento(camadas, falhas);
    }

    /// Grava as camadas invisíveis (`IPdfEditor.ApplyOcrTextLayer`). Exceções do motor passam (`PdfSignedDocument-
    /// Exception`, `PdfEditingException` — já pt-BR).
    public byte[] AplicarCamadas(byte[] pdf, IReadOnlyList<OcrTextLayer> camadas) => _editor.ApplyOcrTextLayer(pdf, camadas);

    /// Tudo junto, fora da UI thread. Cancelado -> `OperationCanceledException` (nada aplicado).
    public Task<ResultadoDoOcrEmPdf> AplicarOcrAsync(byte[] pdf, IProgress<OcrProgress>? progresso = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            int[] alvos = PaginasSemTexto(pdf);
            if (alvos.Length == 0) return new ResultadoDoOcrEmPdf(pdf, 0, 0, 0);
            var r = Reconhecer(pdf, alvos, progresso, ct);
            ct.ThrowIfCancellationRequested();
            if (r.Camadas.Count == 0) return new ResultadoDoOcrEmPdf(pdf, alvos.Length, 0, r.Falhas);
            byte[] depois = AplicarCamadas(pdf, r.Camadas);
            return new ResultadoDoOcrEmPdf(depois, alvos.Length, r.Camadas.Count, r.Falhas);
        }, ct);
    }

    private IOcrEngine Motor()
    {
        if (_motorEmprestado is not null) return _motorEmprestado();
        lock (_trava) return _motorProprio ??= _criarMotorProprio();
    }

    public void Dispose()
    {
        IOcrEngine? m;
        lock (_trava) { m = _motorProprio; _motorProprio = null; }
        (m as IDisposable)?.Dispose();
    }
}
