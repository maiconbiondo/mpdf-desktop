using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

public class CatalogoDeFontesTests
{
    private static readonly DispositivoDeDigitalizacao Cam = new("cam-1", "Câmera de documentos", TipoDeFonte.Camera);
    private static readonly DispositivoDeDigitalizacao Scn = new("scn-1", "Brother DCP-T420W", TipoDeFonte.Scanner);

    [Fact]
    public async Task ZeroAparelhos_ListaVazia_SemExcecao()
    {
        var c = new CatalogoDeFontes([new FakeProvedor(TipoDeFonte.Camera), new FakeProvedor(TipoDeFonte.Scanner)]);
        Assert.Empty(await c.ListarAsync());
    }

    [Fact]
    public async Task SemProvedores_ListaVazia() =>
        Assert.Empty(await new CatalogoDeFontes([]).ListarAsync());

    [Fact]
    public async Task JuntaCamerasEScanners_NaOrdemDosProvedores()
    {
        var c = new CatalogoDeFontes([new FakeProvedor(TipoDeFonte.Camera, Cam), new FakeProvedor(TipoDeFonte.Scanner, Scn)]);
        Assert.Equal([Cam, Scn], await c.ListarAsync());
    }

    [Fact]
    public async Task ProvedorQueFalha_NaoDerrubaOsOutros_ERegistra()
    {
        var registradas = new List<Exception>();
        var falho = new FakeProvedor(TipoDeFonte.Scanner) { FalhaAoListar = new COMException("wia morreu", unchecked((int)0x80004005)) };
        var c = new CatalogoDeFontes([new FakeProvedor(TipoDeFonte.Camera, Cam), falho]) { RegistrarFalha = registradas.Add };
        Assert.Equal([Cam], await c.ListarAsync());
        Assert.Single(registradas);
    }

    [Fact]
    public async Task ListarCancelado_LancaCancelamento()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var c = new CatalogoDeFontes([new FakeProvedor(TipoDeFonte.Camera, Cam)]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.ListarAsync(cts.Token));
    }

    [Fact]
    public async Task Abrir_UsaOProvedorDoTipo()
    {
        var pc = new FakeProvedor(TipoDeFonte.Camera, Cam);
        var ps = new FakeProvedor(TipoDeFonte.Scanner, Scn);
        var c = new CatalogoDeFontes([pc, ps]);
        await using var fonte = await c.AbrirAsync(Scn);
        Assert.IsAssignableFrom<IScannerDeDocumentos>(fonte);
        Assert.Empty(pc.Abertas);
        Assert.Single(ps.Abertas);
    }

    [Fact]
    public async Task Abrir_SemProvedorDoTipo_AparelhoAusente()
    {
        var c = new CatalogoDeFontes([new FakeProvedor(TipoDeFonte.Camera, Cam)]);
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => c.AbrirAsync(Scn));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AparelhoAusente, ex.Tipo);
    }

    [Fact]
    public async Task Abrir_FalhaCrua_ViraPtBr()
    {
        var p = new FakeProvedor(TipoDeFonte.Camera, Cam) { FalhaAoAbrir = new UnauthorizedAccessException("Access is denied.") };
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => new CatalogoDeFontes([p]).AbrirAsync(Cam));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AcessoNegado, ex.Tipo);
        Assert.Contains("Privacidade", ex.Message);
    }

    [Fact]
    public async Task Abrir_HresultDeCancelamento_ViraOperationCanceled()
    {
        var p = new FakeProvedor(TipoDeFonte.Scanner, Scn) { FalhaAoAbrir = new COMException("abort", unchecked((int)0x80004004)) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CatalogoDeFontes([p]).AbrirAsync(Scn));
    }

    [Fact]
    public async Task CanceladoDepoisDeAbrir_LiberaOAparelho()
    {
        using var cts = new CancellationTokenSource();
        var p = new FakeProvedor(TipoDeFonte.Camera, Cam) { AntesDeDevolver = cts.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CatalogoDeFontes([p]).AbrirAsync(Cam, cts.Token));
        Assert.True(((FakeFonte)Assert.Single(p.Abertas)).Liberada);
    }
}

