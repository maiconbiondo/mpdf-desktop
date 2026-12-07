using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services.Digitalizacao;
using OpenCvSharp;

namespace mPdf.App.Tests.Digitalizacao;

/// v2.21.0 (Qualidade da imagem): resolução final, realce, nitidez e compressão das páginas digitalizadas. Tudo sobre
/// folhas SINTÉTICAS. A saída padrão byte a byte igual à v2.20.0 está em <see cref="QualidadePadraoIdenticaTests"/>.
public class QualidadeDaImagemTests(Xunit.Abstractions.ITestOutputHelper saida)
{
    private static PaginaCapturada FotoA4(int fw = 2400, int fh = 1800, bool cor = false)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: cor);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, fw, fh);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    /// Folha "plana" (sem perspectiva) do tamanho da A4 a 150 dpi: papel `papel`, faixas horizontais de `traco` (6 px de
    /// espessura a cada 40 px) — com os cantos manuais no quadro inteiro (nada de detecção nem de endireitar).
    private static (PaginaCapturada Captura, IReadOnlyList<PontoDaFolha> Cantos) FolhaPlana(byte papel, byte traco)
    {
        const int w = 1240, h = 1754;
        using var m = new Mat(h, w, MatType.CV_8UC3, Scalar.All(papel));
        for (int y = 100; y < h - 100; y += 40)
            Cv2.Rectangle(m, new Rect(100, y, w - 200, 6), Scalar.All(traco), -1);
        return (FolhaSintetica.ComoCaptura(m), [new(0, 0), new(w - 1, 0), new(w - 1, h - 1), new(0, h - 1)]);
    }

    /// Mediana dos pixels do miolo das faixas (linhas y+2..y+3 de cada faixa, x central).
    private static double MedianaDosTracos(FolhaProcessada f)
    {
        var v = new List<byte>();
        double sy = f.Altura / 1754.0, sx = f.Largura / 1240.0;
        for (int y = 100; y < 1754 - 100; y += 40)
        {
            int yy = (int)Math.Round((y + 3) * sy);
            for (int x = 300; x < 940; x += 7) v.Add(f.Pixels[yy * f.Stride + (int)Math.Round(x * sx)]);
        }
        v.Sort();
        return v[v.Count / 2];
    }

    private static double VarianciaDeBorda(FolhaProcessada f)
    {
        using var m = new Mat(f.Altura, f.Largura, MatType.CV_8UC1);
        Marshal.Copy(f.Pixels, 0, m.Data, f.Pixels.Length);
        using var lap = new Mat();
        Cv2.Laplacian(m, lap, MatType.CV_64F);
        Cv2.MeanStdDev(lap, out _, out var desvio);
        return desvio.Val0 * desvio.Val0;
    }

    // ---- resolução final ------------------------------------------------------------------------------------------

    [Fact]
    public void Resolucao300_AumentaAFolha_EGravaODpiEscolhido_SemMudarOTamanhoFisico()
    {
        var cap = FotoA4();
        var original = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Resolucao: 300));
        Assert.True(original.Dpi < 200, $"origem {original.Dpi:0} dpi");
        Assert.Equal(300, f.Dpi);
        double escala = 300 / original.Dpi;
        Assert.InRange(f.Largura, original.Largura * escala - 1, original.Largura * escala + 1);
        Assert.InRange(f.Altura, original.Altura * escala - 1, original.Altura * escala + 1);
        Assert.InRange(f.Largura / f.Dpi, original.Largura / original.Dpi * 0.998, original.Largura / original.Dpi * 1.002);
        Assert.Equal(f.Largura * f.Altura, f.Pixels.Length);
        Assert.Equal(original.Papel, f.Papel);
    }

    [Fact]
    public void Resolucao150_DeUmaOrigemMaior_Reduz()
    {
        var cap = FotoA4(3600, 2700);
        var original = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Resolucao: 150));
        Assert.True(original.Dpi > 150, $"origem {original.Dpi:0} dpi");
        Assert.Equal(150, f.Dpi);
        Assert.True(f.Largura < original.Largura && f.Altura < original.Altura);
        Assert.InRange(f.Largura, original.Largura * 150 / original.Dpi - 1, original.Largura * 150 / original.Dpi + 1);
        Assert.Equal(original.Dpi, f.DpiNativo, 6);
        // Reduzir abaixo de 150 dpi tira detalhe de verdade: o aviso vale pelo MENOR dos dois.
        Assert.True(ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Resolucao: 100)).ResolucaoBaixaParaOcr);
    }

    /// Revisão I4: ao AMPLIAR, realce e nitidez rodam na resolução nativa e a folha é reamostrada depois (a curva e a
    /// superfície do papel não ganham nada com pixels interpolados; o custo cai pelo quadrado da escala). A saída é
    /// exatamente a folha nativa realçada, ampliada com Lanczos.
    [Theory]
    [InlineData(ModoDeCor.TonsDeCinza)]
    [InlineData(ModoDeCor.Colorido)]
    public void Ampliar_RealcaENitidezNaResolucaoNativa_EReamostraDepois(ModoDeCor modo)
    {
        var cap = FotoA4(cor: modo == ModoDeCor.Colorido);
        var nativa = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(modo, Realce: RealceDaFolha.Forte, Nitidez: NitidezDaFolha.Forte));
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(modo, Resolucao: 300, Realce: RealceDaFolha.Forte, Nitidez: NitidezDaFolha.Forte));
        Assert.Equal(300, f.Dpi);
        var tipo = modo == ModoDeCor.Colorido ? MatType.CV_8UC3 : MatType.CV_8UC1;
        using var m = new Mat(nativa.Altura, nativa.Largura, tipo);
        Marshal.Copy(nativa.Pixels, 0, m.Data, nativa.Pixels.Length);
        using var esperada = new Mat();
        Cv2.Resize(m, esperada, new Size(f.Largura, f.Altura), 0, 0, InterpolationFlags.Lanczos4);
        var bytes = new byte[f.Pixels.Length];
        Marshal.Copy(esperada.Data, bytes, 0, bytes.Length);
        Assert.Equal(bytes, f.Pixels);
        // Saída sensata: o papel continua branco e o traço escuro depois da ampliação.
        Assert.Equal(255, f.Pixels[20 * f.Stride + 20 * (f.Stride / f.Largura)]);
    }

    /// P&B continua reamostrando ANTES do limiar: a saída ampliada tem só 0 e 255 (nada de cinza da interpolação).
    [Fact]
    public void Ampliar_PretoEBranco_SoPretoEBranco()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(), new OpcoesDaFolha(ModoDeCor.PretoEBranco, Resolucao: 300));
        Assert.Equal(300, f.Dpi);
        Assert.All(f.Pixels.Distinct(), v => Assert.True(v is 0 or 255, $"pixel {v}"));
    }

    /// Revisão I1: o teto da folha reamostrada fica ABAIXO do limite de pixels do motor de PDF (50 MP) — senão uma tira
    /// estreita (cupom, canhoto) a 600 dpi derrubava o PDF inteiro no Concluir, na bandeja e no Lote.
    [Fact]
    public void Teto_FicaAbaixoDoLimiteDoMotor() => Assert.True(ProcessadorDeFolha.PixelsMaximos < 50_000_000);

    [Fact]
    public void TiraEstreita_A600Dpi_PassaPeloMotorDePdf()
    {
        const int w = 900, h = 3600; // 1:4 (papel Livre: o lado curto vale a largura de uma A4)
        PaginaCapturada cap;
        using (var m = new Mat(h, w, MatType.CV_8UC3, Scalar.All(235)))
        {
            for (int y = 60; y < h - 60; y += 30) Cv2.Rectangle(m, new Rect(60, y, w - 120, 5), Scalar.All(30), -1);
            cap = FolhaSintetica.ComoCaptura(m);
        }
        var opcoes = new OpcoesDaFolha(ModoDeCor.TonsDeCinza, CantosManuais: [new(0, 0), new(w - 1, 0), new(w - 1, h - 1), new(0, h - 1)],
            Resolucao: 600);
        var c = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(cap, opcoes));
        saida.WriteLine($"{c.Largura} × {c.Altura} = {(double)c.Largura * c.Altura / 1e6:0.0} MP a {c.Dpi:0} dpi");
        Assert.True((long)c.Largura * c.Altura <= ProcessadorDeFolha.PixelsMaximos);
        Assert.True(c.Dpi < 600); // o teto baixou o dpi
        var pdf = mPdf.Editing.PdfEditorFactory.Create().ImagesToPdf([c.Imagem]);
        using var r = new mPdf.Rendering.PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        var t = r.GetPageSize(0);
        Assert.InRange(t.HeightPt / t.WidthPt, 3.9, 4.1);
    }

    /// Revisão I2: ampliar não cria detalhe — o aviso de OCR e o rótulo da câmera seguem o dpi NATIVO do encaixe (uma
    /// webcam fraca continua avisando mesmo com Resolução final 300); o dpi final vai para a página codificada.
    [Fact]
    public void Resolucao_VaiParaAPaginaCodificada_MasOAvisoDeOcrSegueODpiNativo()
    {
        var cap = FotoA4();
        var original = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco));
        Assert.True(original.ResolucaoBaixaParaOcr, $"origem {original.Dpi:0} dpi");
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco, Resolucao: 200));
        Assert.Equal(200, f.Dpi);
        Assert.Equal(original.Dpi, f.DpiNativo, 6);
        Assert.Equal(original.Dpi, original.DpiNativo, 6);
        Assert.True(f.ResolucaoBaixaParaOcr); // continua avisando: o detalhe é o da câmera
        var c = CodificadorDeDigitalizacao.Codificar(f);
        Assert.Equal(200, c.Dpi);
        Assert.Equal(original.Dpi, c.DpiNativo, 6);
        Assert.Equal(f.Largura, c.Largura);
        var dec = BitmapDecoder.Create(new MemoryStream(c.Imagem), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(200, dec.DpiX, 0.5);
    }

    [Fact]
    public void Resolucao_ComGiro_TrocaAsDimensoesDaFolhaReamostrada()
    {
        var cap = FotoA4();
        var em_pe = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Resolucao: 200));
        var girada = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Rotacao: 90, Resolucao: 200));
        Assert.Equal(em_pe.Largura, girada.Altura);
        Assert.Equal(em_pe.Altura, girada.Largura);
    }

    // ---- realce ---------------------------------------------------------------------------------------------------

    [Fact]
    public void RealceNenhum_DiferenteDoNormal_EMantemOPapelComoVeio()
    {
        var (cap, cantos) = FolhaPlana(papel: 220, traco: 40);
        var normal = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos));
        var nenhum = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos, Realce: RealceDaFolha.Nenhum));
        Assert.NotEqual(normal.Pixels, nenhum.Pixels);
        // Nenhum: o papel cinza 220 fica 220 (só a conversão de cor); Normal: vira branco.
        Assert.InRange(nenhum.Pixels[50 * nenhum.Stride + 50], 218, 222);
        Assert.Equal(255, normal.Pixels[50 * normal.Stride + 50]);
    }

    [Fact]
    public void RealceSuave_NaoSaturaUmCinzaClaro_ONormalSatura()
    {
        var (cap, cantos) = FolhaPlana(papel: 255, traco: 238);
        var normal = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos));
        var suave = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos, Realce: RealceDaFolha.Suave));
        double mNormal = MedianaDosTracos(normal), mSuave = MedianaDosTracos(suave);
        saida.WriteLine($"traço 238: Normal {mNormal}, Suave {mSuave}");
        Assert.Equal(255, mNormal);  // o defeito relatado: traço claro some
        Assert.InRange(mSuave, 225, 250); // continua visível
    }

    [Fact]
    public void RealceForte_EscureceOTexto_EClareiaOPapelMaisQueONormal()
    {
        var (cap, cantos) = FolhaPlana(papel: 255, traco: 70);
        var normal = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos));
        var forte = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: cantos, Realce: RealceDaFolha.Forte));
        Assert.True(MedianaDosTracos(forte) < MedianaDosTracos(normal) - 10, $"Forte {MedianaDosTracos(forte)}, Normal {MedianaDosTracos(normal)}");
        var (cap2, cantos2) = FolhaPlana(papel: 255, traco: 215);
        Assert.True(MedianaDosTracos(ProcessadorDeFolha.Processar(cap2, new OpcoesDaFolha(CantosManuais: cantos2, Realce: RealceDaFolha.Forte))) >= 250);
    }

    [Fact]
    public void Realce_ColoridoTambem_PretoEBrancoIgnora()
    {
        var cap = FotoA4(cor: true);
        Assert.NotEqual(
            ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.Colorido)).Pixels,
            ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.Colorido, Realce: RealceDaFolha.Suave)).Pixels);
        Assert.Equal(
            ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco)).Pixels,
            ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco, Realce: RealceDaFolha.Forte, Nitidez: NitidezDaFolha.Forte)).Pixels);
    }

    [Fact]
    public void ValorForaDoEnum_ViraOPadrao_NuncaLanca()
    {
        var cap = FotoA4();
        var padrao = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var estranho = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Realce: (RealceDaFolha)99, Nitidez: (NitidezDaFolha)99, Resolucao: -5));
        Assert.Equal(padrao.Pixels, estranho.Pixels);
        Assert.Equal(padrao.Dpi, estranho.Dpi);
        var c = CodificadorDeDigitalizacao.Codificar(padrao, (CompressaoDaPagina)99);
        Assert.Equal(CodificadorDeDigitalizacao.Codificar(padrao).Imagem, c.Imagem);
    }

    // ---- nitidez --------------------------------------------------------------------------------------------------

    [Fact]
    public void Nitidez_SuaveAumentaAVarianciaDeBorda_ForteMaisAinda()
    {
        var cap = FotoA4();
        var nenhuma = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var suave = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Nitidez: NitidezDaFolha.Suave));
        var forte = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Nitidez: NitidezDaFolha.Forte));
        double n = VarianciaDeBorda(nenhuma), s = VarianciaDeBorda(suave), f = VarianciaDeBorda(forte);
        saida.WriteLine($"variância do laplaciano: nenhuma {n:0}, suave {s:0}, forte {f:0}");
        Assert.True(s > n * 1.1, $"suave {s:0} vs nenhuma {n:0}");
        Assert.True(f > s, $"forte {f:0} vs suave {s:0}");
        Assert.Equal((nenhuma.Largura, nenhuma.Altura, nenhuma.Dpi), (suave.Largura, suave.Altura, suave.Dpi));
    }

    // ---- compressão -----------------------------------------------------------------------------------------------

    [Fact]
    public void Compressao_FolhaFotografica_EconomicaMenorQueNormalMenorQueAltaMenorQueSemPerdas()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(cor: true), new OpcoesDaFolha(ModoDeCor.Colorido));
        var eco = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.Economica);
        var normal = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.Normal);
        var alta = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.Alta);
        var sem = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.SemPerdas);
        saida.WriteLine($"colorido: eco {eco.Imagem.Length}, normal {normal.Imagem.Length}, alta {alta.Imagem.Length}, sem perdas {sem.Imagem.Length}");
        Assert.True(eco.Imagem.Length < normal.Imagem.Length);
        Assert.True(normal.Imagem.Length < alta.Imagem.Length);
        Assert.True(alta.Imagem.Length < sem.Imagem.Length);
        Assert.Equal(FormatoDaImagem.Jpeg, eco.Formato);
        Assert.Contains("q74", eco.Escolha);
        Assert.Contains("q95", alta.Escolha);
        Assert.Equal(FormatoDaImagem.Png, sem.Formato);
        Assert.Equal(PixelFormats.Bgr24, Decodificar(sem.Imagem).Format);
    }

    [Fact]
    public void Compressao_Cinza_SemPerdasEPng8Bits_AltaUsaQ95OuPngSeMenor()
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(), new OpcoesDaFolha(ModoDeCor.TonsDeCinza, Realce: RealceDaFolha.Nenhum));
        var sem = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.SemPerdas);
        Assert.Equal(FormatoDaImagem.Png, sem.Formato);
        Assert.Equal(PixelFormats.Gray8, Decodificar(sem.Imagem).Format);
        var alta = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.Alta);
        // Revisão M5: foto sem realce (fundo com ruído) = o JPEG ganha; confere o RAMO, não só o texto.
        Assert.Equal(FormatoDaImagem.Jpeg, alta.Formato);
        Assert.StartsWith("cinza: JPEG q95", alta.Escolha);
        Assert.Equal(sem.Imagem.Length, alta.TamanhoDaAlternativa);
        Assert.True(alta.Imagem.Length < sem.Imagem.Length);
        var eco = CodificadorDeDigitalizacao.Codificar(f, CompressaoDaPagina.Economica);
        Assert.True(eco.Imagem.Length < alta.Imagem.Length);
        Assert.Contains("q74", eco.Escolha);
    }

    [Theory]
    [InlineData(CompressaoDaPagina.Economica)]
    [InlineData(CompressaoDaPagina.Normal)]
    [InlineData(CompressaoDaPagina.Alta)]
    [InlineData(CompressaoDaPagina.SemPerdas)]
    public void Compressao_PretoEBranco_SemprePng1Bit(CompressaoDaPagina compressao)
    {
        var f = ProcessadorDeFolha.Processar(FotoA4(), new OpcoesDaFolha(ModoDeCor.PretoEBranco));
        var c = CodificadorDeDigitalizacao.Codificar(f, compressao);
        Assert.Equal(FormatoDaImagem.Png, c.Formato);
        Assert.Equal(PixelFormats.BlackWhite, Decodificar(c.Imagem).Format);
    }

    [Fact]
    public void Compressao_ValeParaOScanner_EPassaPeloMontador()
    {
        var scan = DoScanner();
        var normal = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(scan, new OpcoesDaFolha(ModoDeCor.Colorido)));
        var eco = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(scan, new OpcoesDaFolha(ModoDeCor.Colorido, Compressao: CompressaoDaPagina.Economica)));
        var sem = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(scan, new OpcoesDaFolha(ModoDeCor.Colorido, Compressao: CompressaoDaPagina.SemPerdas)));
        Assert.True(eco.Imagem.Length < normal.Imagem.Length);
        Assert.Equal(FormatoDaImagem.Png, sem.Formato);
        Assert.Equal(200, sem.Dpi);
        // Câmera também passa a compressão pelo montador.
        var foto = FotoA4(cor: true);
        var semCam = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(foto, new OpcoesDaFolha(ModoDeCor.Colorido, Compressao: CompressaoDaPagina.SemPerdas)));
        Assert.Equal(FormatoDaImagem.Png, semCam.Formato);
    }

    [Fact]
    public void Scanner_IgnoraResolucaoRealceENitidez()
    {
        var scan = DoScanner();
        var padrao = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(scan, new OpcoesDaFolha(ModoDeCor.TonsDeCinza)));
        var mexida = MontadorDePdfDigitalizado.Preparar(new PaginaParaMontar(scan, new OpcoesDaFolha(ModoDeCor.TonsDeCinza,
            Resolucao: 600, Realce: RealceDaFolha.Forte, Nitidez: NitidezDaFolha.Forte)));
        Assert.Equal(padrao.Imagem, mexida.Imagem);
    }

    private static BitmapSource Decodificar(byte[] b) =>
        BitmapDecoder.Create(new MemoryStream(b), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];

    private static PaginaCapturada DoScanner()
    {
        const int w = 800, h = 1000;
        int stride = w * 3;
        var px = new byte[stride * h];
        var rnd = new Random(3);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 3;
                bool texto = (y / 8) % 4 == 0 && (x / 5) % 3 != 0;
                byte v = texto ? (byte)20 : (byte)(225 + rnd.Next(25));
                px[i] = v; px[i + 1] = (byte)(v - 5); px[i + 2] = x < w / 4 && y < h / 4 ? (byte)220 : v;
            }
        var src = BitmapSource.Create(w, h, 200, 200, PixelFormats.Bgr24, null, px, stride);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return new PaginaCapturada(ms.ToArray(), FormatoDaImagem.Png, 200, 200, w, h, TipoDeFonte.Scanner);
    }
}
