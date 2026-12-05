using System.IO;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Tests.Digitalizacao;
using mPdf.Editing;
using mPdf.Ocr;
using mPdf.Rendering;
using OpenCvSharp;

namespace mPdf.App.Tests;

/// Digitalizar (Tarefa 3): núcleo do OCR extraído do `DocumentViewModel` para um serviço sem VM (PDF -> PDF), usado
/// pelo modo rápido antes de existir aba. Fakes de OcrCommandTests (rasterizador/motor) + editor REAL.
public class ServicoDeOcrTests
{
    private static readonly IPdfEditor Editor = PdfEditorFactory.Create();

    /// PDF de imagem pura (1 página por item de `paginas`, sem camada de texto).
    private static byte[] PdfDeImagem(int paginas = 1)
    {
        using var m = new Mat(300, 400, MatType.CV_8UC3, Scalar.White);
        Cv2.PutText(m, "TESTE", new Point(40, 160), HersheyFonts.HersheySimplex, 2, Scalar.Black, 4);
        byte[] png = m.ToBytes(".png");
        return Editor.ImagesToPdf(Enumerable.Repeat(png, paginas));
    }

    private static bool TemTexto(byte[] pdf, int pagina = 0)
    {
        using var r = new OcrPageRasterizer(pdf);
        return r.PaginaTemTexto(pagina);
    }

    [Fact]
    public async Task AplicarOcr_PaginaSemTexto_GanhaCamadaDeTexto()
    {
        byte[] pdf = PdfDeImagem();
        Assert.False(TemTexto(pdf));
        var motor = new FakeOcrEngine();
        var servico = new ServicoDeOcr(Editor, () => motor, _ => new FakeOcrRasterizer([false]));
        var r = await servico.AplicarOcrAsync(pdf);
        Assert.Equal(1, r.PaginasAnalisadas);
        Assert.Equal(1, r.PaginasReconhecidas);
        Assert.Equal(0, r.Falhas);
        Assert.True(TemTexto(r.Pdf));
        Assert.Equal(1, motor.RecognizeCallCount);
    }

    [Fact]
    public async Task AplicarOcr_TudoComTexto_DevolveOsMesmosBytes_SemChamarOMotor()
    {
        byte[] pdf = PdfDeImagem();
        var motor = new FakeOcrEngine();
        var servico = new ServicoDeOcr(Editor, () => motor, _ => new FakeOcrRasterizer([true]));
        var r = await servico.AplicarOcrAsync(pdf);
        Assert.Same(pdf, r.Pdf);
        Assert.Equal(0, r.PaginasAnalisadas);
        Assert.Equal(0, motor.RecognizeCallCount);
    }

    [Fact]
    public async Task AplicarOcr_ReportaProgresso_NDeM()
    {
        var reports = new List<OcrProgress>();
        var servico = new ServicoDeOcr(Editor, () => new FakeOcrEngine(), _ => new FakeOcrRasterizer([false, true, false]));
        await servico.AplicarOcrAsync(PdfDeImagem(3), new Sincrono(reports.Add));
        Assert.Equal([new OcrProgress(1, 2), new OcrProgress(2, 2)], reports);
    }

    [Fact]
    public async Task AplicarOcr_FalhaNumaPagina_SegueEConta()
    {
        var servico = new ServicoDeOcr(Editor, () => new FakeOcrEngine(throwOnCall: [1]), _ => new FakeOcrRasterizer([false, false]));
        var r = await servico.AplicarOcrAsync(PdfDeImagem(2));
        Assert.Equal(2, r.PaginasAnalisadas);
        Assert.Equal(1, r.PaginasReconhecidas);
        Assert.Equal(1, r.Falhas);
        Assert.False(TemTexto(r.Pdf, 0));
        Assert.True(TemTexto(r.Pdf, 1));
    }

    [Fact]
    public async Task AplicarOcr_NadaReconhecido_DevolveOOriginal()
    {
        byte[] pdf = PdfDeImagem();
        var vazio = new OcrEngineResult([], "");
        var servico = new ServicoDeOcr(Editor, () => new FakeOcrEngine(vazio), _ => new FakeOcrRasterizer([false]));
        var r = await servico.AplicarOcrAsync(pdf);
        Assert.Same(pdf, r.Pdf);
        Assert.Equal(0, r.PaginasReconhecidas);
    }