public class CapturaNoModoMaximoTests
{
    private static readonly ModoDeVideo Previa = new(1920, 1080, 30, "MJPG");
    private static readonly ModoDeVideo Maximo = new(2304, 1536, 2, "YUY2");
    private static readonly TimeSpan Prazo = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task TrocaParaOMaximo_DescartaOPrimeiroQuadro_EVoltaAPrevia()
    {
        var s = new FakeStreamDeCamera(Previa);
        var etapas = new List<EtapaDaCaptura>();
        var q = await CapturaNoModoMaximo.ExecutarAsync(s, Maximo, Prazo, new ProgressoSincrono(p => etapas.Add(p.Etapa)), _ => { }, CancellationToken.None);
        Assert.Equal((2304, 1536), (q.Largura, q.Altura));
        Assert.Equal(1, s.DescarteRecebido);
        Assert.Equal(["modo 2304x1536", "quadro (descartar 1)", "modo 1920x1080"], s.Eventos);
        Assert.Equal(Previa, s.ModoAtual);
        Assert.Contains(EtapaDaCaptura.TrocandoModo, etapas);
    }

    [Fact]
    public async Task JaNoMaximo_NaoTroca_NaoDescarta()
    {
        var s = new FakeStreamDeCamera(Maximo);
        await CapturaNoModoMaximo.ExecutarAsync(s, Maximo, Prazo, null, _ => { }, CancellationToken.None);
        Assert.Equal(["quadro (descartar 0)"], s.Eventos);
    }

    [Fact]
    public async Task QuadroNuncaChega_TempoEsgotado_EVoltaAPrevia()
    {
        var s = new FakeStreamDeCamera(Previa) { QuadroNuncaChega = true };
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() =>
            CapturaNoModoMaximo.ExecutarAsync(s, Maximo, TimeSpan.FromMilliseconds(80), null, _ => { }, CancellationToken.None));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.TempoEsgotado, ex.Tipo);
        Assert.Equal(Previa, s.ModoAtual);
    }

    [Fact]
    public async Task Cancelado_SemErro_EVoltaAPrevia()
    {
        var s = new FakeStreamDeCamera(Previa) { QuadroNuncaChega = true };
        using var cts = new CancellationTokenSource(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CapturaNoModoMaximo.ExecutarAsync(s, Maximo, TimeSpan.FromSeconds(30), null, _ => { }, cts.Token));
        Assert.Equal(Previa, s.ModoAtual);
    }

    [Fact]
    public async Task FalhaAoTrocar_Propaga_ETentaVoltar()
    {
        var s = new FakeStreamDeCamera(Previa) { ModoQueFalha = Maximo, FalhaAoTrocarPara = new COMException("x", unchecked((int)0xC00D36B4)) };
        await Assert.ThrowsAsync<COMException>(() => CapturaNoModoMaximo.ExecutarAsync(s, Maximo, Prazo, null, _ => { }, CancellationToken.None));
        Assert.Equal("modo 1920x1080", s.Eventos[^1]);
    }

    [Fact]
    public async Task FalhaAoVoltar_FotoAindaSaiENotifica()
    {
        var s = new FakeStreamDeCamera(Previa) { ModoQueFalha = Previa, FalhaAoTrocarPara = new COMException("x", unchecked((int)0xC00DABE0)) };
        Exception? notificada = null;
        var q = await CapturaNoModoMaximo.ExecutarAsync(s, Maximo, Prazo, null, e => notificada = e, CancellationToken.None);
        Assert.Equal(2304, q.Largura);
        Assert.IsType<COMException>(notificada);
    }

    private sealed class ProgressoSincrono(Action<ProgressoDaCaptura> a) : IProgress<ProgressoDaCaptura>
    {
        public void Report(ProgressoDaCaptura value) => a(value);
    }
}

public class LiberacaoDeRecursosTests
{
    [Fact]
    public async Task LiberaNaOrdemInversa_UmaVezSo()
    {
        var ordem = new List<string>();
        var l = new LiberacaoDeRecursos(_ => { });
        l.Adicionar("captura", () => ordem.Add("captura"));
        l.Adicionar("leitor", () => { ordem.Add("leitor"); return Task.CompletedTask; });
        await l.LiberarAsync(TimeSpan.FromSeconds(1));
        await l.LiberarAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(["leitor", "captura"], ordem);
        Assert.True(l.Liberado);
    }

