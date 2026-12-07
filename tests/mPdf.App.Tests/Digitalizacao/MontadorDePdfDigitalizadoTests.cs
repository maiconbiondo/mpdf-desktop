using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.Editing;
using mPdf.Rendering;
using OpenCvSharp;

namespace mPdf.App.Tests.Digitalizacao;

/// Digitalizar (Tarefa 3): páginas processadas -> JPEG/PNG com DPI -> `IPdfEditor.ImagesToPdf` (motor REAL; tamanho
/// da página conferido pelo PDFium). Imagens sintéticas.
public class MontadorDePdfDigitalizadoTests(Xunit.Abstractions.ITestOutputHelper saida)
{
    private static readonly IPdfEditor Motor = PdfEditorFactory.Create();

    private static PdfPageSize Tamanho(byte[] pdf, int pagina = 0)
    {
        using var r = new PdfDocumentRenderer(pdf);
        return r.GetPageSize(pagina);
    }

    private static int Paginas(byte[] pdf)
    {
        using var r = new PdfDocumentRenderer(pdf);
        return r.PageCount;
    }

    private static PaginaCapturada FotoA4(bool cor = false)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: cor);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    /// Página do scanner: PNG (ou BMP) colorido sintético com DPI real no arquivo.
    private static PaginaCapturada DoScanner(int w, int h, double dpi, FormatoDaImagem formato = FormatoDaImagem.Png)
    {
        int stride = w * 3;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 3;
                bool texto = (y / 8) % 4 == 0 && (x / 5) % 3 != 0;
                byte v = texto ? (byte)20 : (byte)245;
                px[i] = v; px[i + 1] = v; px[i + 2] = x < w / 4 && y < h / 4 ? (byte)220 : v; // canto avermelhado
            }
        var src = BitmapSource.Create(w, h, dpi, dpi, PixelFormats.Bgr24, null, px, stride);
        BitmapEncoder enc = formato == FormatoDaImagem.Bmp ? new BmpBitmapEncoder() : new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return new PaginaCapturada(ms.ToArray(), formato, dpi, dpi, w, h, TipoDeFonte.Scanner);
    }

    // ---- codificador ----------------------------------------------------------------------------------------------

    [Fact]
    public void PretoEBranco_ViraPng1Bit_ComODpiDaFolha()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(), new OpcoesDaFolha(ModoDeCor.PretoEBranco));
        var c = CodificadorDeDigitalizacao.Codificar(f);
        Assert.Equal(FormatoDaImagem.Png, c.Formato);
        Assert.Equal(1, c.Imagem[24]); // IHDR: profundidade de bits
        Assert.Equal(0, c.Imagem[25]); //       tipo de cor = cinza
        var dec = BitmapDecoder.Create(new MemoryStream(c.Imagem), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(f.Largura, dec.PixelWidth);
        Assert.Equal(f.Dpi, dec.DpiX, 0); // pHYs guarda px/metro inteiro: arredonda no 1º decimal
        Assert.Contains("P&B", c.Escolha);
    }

    [Fact]
    public void PretoEBranco_PreservaOsPixels()
    {
        // Empacotamento de bits conferido pixel a pixel (largura não múltipla de 8).
        var px = new byte[13 * 3];
        for (int i = 0; i < px.Length; i++) px[i] = (byte)(i % 3 == 0 ? 0 : 255);
        var f = new FolhaProcessada(px, FormatoDePixels.PretoEBranco, 13, 3, 200, PapelDaFolha.Livre, [], true, false, ModoDeCor.PretoEBranco, 0);
        var c = CodificadorDeDigitalizacao.Codificar(f);
        var dec = new FormatConvertedBitmap(BitmapDecoder.Create(new MemoryStream(c.Imagem), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Gray8, null, 0);
        var lido = new byte[13 * 3];
        dec.CopyPixels(lido, 13, 0);
        Assert.Equal(px, lido);
    }

    [Fact]
    public void Cinza_Escolhe_OMenorEntreJpegEPng_ERegistraAEscolha()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        var c = CodificadorDeDigitalizacao.Codificar(f);
        Assert.True(c.Formato is FormatoDaImagem.Jpeg or FormatoDaImagem.Png);
        Assert.NotNull(c.TamanhoDaAlternativa);
        Assert.True(c.Imagem.Length <= c.TamanhoDaAlternativa, $"escolheu {c.Imagem.Length} B, alternativa {c.TamanhoDaAlternativa} B");
        Assert.Contains("cinza", c.Escolha);
        var dec = BitmapDecoder.Create(new MemoryStream(c.Imagem), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(PixelFormats.Gray8, dec.Format); // 8 bits cinza, 1 canal
    }

    [Fact]
    public void Cinza_AreaLisa_FicaPng()
    {
        // Página quase toda branca com pouco texto: o PNG ganha do JPEG — a escolha é por tamanho, não fixa.
        var px = Enumerable.Repeat((byte)255, 600 * 800).ToArray();
        for (int x = 100; x < 500; x++) px[400 * 600 + x] = 0;
        var f = new FolhaProcessada(px, FormatoDePixels.Cinza8, 600, 800, 100, PapelDaFolha.Livre, [], true, false, ModoDeCor.TonsDeCinza, 0);
        var c = CodificadorDeDigitalizacao.Codificar(f);
        Assert.Equal(FormatoDaImagem.Png, c.Formato);
        Assert.Contains("PNG", c.Escolha);
    }

    [Fact]
    public void Colorido_ViraJpegQ90_DeTresCanais()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(cor: true), new OpcoesDaFolha(ModoDeCor.Colorido));
        var c = CodificadorDeDigitalizacao.Codificar(f);
        Assert.Equal(FormatoDaImagem.Jpeg, c.Formato);
        Assert.Equal(3, ComponentesDoJpeg(c.Imagem));
        Assert.Contains("q90", c.Escolha);
    }

    [Fact]
    public void Scanner_BmpColorido_ViraJpeg_NaoPng_ECaminhoDoAbrirBmpContinuaPng()
    {
        var p = DoScanner(400, 500, 300, FormatoDaImagem.Bmp);
        var c = CodificadorDeDigitalizacao.CodificarDoScanner(p, ModoDeCor.Colorido);
        Assert.Equal(FormatoDaImagem.Jpeg, c.Formato);
        Assert.Equal(300, c.Dpi);
        // A regra do "abrir imagens" (BMP colorido -> PNG sem perdas) fica intocada para arquivos abertos.
        using var aberta = ImageDecoding.Abrir(p.Imagem, ".bmp", null);
        byte[] pagina = aberta.Paginas().Single();
        Assert.Equal(0x89, pagina[0]); // PNG
    }

    [Theory]
    [InlineData(ModoDeCor.TonsDeCinza)]
    [InlineData(ModoDeCor.PretoEBranco)]
    public void Scanner_ConverteOModo_EMantemODpiReal(ModoDeCor modo)
    {
        var p = DoScanner(400, 500, 300);
        var c = CodificadorDeDigitalizacao.CodificarDoScanner(p, modo);
        var dec = BitmapDecoder.Create(new MemoryStream(c.Imagem), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(modo == ModoDeCor.PretoEBranco ? PixelFormats.BlackWhite : PixelFormats.Gray8, dec.Format);
        Assert.Equal(300, dec.DpiX, 0);
        Assert.Equal(400, dec.PixelWidth);
    }

    [Fact]
    public void Scanner_JaPretoEBranco_FicaPng1Bit()
    {
        var px = new byte[(64 / 8) * 40];
        for (int i = 0; i < px.Length; i++) px[i] = 0b1010_1010;
        var src = BitmapSource.Create(64, 40, 600, 600, PixelFormats.BlackWhite, null, px, 8);
        var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream(); enc.Save(ms);
        var p = new PaginaCapturada(ms.ToArray(), FormatoDaImagem.Png, 600, 600, 64, 40, TipoDeFonte.Scanner);
        var c = CodificadorDeDigitalizacao.CodificarDoScanner(p, ModoDeCor.PretoEBranco);
        Assert.Equal(1, c.Imagem[24]);
        Assert.Equal(600, c.Dpi);
    }

    [Fact]
    public void Scanner_Rotacao90_TrocaAsDimensoes()
    {
        var c = CodificadorDeDigitalizacao.CodificarDoScanner(DoScanner(400, 500, 200), ModoDeCor.TonsDeCinza, rotacao: 90);
        Assert.Equal(500, c.Largura);
        Assert.Equal(400, c.Altura);
    }

    [Fact]
    public void Scanner_ArquivoIlegivel_LancaEmPortugues()
    {
        var p = new PaginaCapturada([1, 2, 3, 4], FormatoDaImagem.Png, 300, 300, 10, 10, TipoDeFonte.Scanner);
        var ex = Assert.Throws<DigitalizacaoException>(() => CodificadorDeDigitalizacao.CodificarDoScanner(p, ModoDeCor.Colorido));
        Assert.Contains("página", ex.Message);
    }

    // ---- montador -------------------------------------------------------------------------------------------------

    [Fact]
    public void Montar_TamanhoDaPagina_VemDoDpiEfetivo()
    {
        var montador = new MontadorDePdfDigitalizado(Motor);
        var cap = FotoA4();
        var r = montador.Montar([new PaginaParaMontar(cap, new OpcoesDaFolha(ModoDeCor.TonsDeCinza))]);
        var t = Tamanho(r.Pdf);
        // A4 = 595 × 842 pt; o recorte de 0,4 % por lado tira ~0,8 % de cada dimensão.
        Assert.InRange(t.WidthPt, 595 * 0.98, 595 * 1.005);
        Assert.InRange(t.HeightPt, 842 * 0.98, 842 * 1.005);
        Assert.Single(r.Escolhas);
    }

    [Fact]
    public void Montar_Scanner300Dpi_PaginaComOTamanhoReal()
    {
        var montador = new MontadorDePdfDigitalizado(Motor);
        var r = montador.Montar([new PaginaParaMontar(DoScanner(600, 900, 300), new OpcoesDaFolha(ModoDeCor.Colorido))]);
        var t = Tamanho(r.Pdf);
        Assert.Equal(600 * 72.0 / 300, t.WidthPt, 0);
        Assert.Equal(900 * 72.0 / 300, t.HeightPt, 0);
    }

    [Fact]
    public void Montar_VariasPaginas_MistasCameraEScanner_NaOrdem()
    {
        var montador = new MontadorDePdfDigitalizado(Motor);
        var progresso = new List<int>();
        var r = montador.Montar(
        [
            new PaginaParaMontar(FotoA4(), new OpcoesDaFolha(ModoDeCor.PretoEBranco)),
            new PaginaParaMontar(DoScanner(600, 900, 300), new OpcoesDaFolha(ModoDeCor.TonsDeCinza)),
            new PaginaParaMontar(FotoA4(cor: true), new OpcoesDaFolha(ModoDeCor.Colorido, Rotacao: 90)),
        ], new SyncProgress(progresso.Add));
        Assert.Equal(3, Paginas(r.Pdf));
        Assert.Equal([1, 2, 3], progresso);
        Assert.True(Tamanho(r.Pdf, 2).WidthPt > Tamanho(r.Pdf, 2).HeightPt); // a 3ª foi girada
        Assert.Equal(3, r.Escolhas.Count);
        foreach (var e in r.Escolhas) saida.WriteLine(e);
        saida.WriteLine($"PDF: {r.Pdf.Length / 1024} KB");
    }

    [Fact]
    public void Montar_ProcessaUmaPaginaPorVez_SobDemandaDoMotor()
    {
        var log = new List<string>();
        var motor = MotorQueRegistra(log);
        var montador = new MontadorDePdfDigitalizado(motor);
        IEnumerable<PaginaParaMontar> Fonte()
        {
            for (int i = 0; i < 3; i++)
            {
                log.Add($"entrega {i}");
                yield return new PaginaParaMontar(DoScanner(40, 50, 200), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
            }
        }
        montador.Montar(Fonte());
        Assert.Equal(["entrega 0", "consome 0", "entrega 1", "consome 1", "entrega 2", "consome 2"], log);
    }

    [Fact]
    public void Montar_Cancelado_LancaOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        var montador = new MontadorDePdfDigitalizado(Motor);
        var paginas = Enumerable.Range(0, 3).Select(i =>
        {
            if (i == 1) cts.Cancel();
            return new PaginaParaMontar(DoScanner(40, 50, 200), new OpcoesDaFolha());
        });
        Assert.ThrowsAny<OperationCanceledException>(() => montador.Montar(paginas, null, cts.Token));
    }

    [Fact]
    public void Montar_Vazio_LancaEmPortugues()
    {
        var ex = Assert.Throws<DigitalizacaoException>(() => new MontadorDePdfDigitalizado(Motor).Montar(Array.Empty<PaginaParaMontar>()));
        Assert.Contains("página", ex.Message);
    }

    [Fact]
    public void Montar_FalhaInesperada_ViraMensagemPortuguesa_SemTextoCru()
    {
        var registradas = new List<Exception>();
        var montador = new MontadorDePdfDigitalizado(MotorQueLanca(new InvalidOperationException("boom interno")), registradas.Add);
        var ex = Assert.Throws<DigitalizacaoException>(() =>
            montador.Montar([new PaginaParaMontar(DoScanner(40, 50, 200), new OpcoesDaFolha())]));
        Assert.DoesNotContain("boom", ex.Message);
        Assert.Contains("PDF", ex.Message);
        Assert.Single(registradas);
    }

    [Fact]
    public void Montar_ErroDoMotorEmPortugues_Passa()
    {
        var montador = new MontadorDePdfDigitalizado(MotorQueLanca(new PdfEditingException("Imagem excede o limite de 50MP suportado.")));
        var ex = Assert.Throws<PdfEditingException>(() =>
            montador.Montar([new PaginaParaMontar(DoScanner(40, 50, 200), new OpcoesDaFolha())]));
        Assert.Contains("50MP", ex.Message);
    }

    // ---- orientação automática (só com OCR) ------------------------------------------------------------------------

    /// Orientador roteirizado: devolve `giro` (ou lança `falha`) e guarda as páginas que viu.
    private sealed class OrientadorFake(int giro, Exception? falha = null) : IOrientadorDePagina
    {
        public List<PaginaCodificada> Vistas { get; } = [];
        public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct)
        {
            Vistas.Add(pagina);
            if (falha is not null) throw falha;
            return giro;
        }
    }

    [Fact]
    public void Montar_ComOrientador_GiraAPaginaDeitada_NaPropriaImagem()
    {
        var o = new OrientadorFake(90);
        var r = new MontadorDePdfDigitalizado(Motor).Montar(
            [new PaginaParaMontar(DoScanner(900, 600, 300), new OpcoesDaFolha(ModoDeCor.Colorido))], null, default, o);
        var vista = Assert.Single(o.Vistas);
        Assert.Equal(900, vista.Largura); // o orientador vê a página como saiu do aparelho
        var t = Tamanho(r.Pdf);
        Assert.Equal(600 * 72.0 / 300, t.WidthPt, 0); // e o PDF sai com a página em pé (largura e altura trocadas)
        Assert.Equal(900 * 72.0 / 300, t.HeightPt, 0);
    }

    [Fact]
    public void Preparar_ComOrientador_SomaOGiroAoGiroDoUsuario()
    {
        var p = new PaginaParaMontar(DoScanner(400, 500, 200), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Rotacao: 90));
        var c = MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(90), default);
        Assert.Equal(400, c.Largura); // 90 do usuário + 90 do orientador = 180: dimensões originais
        Assert.Equal(500, c.Altura);
    }

    // Revisão M5: página que o usuário girou à mão (o diálogo marca OrientacaoAutomatica = false) não vai ao orientador.
    [Fact]
    public void Preparar_SemOrientacaoAutomatica_NaoConsultaOOrientador()
    {
        var o = new OrientadorFake(90);
        var p = new PaginaParaMontar(DoScanner(400, 500, 200), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Rotacao: 90), OrientacaoAutomatica: false);
        var c = MontadorDePdfDigitalizado.Preparar(p, o, default);
        Assert.Empty(o.Vistas);
        Assert.Equal(500, c.Largura); // só o giro do usuário
        Assert.Equal(400, c.Altura);
    }

    // ---- sentido do giro (revisão I3): as dimensões não distinguem 90 de 270 nem 0 de 180 — o CONTEÚDO distingue ----

    /// Página do scanner branca com um bloco preto em x 10–40 %, y 65–85 % (centro 0,25 × 0,75): cada giro horário
    /// leva o bloco a um canto diferente.
    private static PaginaCapturada ComBloco(int w = 400, int h = 500)
    {
        using var m = new Mat(h, w, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(m, new Rect((int)(w * 0.10), (int)(h * 0.65), (int)(w * 0.30), (int)(h * 0.20)), Scalar.Black, -1);
        return new PaginaCapturada(m.ImEncode(".png"), FormatoDaImagem.Png, 200, 200, w, h, TipoDeFonte.Scanner);
    }

    /// Onde o ponto (u, v) da página em pé (frações da largura/altura) vai parar depois de um giro HORÁRIO de `graus`.
    private static (double U, double V) GiroHorario(double u, double v, int graus) => (((graus % 360) + 360) % 360) switch
    {
        90 => (1 - v, u),
        180 => (1 - u, 1 - v),
        270 => (v, 1 - u),
        _ => (u, v),
    };

    /// Média de cinza (0 preto – 255 branco) de um quadrado de lado `lado` (fração do menor lado) centrado em (u, v).
    private static double Media(Mat cinza, double u, double v, double lado = 0.06)
    {
        int s = Math.Max(2, (int)(Math.Min(cinza.Width, cinza.Height) * lado));
        var r = new Rect(Math.Clamp((int)(cinza.Width * u) - s / 2, 0, cinza.Width - s), Math.Clamp((int)(cinza.Height * v) - s / 2, 0, cinza.Height - s), s, s);
        using var roi = new Mat(cinza, r);
        return Cv2.Mean(roi).Val0;
    }

    /// O bloco (centro `u0`, `v0` na página em pé) está onde o giro horário `total` o põe — e não nos outros 3 cantos.
    private static void BlocoEm(PaginaCodificada c, double u0, double v0, int total, string caso)
    {
        using var cinza = Cv2.ImDecode(c.Imagem, ImreadModes.Grayscale);
        var (ue, ve) = GiroHorario(u0, v0, total);
        Assert.True(Media(cinza, ue, ve) < 90, $"{caso}: o bloco devia estar em ({ue:0.00}, {ve:0.00}) — média {Media(cinza, ue, ve):0}");
        foreach (int outro in new[] { 0, 90, 180, 270 }.Where(g => g != total % 360))
        {
            var (uo, vo) = GiroHorario(u0, v0, outro);
            Assert.True(Media(cinza, uo, vo) > 150, $"{caso}: bloco também em ({uo:0.00}, {vo:0.00}) (giro {outro}) — média {Media(cinza, uo, vo):0}");
        }
    }

    public static TheoryData<int, int> GirosDoUsuarioEDoOrientador()
    {
        var d = new TheoryData<int, int>();
        foreach (int u in new[] { 0, 90, 180, 270 })
            foreach (int o in new[] { 0, 90, 180, 270 })
                d.Add(u, o);
        return d;
    }

    [Theory]
    [MemberData(nameof(GirosDoUsuarioEDoOrientador))]
    public void Preparar_Scanner_GiroDoUsuarioMaisODoOrientador_LevaOConteudoParaOLugarCerto(int usuario, int orientador)
    {
        var p = new PaginaParaMontar(ComBloco(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Rotacao: usuario));
        var c = MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(orientador), default);
        BlocoEm(c, 0.25, 0.75, usuario + orientador, $"usuário {usuario} + orientador {orientador}");
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(0, 270)]
    [InlineData(90, 180)]
    [InlineData(270, 90)]
    public void Preparar_Camera_GiroDoUsuarioMaisODoOrientador_LevaOConteudoParaOLugarCerto(int usuario, int orientador)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoPreto: true); // bloco preto x 10–40 %, y 70–82 %
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800);
        PaginaCapturada captura;
        using (foto) captura = FolhaSintetica.ComoCaptura(foto);
        var p = new PaginaParaMontar(captura, new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Rotacao: usuario));
        var c = MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(orientador), default);
        BlocoEm(c, 0.25, 0.76, usuario + orientador, $"câmera: usuário {usuario} + orientador {orientador}");
    }

    /// Revisão I3: a página que o diálogo já codificou (para o tamanho estimado) vai PRONTA ao motor — o Concluir não
    /// codifica de novo. Se o orientador pedir giro, o re-preparo descarta a pronta (ela é da página sem giro).
    [Fact]
    public void Preparar_ComPaginaPronta_UsaElaSemProcessar_ENoGiroDoOrientadorPreparaDeNovo()
    {
        var foto = FotoA4();
        var opcoes = new OpcoesDaFolha(ModoDeCor.TonsDeCinza);
        var pronta = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(foto, opcoes));
        var marcada = pronta with { Escolha = "pronta do diálogo" };
        var p = new PaginaParaMontar(foto, opcoes, Pronta: marcada);
        Assert.Same(marcada, MontadorDePdfDigitalizado.Preparar(p));
        Assert.Same(marcada, MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(0), default));
        var girada = MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(90), default);
        Assert.NotSame(marcada, girada);
        Assert.Equal(pronta.Largura, girada.Altura);
        Assert.Equal(pronta.Imagem, MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(foto, opcoes)).Imagem); // determinístico
    }

    /// Revisão M5: o re-preparo pedido pelo orientador MANTÉM a qualidade (resolução final e compressão) — uma troca de
    /// `with` por `new OpcoesDaFolha(...)` no montador perderia as opções em silêncio.
    [Fact]
    public void Preparar_ReprepararDoOrientador_MantemAQualidade()
    {
        var cam = new PaginaParaMontar(FotoA4(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Resolucao: 250,
            Compressao: CompressaoDaPagina.SemPerdas));
        var o = new OrientadorFake(90);
        var c = MontadorDePdfDigitalizado.Preparar(cam, o, default);
        Assert.Single(o.Vistas);
        Assert.Equal(250, c.Dpi);
        Assert.Equal(FormatoDaImagem.Png, c.Formato);
        Assert.Equal(o.Vistas[0].Largura, c.Altura); // girou de fato (re-preparou)

        var scan = new PaginaParaMontar(ComBloco(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Compressao: CompressaoDaPagina.SemPerdas));
        var cs = MontadorDePdfDigitalizado.Preparar(scan, new OrientadorFake(90), default);
        Assert.Equal(FormatoDaImagem.Png, cs.Formato);
        Assert.StartsWith("cinza: PNG 8 bits sem perdas", cs.Escolha);
    }

    [Fact]
    public void Preparar_CameraComOrientador_GiraAFolhaProcessada()
    {
        var p = new PaginaParaMontar(FotoA4(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        var sem = MontadorDePdfDigitalizado.Preparar(p);
        var com = MontadorDePdfDigitalizado.Preparar(p, new OrientadorFake(270), default);
        Assert.Equal(sem.Largura, com.Altura);
        Assert.Equal(sem.Altura, com.Largura);
    }

    [Fact]
    public void Montar_OrientadorQueFalha_PaginaSegueComoEsta_ERegistraAFalha()
    {
        var falhas = new List<Exception>();
        var r = new MontadorDePdfDigitalizado(Motor, falhas.Add).Montar(
            [new PaginaParaMontar(DoScanner(900, 600, 300), new OpcoesDaFolha(ModoDeCor.Colorido))], null, default,
            new OrientadorFake(0, new InvalidOperationException("motor de OCR quebrou")));
        Assert.Equal(900 * 72.0 / 300, Tamanho(r.Pdf).WidthPt, 0);
        Assert.IsType<InvalidOperationException>(Assert.Single(falhas));
    }

    [Fact]
    public void Montar_OrientadorCancelado_Propaga()
    {
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => new MontadorDePdfDigitalizado(Motor).Montar(
            [new PaginaParaMontar(DoScanner(90, 60, 300), new OpcoesDaFolha(ModoDeCor.Colorido))], null, cts.Token,
            new OrientadorQueCancela(cts)));
    }

    // Revisão M4: OperationCanceledException com o token VIVO (perdida de alguma biblioteca) é falha da etapa — a página
    // segue como estava e a falha é registrada; não pode escapar como "cancelado" (o modo rápido perderia o lote).
    [Fact]
    public void Montar_OrientadorLancaCanceladoSemCancelamento_PaginaSegue_ERegistra()
    {
        var falhas = new List<Exception>();
        var r = new MontadorDePdfDigitalizado(Motor, falhas.Add).Montar(
            [new PaginaParaMontar(DoScanner(900, 600, 300), new OpcoesDaFolha(ModoDeCor.Colorido))], null, default,
            new OrientadorFake(0, new OperationCanceledException()));
        Assert.Equal(900 * 72.0 / 300, Tamanho(r.Pdf).WidthPt, 0);
        Assert.IsType<OperationCanceledException>(Assert.Single(falhas));
    }

    /// Cancela o token e lança como um orientador de verdade cancelado no meio das passadas.
    private sealed class OrientadorQueCancela(CancellationTokenSource cts) : IOrientadorDePagina
    {
        public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct)
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return 0;
        }
    }

    private static int ComponentesDoJpeg(byte[] jpg)
    {
        for (int i = 2; i < jpg.Length - 9; i++)
            if (jpg[i] == 0xFF && jpg[i + 1] is 0xC0 or 0xC1 or 0xC2) return jpg[i + 9];
        return -1;
    }

    private sealed class SyncProgress(Action<int> a) : IProgress<int> { public void Report(int value) => a(value); }

    /// Motor fake que só consome a sequência (registrando a ordem) — prova o streaming sem iText.
    private static IPdfEditor MotorQueRegistra(List<string> log) => MotorFake.Criar(images =>
    {
        int i = 0;
        foreach (var _ in images) log.Add($"consome {i++}");
        return [1];
    });

    private static IPdfEditor MotorQueLanca(Exception ex) => MotorFake.Criar(images =>
    {
        foreach (var _ in images) throw ex;
        return [];
    });

    /// `IPdfEditor` por DispatchProxy: só `ImagesToPdf` responde (mesmo padrão de RevisaoAppF2Tests.EditorContador).
    public class MotorFake : System.Reflection.DispatchProxy
    {
        internal Func<IEnumerable<byte[]>, byte[]> ImagesToPdf = _ => [];
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args) =>
            m!.Name == nameof(IPdfEditor.ImagesToPdf) ? ImagesToPdf((IEnumerable<byte[]>)args![0]!) : throw new NotSupportedException(m.Name);
        internal static IPdfEditor Criar(Func<IEnumerable<byte[]>, byte[]> f)
        {
            var p = Create<IPdfEditor, MotorFake>();
            ((MotorFake)(object)p).ImagesToPdf = f;
            return p;
        }
    }
}
