using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;
using OpenCvSharp;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// Teste real (T7): com a câmera longe o texto ficou pequeno demais para o OCR decidir a orientação e as páginas saíram
/// de ponta-cabeça/deitadas — um suporte fixo precisa de um giro FIXO. "Girar a página" da Digitalização rápida:
/// Automático (pelo texto, só com OCR) ou um giro fixo aplicado como o giro do usuário (a página sai em pé no PDF e a
/// orientação automática é pulada, como uma página girada à mão no diálogo). Convenção: a mesma do Girar do diálogo —
/// positivo = horário.
public sealed class GiroDaDigitalizacaoRapidaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-giro-{Guid.NewGuid():N}");

    public GiroDaDigitalizacaoRapidaTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Theory]
    [InlineData(GiroDaPagina.Automatico, 0, true)]
    [InlineData(GiroDaPagina.NaoGirar, 0, false)]
    [InlineData(GiroDaPagina.Direita, 90, false)]
    [InlineData(GiroDaPagina.MeiaVolta, 180, false)]
    [InlineData(GiroDaPagina.Esquerda, 270, false)]
    public void ParaMontar_GiroFixoViraOGiroDoUsuario_EPulaAOrientacaoAutomatica(GiroDaPagina giro, int graus, bool automatica)
    {
        var cfg = ConfigRapida.Padrao with { Giro = giro, Modo = ModoDeCor.Colorido, Papel = PapelEscolhido.Carta };
        var captura = CameraRoteirizada.QuadroBgra(40, 30);
        var p = cfg.ParaMontar(captura);
        Assert.Same(captura, p.Captura);
        Assert.Equal(graus, p.Opcoes.Rotacao);
        Assert.Equal(automatica, p.OrientacaoAutomatica);
        Assert.Equal(ModoDeCor.Colorido, p.Opcoes.Modo);
        Assert.Equal(PapelDaFolha.Carta, p.Opcoes.PapelPreferido);
        Assert.Null(p.Opcoes.CantosManuais);
    }

    [Fact]
    public void Padrao_EAutomatico_EGravaNulo()
    {
        Assert.Equal(GiroDaPagina.Automatico, ConfigRapida.Padrao.Giro);
        Assert.Null(ConfigRapida.Padrao.ParaOpcoes().Giro);
        Assert.Equal("Direita", (ConfigRapida.Padrao with { Giro = GiroDaPagina.Direita }).ParaOpcoes().Giro);
    }

    [Theory]
    [InlineData(null, GiroDaPagina.Automatico)]
    [InlineData("", GiroDaPagina.Automatico)]
    [InlineData("Diagonal", GiroDaPagina.Automatico)]
    [InlineData("2", GiroDaPagina.Automatico)]     // número não vale (Enum.TryParse aceitaria)
    [InlineData("MeiaVolta", GiroDaPagina.MeiaVolta)]
    [InlineData("esquerda", GiroDaPagina.Esquerda)]
    public void De_ValorDesconhecido_CaiNoAutomatico(string? texto, GiroDaPagina esperado) =>
        Assert.Equal(esperado, ConfigRapida.De(new OpcoesDigitalizacaoRapida(Giro: texto)).Giro);

    [Fact]
    public void IdaEVolta_PeloAppConfig()
    {
        var c = ConfigRapida.Padrao with { Giro = GiroDaPagina.Esquerda, Pasta = @"D:\Scans" };
        new AppConfig(_dir).DigitalizacaoRapida = c.ParaOpcoes();
        Assert.Equal(c, ConfigRapida.De(new AppConfig(_dir).DigitalizacaoRapida));
    }

    // ---------------------------------------------------------------- a IMAGEM sai girada (não só o valor guardado)

    /// Retrato 300×400 branco com um bloco preto no canto SUPERIOR ESQUERDO (imagem assimétrica: dá para saber o giro).
    private static Mat Assimetrica()
    {
        var img = new Mat(400, 300, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(img, new Rect(0, 0, 60, 60), Scalar.Black, -1);
        return img;
    }

    /// Onde o bloco preto foi parar, pela página CODIFICADA (o que vai para o PDF).
    private static (int Largura, int Altura, string Canto) Decodificar(PaginaCodificada p)
    {
        var dec = BitmapDecoder.Create(new MemoryStream(p.Imagem), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var g = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Gray8, null, 0);
        int w = g.PixelWidth, h = g.PixelHeight;
        var px = new byte[w * h];
        g.CopyPixels(px, w, 0);
        byte Em(int x, int y) => px[y * w + x];
        var escuros = new List<string>();
        if (Em(15, 15) < 80) escuros.Add("TL");
        if (Em(w - 16, 15) < 80) escuros.Add("TR");
        if (Em(w - 16, h - 16) < 80) escuros.Add("BR");
        if (Em(15, h - 16) < 80) escuros.Add("BL");
        return (w, h, string.Join(",", escuros));
    }

    [Theory]
    [InlineData(GiroDaPagina.Automatico, 300, 400, "TL")]
    [InlineData(GiroDaPagina.NaoGirar, 300, 400, "TL")]
    [InlineData(GiroDaPagina.Direita, 400, 300, "TR")]   // horário: o canto superior esquerdo vai para o superior direito
    [InlineData(GiroDaPagina.MeiaVolta, 300, 400, "BR")]
    [InlineData(GiroDaPagina.Esquerda, 400, 300, "BL")]
    public void Camera_ImagemDaPaginaSaiGirada(GiroDaPagina giro, int w, int h, string canto)
    {
        using var img = Assimetrica();
        var cfg = ConfigRapida.Padrao with { Giro = giro };
        var r = Decodificar(MontadorDePdfDigitalizado.Preparar(cfg.ParaMontar(FolhaSintetica.ComoCaptura(img))));
        Assert.Equal((w, h, canto), r);
    }

    [Theory]
    [InlineData(GiroDaPagina.NaoGirar, 300, 400, "TL")]
    [InlineData(GiroDaPagina.Direita, 400, 300, "TR")]
    [InlineData(GiroDaPagina.MeiaVolta, 300, 400, "BR")]
    [InlineData(GiroDaPagina.Esquerda, 400, 300, "BL")]
    public void Scanner_ImagemDaPaginaSaiGirada(GiroDaPagina giro, int w, int h, string canto)
    {
        using var img = Assimetrica();
        var png = img.ImEncode(".png");
        var captura = new PaginaCapturada(png, FormatoDaImagem.Png, 200, 200, 300, 400, TipoDeFonte.Scanner);
        var cfg = ConfigRapida.Padrao with { Giro = giro };
        Assert.Equal((w, h, canto), Decodificar(MontadorDePdfDigitalizado.Preparar(cfg.ParaMontar(captura))));
    }

    // Mesma convenção do Girar do diálogo (PaginaDigitalizada.Girar90: +90 = horário, a mesma Rotacao das OpcoesDaFolha).
    [Fact]
    public void MesmaConvencaoDoGirarDoDialogo()
    {
        using var img = Assimetrica();
        var captura = FolhaSintetica.ComoCaptura(img);
        var doDialogo = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(captura, new OpcoesDaFolha(Rotacao: 90), false));
        var daRapida = MontadorDePdfDigitalizado.Preparar((ConfigRapida.Padrao with { Giro = GiroDaPagina.Direita }).ParaMontar(captura));
        Assert.Equal(Decodificar(doDialogo), Decodificar(daRapida));
    }

    /// Com OCR + giro fixo, a montagem recebe o orientador mas a página NÃO passa por ele (o usuário já escolheu).
    [Fact]
    public void GiroFixo_ComOrientador_NaoPerguntaAoOrientador()
    {
        using var img = Assimetrica();
        var orientador = new OrientadorQueConta(180);
        var cfg = ConfigRapida.Padrao with { Giro = GiroDaPagina.Direita };
        var r = Decodificar(MontadorDePdfDigitalizado.Preparar(cfg.ParaMontar(FolhaSintetica.ComoCaptura(img)), orientador, default));
        Assert.Equal(0, orientador.Chamadas);
        Assert.Equal("TR", r.Canto);

        var auto = ConfigRapida.Padrao with { Giro = GiroDaPagina.Automatico };
        var r2 = Decodificar(MontadorDePdfDigitalizado.Preparar(auto.ParaMontar(FolhaSintetica.ComoCaptura(img)), orientador, default));
        Assert.Equal(1, orientador.Chamadas);
        Assert.Equal("BR", r2.Canto); // o orientador pediu 180°
    }

    private sealed class OrientadorQueConta(int giro) : IOrientadorDePagina
    {
        public int Chamadas;
        public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct) { Chamadas++; return giro; }
    }
}