    [Fact]
    public async Task PassoQueFalha_NaoImpedeOsOutros_ENaoLanca()
    {
        var ordem = new List<string>();
        var falhas = new List<Exception>();
        var l = new LiberacaoDeRecursos(falhas.Add);
        l.Adicionar("captura", () => ordem.Add("captura"));
        l.Adicionar("leitor", () => throw new COMException("x"));
        await l.LiberarAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(["captura"], ordem);
        Assert.Single(falhas);
    }

    [Fact]
    public async Task PassoQueTrava_TemPrazo_EOsOutrosSeguem()
    {
        var ordem = new List<string>();
        var l = new LiberacaoDeRecursos(_ => { });
        l.Adicionar("captura", () => ordem.Add("captura"));
        l.Adicionar("leitor.Stop", () => new TaskCompletionSource().Task); // StopAsync que nunca volta
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await l.LiberarAsync(TimeSpan.FromMilliseconds(80));
        Assert.Equal(["captura"], ordem);
        Assert.True(sw.ElapsedMilliseconds < 5000);
    }

    [Fact]
    public async Task AdicionarDepoisDeLiberado_LiberaNaHora()
    {
        int liberou = 0;
        var l = new LiberacaoDeRecursos(_ => { });
        await l.LiberarAsync(TimeSpan.FromSeconds(1));
        l.Adicionar("tardio", () => liberou++);
        Assert.Equal(1, liberou);
    }
}

public class PintorDePreviaTests
{
    private static void RunOnSta(Action a)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { a(); } catch (Exception e) { erro = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (erro != null) throw new Exception("falha na thread STA", erro);
    }

    private static byte[] Quadro(int w, int h, byte valor) => Enumerable.Repeat(valor, w * h * 4).ToArray();

    [Fact]
    public void UiAindaPintando_DescartaQuadro_DepoisPintaOUltimoAceito()
    {
        RunOnSta(() =>
        {
            var fila = new Queue<Action>();
            var p = new PintorDePrevia(fila.Enqueue);
            p.Receber(Quadro(4, 2, 10), 4, 2);
            p.Receber(Quadro(4, 2, 20), 4, 2); // UI ocupada -> descartado
            Assert.Equal(1, p.Descartados);
            Assert.Single(fila);
            fila.Dequeue()();
            Assert.Equal(1, p.Pintados);
            var px = new byte[4 * 2 * 4];
            p.Bitmap!.CopyPixels(px, 16, 0);
            Assert.All(px, b => Assert.Equal(10, b));
            p.Receber(Quadro(4, 2, 30), 4, 2); // liberou -> aceita de novo
            Assert.Single(fila);
        });
    }

    [Fact]
    public void BufferDoChamadorPodeMudarDepois_PintorCopiou()
    {
        RunOnSta(() =>
        {
            var fila = new Queue<Action>();
            var p = new PintorDePrevia(fila.Enqueue);
            var buf = Quadro(2, 2, 50);
            p.Receber(buf, 2, 2);
            Array.Fill(buf, (byte)99); // câmera reaproveita o buffer
            fila.Dequeue()();
            var px = new byte[16];
            p.Bitmap!.CopyPixels(px, 8, 0);
            Assert.All(px, b => Assert.Equal(50, b));
        });
    }

    [Fact]
    public void MudancaDeTamanho_TrocaOBitmap_EAvisa()
    {
        RunOnSta(() =>
        {
            int trocas = 0;
            var p = new PintorDePrevia(a => a());
            p.BitmapTrocado += (_, _) => trocas++;
            p.Receber(Quadro(4, 2, 1), 4, 2);
            WriteableBitmap primeiro = p.Bitmap!;
            p.Receber(Quadro(4, 2, 1), 4, 2);
            Assert.Same(primeiro, p.Bitmap);
            p.Receber(Quadro(6, 4, 1), 6, 4);
            Assert.NotSame(primeiro, p.Bitmap);
            Assert.Equal((6, 4), (p.Bitmap!.PixelWidth, p.Bitmap.PixelHeight));
            Assert.Equal(2, trocas);
        });
    }

    [Fact]
    public void QuadroCurto_Ignorado_NaoTrava()
    {
        RunOnSta(() =>
        {
            var p = new PintorDePrevia(a => a());
            p.Receber(new byte[3], 4, 2);
            Assert.Null(p.Bitmap);
            p.Receber(Quadro(4, 2, 1), 4, 2);
            Assert.NotNull(p.Bitmap);
        });
    }
}
