using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

public sealed class DigitalizacaoEmPastaTemporariaTests : IDisposable
{
    private readonly string _raiz = Path.Combine(Path.GetTempPath(), "mPdfTests-scan-" + Guid.NewGuid().ToString("N"));

    public DigitalizacaoEmPastaTemporariaTests() => Directory.CreateDirectory(_raiz);

    public void Dispose()
    {
        try { Directory.Delete(_raiz, recursive: true); } catch { /* best effort */ }
    }

    private string[] PastasRestantes() => Directory.GetDirectories(_raiz);

    internal static byte[] Png(int w, int h, double dpi)
    {
        var px = new byte[w * h];
        var src = BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Gray8, null, px, w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static byte[] Bmp(int w, int h)
    {
        var px = new byte[w * h * 3];
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, px, w * 3);
        var enc = new BmpBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// Motor roteirizado: grava os arquivos na pasta que recebeu e então devolve ou falha.
    private sealed class FakeMotor : IMotorDeScanner
    {
        public List<byte[]> Arquivos { get; } = [];
        public Exception? FalhaDepoisDeGravar { get; set; }
        public bool EsperaCancelamento { get; set; }
        public bool SegurarPrimeiroArquivoAberto { get; set; }
        public FileStream? Segurado;
        public string? PastaRecebida;

        public async Task<IReadOnlyList<string>> DigitalizarParaPastaAsync(string pasta, IProgress<uint>? paginas, CancellationToken ct)
        {
            PastaRecebida = pasta;
            Assert.True(Directory.Exists(pasta));
            var caminhos = new List<string>();
            for (int i = 0; i < Arquivos.Count; i++)
            {
                string c = Path.Combine(pasta, $"Digitalização ({i + 1}).png");
                await File.WriteAllBytesAsync(c, Arquivos[i], CancellationToken.None);
                caminhos.Add(c);
                paginas?.Report((uint)(i + 1));
            }
            if (SegurarPrimeiroArquivoAberto) Segurado = new FileStream(caminhos[0], FileMode.Open, FileAccess.Read, FileShare.None);
            if (EsperaCancelamento) await Task.Delay(Timeout.Infinite, ct);
            if (FalhaDepoisDeGravar is { } f) throw f;
            return caminhos;
        }
    }

    private Task<IReadOnlyList<PaginaCapturada>> Executar(FakeMotor m, double dpiReal = 300, bool alimentador = false,
        IProgress<ProgressoDaCaptura>? p = null, CancellationToken ct = default, Action<Exception>? registrar = null) =>
        DigitalizacaoEmPastaTemporaria.ExecutarAsync(m, _raiz, dpiReal, dpiReal, alimentador, p, ct, registrar ?? (_ => { }));

    [Fact]
    public async Task Sucesso_LeBytesDpiEDimensoes_NaOrdem_EApagaAPasta()
    {
        var m = new FakeMotor();
        m.Arquivos.Add(Png(30, 40, 300));
        m.Arquivos.Add(Png(50, 60, 300));
        var paginas = await Executar(m);
        Assert.Equal(2, paginas.Count);
        Assert.Equal((30, 40), (paginas[0].LarguraPx, paginas[0].AlturaPx));
        Assert.Equal((50, 60), (paginas[1].LarguraPx, paginas[1].AlturaPx));
        Assert.All(paginas, p =>
        {
            Assert.Equal(FormatoDaImagem.Png, p.Formato);
            Assert.Equal(300, p.DpiX, 1);
            Assert.Equal(300, p.DpiY, 1);
            Assert.Equal(TipoDeFonte.Scanner, p.Fonte);
        });
        Assert.Equal(m.Arquivos[0], paginas[0].Imagem);
        Assert.StartsWith(Path.Combine(_raiz, "scan-"), m.PastaRecebida);
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task CadaDigitalizacao_PastaPropria()
    {
        var a = new FakeMotor(); a.Arquivos.Add(Png(2, 2, 200));
        var b = new FakeMotor(); b.Arquivos.Add(Png(2, 2, 200));
        await Executar(a);
        await Executar(b);
        Assert.NotEqual(a.PastaRecebida, b.PastaRecebida);
    }

    [Fact]
    public async Task ArquivoSemDpi_UsaAResolucaoRealDoAparelho()
    {
        var m = new FakeMotor();
        m.Arquivos.Add(Bmp(8, 8)); // BMP sem densidade -> WIC devolve 96
        var p = Assert.Single(await Executar(m, dpiReal: 200));
        Assert.Equal(FormatoDaImagem.Bmp, p.Formato);
        Assert.Equal(200, p.DpiX, 1);
    }

    [Fact]
    public async Task FalhaDoAparelho_ViraPtBr_EApagaAPasta()
    {
        var m = new FakeMotor { FalhaDepoisDeGravar = new COMException("Paper jam", unchecked((int)0x80210002)) };
        m.Arquivos.Add(Png(2, 2, 200));
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => Executar(m));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.PapelAtolado, ex.Tipo);
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task Cancelado_SemErro_EApagaAPasta()
    {
        var m = new FakeMotor { EsperaCancelamento = true };
        m.Arquivos.Add(Png(2, 2, 200));
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executar(m, ct: cts.Token));
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task HresultDeCancelamento_ViraOperationCanceled_EApagaAPasta()
    {
        var m = new FakeMotor { FalhaDepoisDeGravar = new COMException("Operation aborted", unchecked((int)0x80004004)) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Executar(m));
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task AlimentadorAcabouNoMeio_DevolveAsFolhasJaLidas()
    {
        var m = new FakeMotor { FalhaDepoisDeGravar = new COMException("Paper empty", unchecked((int)0x80210003)) };
        m.Arquivos.Add(Png(2, 2, 200));
        m.Arquivos.Add(Png(3, 3, 200));
        var paginas = await Executar(m, alimentador: true);
        Assert.Equal(2, paginas.Count);
        Assert.Equal(2, paginas[0].LarguraPx);
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task AlimentadorVazioDesdeOInicio_AvisaPtBr()
    {
        var m = new FakeMotor { FalhaDepoisDeGravar = new COMException("Paper empty", unchecked((int)0x80210003)) };
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => Executar(m, alimentador: true));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AlimentadorVazio, ex.Tipo);
    }

    [Fact]
    public async Task AlimentadorSemNenhumaFolha_SemExcecaoDoAparelho_AvisaVazio()
    {
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => Executar(new FakeMotor(), alimentador: true));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AlimentadorVazio, ex.Tipo);
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task ArquivoIlegivel_FormatoNaoSuportado_EApagaAPasta()
    {
        var m = new FakeMotor();
        m.Arquivos.Add([1, 2, 3, 4, 5]);
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() => Executar(m));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, ex.Tipo);
        Assert.Empty(PastasRestantes());
    }

    [Fact]
    public async Task PastaPresa_LimpezaNuncaLanca_ERegistra()
    {
        var m = new FakeMotor { SegurarPrimeiroArquivoAberto = true };
        m.Arquivos.Add(Png(2, 2, 200));
        var registradas = new List<Exception>();
        try
        {
            // Arquivo preso (FileShare.None) impede tanto a leitura quanto a limpeza: a leitura falha em pt-BR,
            // a limpeza não pode lançar por cima.
            await Assert.ThrowsAsync<DigitalizacaoException>(() => Executar(m, registrar: registradas.Add));
            Assert.NotEmpty(registradas);
        }
        finally
        {
            m.Segurado?.Dispose();
        }
    }

    [Fact]
    public async Task Progresso_InformaPaginas()
    {
        var m = new FakeMotor();
        m.Arquivos.Add(Png(2, 2, 200));
        m.Arquivos.Add(Png(2, 2, 200));
        var vistos = new List<ProgressoDaCaptura>();
        await Executar(m, p: new Sincrono(vistos.Add));
        Assert.Contains(new ProgressoDaCaptura(EtapaDaCaptura.Digitalizando, 2), vistos);
        Assert.Equal(EtapaDaCaptura.Concluida, vistos[^1].Etapa);
    }

    [Theory]
    [InlineData(300, 300, 300)]  // arquivo correto
    [InlineData(96, 200, 200)]   // WIC sem densidade -> 96: usa a real
    [InlineData(0, 200, 200)]    // ausente
    [InlineData(96, 96, 96)]     // 96 de verdade
    [InlineData(150, 0, 150)]    // real desconhecida
    [InlineData(0, 0, 0)]        // nada conhecido
    public void DpiEfetivo(double arquivo, double real, double esperado) =>
        Assert.Equal(esperado, DigitalizacaoEmPastaTemporaria.DpiEfetivo(arquivo, real));

    private sealed class Sincrono(Action<ProgressoDaCaptura> a) : IProgress<ProgressoDaCaptura>
    {
        public void Report(ProgressoDaCaptura value) => a(value);
    }
}