    [Fact]
    public async Task AplicarOcr_Cancelado_LancaOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        var servico = new ServicoDeOcr(Editor, () => new FakeOcrEngine(), _ => new FakeOcrRasterizer([false, false, false]));
        var progresso = new Sincrono(p => { if (p.PaginaAtual == 2) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => servico.AplicarOcrAsync(PdfDeImagem(3), progresso, cts.Token));
    }

    [Fact]
    public void Reconhecer_Cancelado_ParaSemLancar_ComoOVmEspera()
    {
        // O VM decide pelo token depois (descarta as camadas parciais) — o laço só para.
        using var cts = new CancellationTokenSource();
        var motor = new FakeOcrEngine();
        var servico = new ServicoDeOcr(Editor, () => motor, _ => new FakeOcrRasterizer([false, false, false]));
        var r = servico.Reconhecer([], [0, 1, 2], new Sincrono(p => { if (p.PaginaAtual == 2) cts.Cancel(); }), cts.Token);
        Assert.Equal(2, motor.RecognizeCallCount);
        Assert.Equal(2, r.Camadas.Count);
    }

    [Fact]
    public void Rasterizadores_SaoLiberados()
    {
        var criados = new List<FakeOcrRasterizer>();
        var servico = new ServicoDeOcr(Editor, () => new FakeOcrEngine(), _ => { var f = new FakeOcrRasterizer([false]); criados.Add(f); return f; });
        servico.PaginasSemTexto([]);
        servico.Reconhecer([], [0], null, CancellationToken.None);
        Assert.Equal(2, criados.Count);
        Assert.All(criados, f => Assert.True(f.Disposed));
    }

    [Fact]
    public async Task MotorProprio_CriadoSoNoPrimeiroUso_ELiberadoNoDispose()
    {
        int criacoes = 0;
        var motor = new MotorDescartavel();
        var servico = new ServicoDeOcr(Editor, motorProprio: () => { criacoes++; return motor; }, rasterizador: _ => new FakeOcrRasterizer([true]));
        await servico.AplicarOcrAsync(PdfDeImagem()); // nada a reconhecer: o motor nem é criado
        Assert.Equal(0, criacoes);
        servico.Reconhecer([], [0], null, CancellationToken.None);
        servico.Reconhecer([], [0], null, CancellationToken.None);
        Assert.Equal(1, criacoes);
        servico.Dispose();
        Assert.True(motor.Liberado);
    }

    [Fact]
    public async Task PontaAPonta_FolhaDaCamera_MontadaEReconhecida_FicaPesquisavel()
    {
        // Modo rápido sem aba: foto sintética -> ProcessadorDeFolha -> Montador -> ServicoDeOcr (Tesseract REAL).
        using var pagina = new Mat(1754, 1240, MatType.CV_8UC3, Scalar.White);
        Cv2.PutText(pagina, "DIGITALIZAR", new Point(120, 400), HersheyFonts.HersheySimplex, 4, Scalar.Black, 10);
        Cv2.PutText(pagina, "DOCUMENTO", new Point(120, 700), HersheyFonts.HersheySimplex, 4, Scalar.Black, 10);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 3000, 2250, graus: 4, keystone: 0.03);
        PaginaCapturada cap;
        using (foto) cap = FolhaSintetica.ComoCaptura(foto);
        var montado = new MontadorDePdfDigitalizado(Editor).Montar([new PaginaParaMontar(cap, new OpcoesDaFolha(ModoDeCor.TonsDeCinza))]);

        using var servico = new ServicoDeOcr(Editor);
        var r = await servico.AplicarOcrAsync(montado.Pdf);

        Assert.Equal(1, r.PaginasReconhecidas);
        using var renderer = new PdfDocumentRenderer(r.Pdf);
        Assert.NotEmpty(PdfTextSearch.FindAll(renderer, "DIGITALIZAR", CancellationToken.None));
    }

    private sealed class Sincrono(Action<OcrProgress> a) : IProgress<OcrProgress> { public void Report(OcrProgress value) => a(value); }

    private sealed class MotorDescartavel : IOcrEngine, IDisposable
    {
        public bool Liberado { get; private set; }
        public OcrEngineResult Recognize(ReadOnlySpan<byte> bgra, int widthPx, int heightPx, string languages) =>
            new([new OcrWord("X", 1, 1, 5, 5, 90f)], "X");
        public void Dispose() => Liberado = true;
    }
}
