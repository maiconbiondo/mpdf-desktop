using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.Ocr;

namespace mPdf.App.Tests.Digitalizacao;

/// Digitalizar (achado do aparelho real): orientação automática antes do OCR. Regra pura (pontuação/escolha) + o
/// orientador com um motor falso (pontos por passada) + uma prova com o Tesseract REAL num texto girado.
public class OrientacaoDaPaginaTests
{
    private static OcrWord P(string t, float conf = 90, bool emPe = false) => emPe ? new(t, 0, 0, 12, 40, conf) : new(t, 0, 0, 40, 12, conf);

    private static OcrEngineResult Palavras(params string[] ws) => new(ws.Select(w => P(w)).ToList(), string.Join(' ', ws));

    /// `n` palavras de 5 letras = 5n pontos.
    private static OcrEngineResult ComPontos(int n) => Palavras(Enumerable.Repeat("texto", n).ToArray());

    // ---- pontuação --------------------------------------------------------------------------------------------------

    [Fact]
    public void Pontuar_ContaSoLetrasDePalavrasPlausiveis()
    {
        var r = new OcrEngineResult([
            P("Relatório"),      // 9
            P("de"),             // < 3 letras
            P("TESTE,"),         // 5 (pontuação tolerada)
            P("ll1"),            // < 3 letras
            P("xkcd"),           // sem vogal
            P("a1b2c3d4"),       // < 70 % letras
            P("página", 30),     // confiança baixa
            P("ação"),           // 4
            P("serviços", emPe: true), // caixa em pé: linha vertical lida de lado (página deitada)
        ], "");
        Assert.Equal(9 + 5 + 4, OrientacaoDaPagina.Pontuar(r));
    }

    // ---- escolha ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Escolher_GiroComMargemClara_Vence()
    {
        Assert.Equal(90, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 10, [90] = 200, [180] = 5, [270] = 20 }));
        Assert.Equal(270, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 3, [180] = 0, [270] = 120 }));
        Assert.Equal(180, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 30, [90] = 0, [180] = 150, [270] = 0 }));
    }

    [Fact]
    public void Escolher_PaginaCerta_NuncaGira()
    {
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 250, [90] = 20, [180] = 40, [270] = 10 }));
    }

    [Fact]
    public void Escolher_MargemCurtaSobreZero_NaoGira()
    {
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 100, [90] = 180, [180] = 0, [270] = 0 }));
    }

    [Fact]
    public void Escolher_PoucoTexto_NaoGira()
    {
        // página sem texto (foto): o lixo do OCR deitado não basta para girar
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 30, [180] = 0, [270] = 12 }));
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 0, [180] = 0, [270] = 0 }));
    }

    [Fact]
    public void Escolher_EmpateEntreGiros_NaoGira()
    {
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 150, [180] = 0, [270] = 150 }));
    }

    // Revisão M3: o vencedor também precisa de 1,5× o 2º giro — 150 contra 110 não decide; 170 contra 110 decide.
    [Fact]
    public void Escolher_SegundoGiroProximo_NaoGira()
    {
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 150, [180] = 0, [270] = 110 }));
        Assert.Equal(0, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 20, [180] = 149, [270] = 150 }));
        Assert.Equal(90, OrientacaoDaPagina.Escolher(new Dictionary<int, int> { [0] = 0, [90] = 170, [180] = 0, [270] = 110 }));
    }

    // Revisão I4: uma passada girada com texto farto e margem sobre 0° encerra a busca.
    [Fact]
    public void BastaAGirada_TextoFartoComMargemSobreZero()
    {
        Assert.True(OrientacaoDaPagina.BastaAGirada(300, 0));
        Assert.True(OrientacaoDaPagina.BastaAGirada(400, 200));
        Assert.False(OrientacaoDaPagina.BastaAGirada(299, 0));   // pouco texto: segue para as outras passadas
        Assert.False(OrientacaoDaPagina.BastaAGirada(400, 201)); // sem 2× sobre 0°
    }

    [Fact]
    public void OrdemDasPassadas_ZeroPrimeiro_DepoisOGiroAnterior()
    {
        Assert.Equal([0, 90, 270, 180], OrientacaoDaPagina.OrdemDasPassadas(0));
        Assert.Equal([0, 270, 90, 180], OrientacaoDaPagina.OrdemDasPassadas(270));
        Assert.Equal([0, 180, 90, 270], OrientacaoDaPagina.OrdemDasPassadas(180));
        Assert.Equal([0, 90, 270, 180], OrientacaoDaPagina.OrdemDasPassadas(45)); // inválido: ordem padrão
    }

    // ---- orientador com motor falso ---------------------------------------------------------------------------------

    /// Devolve um resultado por passada, na ordem das chamadas (0°, 90°, 270°, 180°); guarda as dimensões recebidas.
    private sealed class MotorPorPassada(params OcrEngineResult[] respostas) : IOcrEngine
    {
        public List<(int W, int H)> Chamadas { get; } = [];
        public Exception? Falha { get; set; }

        public OcrEngineResult Recognize(ReadOnlySpan<byte> bgra, int widthPx, int heightPx, string languages)
        {
            if (Falha is { } f) throw f;
            Assert.Equal((long)widthPx * heightPx * 4, bgra.Length);
            Chamadas.Add((widthPx, heightPx));
            return respostas[Chamadas.Count - 1];
        }
    }

    private static PaginaCodificada Png(int w, int h)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new PaginaCodificada(ms.ToArray(), FormatoDaImagem.Png, w, h, 200, "teste");
    }

    [Fact]
    public void Orientador_QuatroPassadasNaCopiaReduzida_EscolheOGiroDeMaisTexto()
    {
        var motor = new MotorPorPassada(ComPontos(2), ComPontos(40), ComPontos(1), ComPontos(0));
        using var o = new OrientadorPorOcr(() => motor);
        Assert.Equal(90, o.RotacaoParaEndireitar(Png(2000, 3000), default));
        // lado maior reduzido a 1600; 90°/270° trocam largura e altura
        Assert.Equal([(1067, 1600), (1600, 1067), (1600, 1067), (1067, 1600)], motor.Chamadas);
    }

    /// Motor que descobre o giro da passada pela IMAGEM (a página de teste tem um bloco preto só no canto superior
    /// esquerdo): devolve os pontos daquele giro e registra a ordem — prova a ordem das passadas e a saída antecipada.
    private sealed class MotorPorGiro(Func<int, int> pontosPorGiro, Action<int>? aoReconhecer = null) : IOcrEngine
    {
        public List<int> Giros { get; } = [];

        public OcrEngineResult Recognize(ReadOnlySpan<byte> bgra, int w, int h, string languages)
        {
            var px = bgra.ToArray();
            bool Escuro(double fx, double fy) => px[(((int)(h * fy)) * w + (int)(w * fx)) * 4] < 128;
            int giro = Escuro(0.1, 0.1) ? 0 : Escuro(0.9, 0.1) ? 90 : Escuro(0.9, 0.9) ? 180 : Escuro(0.1, 0.9) ? 270 : -1;
            Assert.NotEqual(-1, giro);
            Giros.Add(giro);
            aoReconhecer?.Invoke(giro);
            return ComPontos(pontosPorGiro(giro) / 5);
        }
    }

    /// PNG branco com um bloco preto no canto superior esquerdo (assimétrico: cada giro põe o bloco num canto).
    private static PaginaCodificada PngComCanto(int w = 400, int h = 600)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, 0, 0, w / 4, h / 4);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new PaginaCodificada(ms.ToArray(), FormatoDaImagem.Png, w, h, 200, "teste");
    }

    [Fact]
    public void Orientador_PassadaGiradaConfiante_ParaSemRodarAsOutras()
    {
        var motor = new MotorPorGiro(g => g == 90 ? 400 : 10);
        using var o = new OrientadorPorOcr(() => motor);
        Assert.Equal(90, o.RotacaoParaEndireitar(PngComCanto(), default));
        Assert.Equal([0, 90], motor.Giros);
    }

    [Fact]
    public void Orientador_LembraOGiroDaPaginaAnterior_ETentaLogoDepoisDeZero()
    {
        var motor = new MotorPorGiro(g => g == 270 ? 400 : 10);
        using var o = new OrientadorPorOcr(() => motor);
        Assert.Equal(270, o.RotacaoParaEndireitar(PngComCanto(), default));
        Assert.Equal([0, 90, 270], motor.Giros);
        motor.Giros.Clear();
        Assert.Equal(270, o.RotacaoParaEndireitar(PngComCanto(), default)); // 2ª página do lote: 2 passadas
        Assert.Equal([0, 270], motor.Giros);
    }

    [Fact]
    public void Orientador_CanceladoEntreAsPassadas_Lanca()
    {
        using var cts = new CancellationTokenSource();
        var motor = new MotorPorGiro(_ => 10, aoReconhecer: g => { if (g == 90) cts.Cancel(); });
        using var o = new OrientadorPorOcr(() => motor);
        Assert.ThrowsAny<OperationCanceledException>(() => o.RotacaoParaEndireitar(PngComCanto(), cts.Token));
        Assert.Equal([0, 90], motor.Giros); // a 3ª passada nem começa
    }

    [Fact]
    public void Orientador_TextoFartoEmZero_NaoRodaAsOutrasPassadas()
    {
        var motor = new MotorPorPassada(ComPontos(80));
        using var o = new OrientadorPorOcr(() => motor);
        Assert.Equal(0, o.RotacaoParaEndireitar(Png(800, 600), default));
        Assert.Single(motor.Chamadas);
    }

    [Fact]
    public void Orientador_Cancelado_Lanca()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var o = new OrientadorPorOcr(() => new MotorPorPassada());
        Assert.ThrowsAny<OperationCanceledException>(() => o.RotacaoParaEndireitar(Png(100, 100), cts.Token));
    }

    [Fact]
    public void Orientador_MotorQueNaoCria_LancaUmaVez_EDepoisDevolveZero()
    {
        int criacoes = 0;
        using var o = new OrientadorPorOcr(motorProprio: () => { criacoes++; throw new DirectoryNotFoundException("tessdata"); });
        Assert.Throws<DirectoryNotFoundException>(() => o.RotacaoParaEndireitar(Png(100, 100), default));
        Assert.Equal(0, o.RotacaoParaEndireitar(Png(100, 100), default));
        Assert.Equal(1, criacoes);
    }

    // ---- Tesseract real ---------------------------------------------------------------------------------------------

    /// Página A5-ish a ~150 dpi com um parágrafo em pt-BR, girada `giroAntiHorario` graus no sentido anti-horário
    /// (como a câmera segurada de lado). O orientador tem de devolver o giro HORÁRIO que a endireita.
    internal static PaginaCodificada PaginaComTexto(RotateFlipType giro)
    {
        using var bmp = new Bitmap(1240, 1754, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var fonte = new Font(FontFamily.GenericSansSerif, 30f, FontStyle.Regular, GraphicsUnit.Pixel);
            string[] linhas =
            [
                "Relatório mensal de atendimento ao cliente",
                "Este documento descreve os serviços prestados",
                "durante o mês, com os valores combinados entre",
                "as partes e as observações da equipe técnica.",
                "A empresa confirma o recebimento dos materiais",
                "e agenda a próxima visita para a semana seguinte.",
                "Qualquer dúvida deve ser enviada por escrito ao",
                "setor responsável, que responderá em dois dias.",
            ];
            for (int i = 0; i < linhas.Length; i++) g.DrawString(linhas[i], fonte, Brushes.Black, new PointF(90f, 150f + i * 60f));
        }
        bmp.RotateFlip(giro);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return new PaginaCodificada(ms.ToArray(), FormatoDaImagem.Png, bmp.Width, bmp.Height, 150, "teste");
    }

    [Theory]
    [InlineData(RotateFlipType.RotateNoneFlipNone, 0)]
    [InlineData(RotateFlipType.Rotate270FlipNone, 90)]  // deitada para a esquerda: gira 90° horário
    [InlineData(RotateFlipType.Rotate90FlipNone, 270)]  // deitada para a direita: gira 270° horário
    [InlineData(RotateFlipType.Rotate180FlipNone, 180)] // de ponta-cabeça
    public void Orientador_TesseractReal_EndireitaTextoGirado(RotateFlipType giro, int esperado)
    {
        using var o = new OrientadorPorOcr();
        Assert.Equal(esperado, o.RotacaoParaEndireitar(PaginaComTexto(giro), default));
    }

    /// A página como o scanner a entrega (PNG a 150 dpi).
    internal static PaginaCapturada DoScanner(PaginaCodificada p) =>
        new(p.Imagem, FormatoDaImagem.Png, 150, 150, p.Largura, p.Altura, TipoDeFonte.Scanner);

    // Revisão I3, de ponta a ponta: o giro que o orientador pede, aplicado pelo `Preparar`, deixa a página EM PÉ — a
    // imagem montada, devolvida ao orientador, pede 0. Liga a convenção do orientador à do codificador (uma troca de
    // sentido em qualquer um dos dois deixa a página de ponta-cabeça e o 2º orientador pede 180).
    [Theory]
    [InlineData(RotateFlipType.Rotate270FlipNone)]
    [InlineData(RotateFlipType.Rotate90FlipNone)]
    [InlineData(RotateFlipType.Rotate180FlipNone)]
    public void Preparar_TesseractReal_PaginaMontadaSaiEmPe(RotateFlipType giro)
    {
        var p = new PaginaParaMontar(DoScanner(PaginaComTexto(giro)), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        PaginaCodificada montada;
        using (var o = new OrientadorPorOcr()) montada = MontadorDePdfDigitalizado.Preparar(p, o, default);
        Assert.True(montada.Altura > montada.Largura, $"{montada.Largura}×{montada.Altura}");
        using var conferir = new OrientadorPorOcr();
        Assert.Equal(0, conferir.RotacaoParaEndireitar(montada, default));
    }

    // Cobertura (revisão): a composição de PRODUÇÃO do modo rápido cria o orientador quando o OCR está ligado — não só um
    // bool repassado a um fake. Página deitada: com orientar = PDF em pé; sem = deitado.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConclusaoPadrao_ComOcr_EndireitaAPaginaDeitada(bool orientar)
    {
        var deitada = DoScanner(PaginaComTexto(RotateFlipType.Rotate270FlipNone));
        byte[] pdf = mPdf.App.Services.DigitalizacaoRapida.ConclusaoPadrao.Instancia.Montar(
            [new PaginaParaMontar(deitada, new OpcoesDaFolha(ModoDeCor.TonsDeCinza))], orientar, default);
        using var r = new mPdf.Rendering.PdfDocumentRenderer(pdf);
        var t = r.GetPageSize(0);
        Assert.Equal(orientar, t.HeightPt > t.WidthPt);
    }

    /// Página EM PÉ degradada (casos da sonda da revisão M3): todas têm de ficar como estão.
    public enum Degradacao { Borrada, MuitoBorrada, TextoMiudoDenso, DuasLinhas, TabelaDeNumeros, TabelaBorrada }

    private static PaginaCodificada PaginaDegradada(Degradacao caso)
    {
        using var bmp = new Bitmap(1240, 1754, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            switch (caso)
            {
                case Degradacao.TextoMiudoDenso:
                {
                    using var f = new Font(FontFamily.GenericSansSerif, 11f, GraphicsUnit.Pixel);
                    for (int y = 80; y < 1680; y += 16)
                        g.DrawString("Cláusula sétima: o contratante pagará os serviços prestados até o quinto dia útil do mês seguinte, conforme combinado.",
                            f, Brushes.Black, 60f, y);
                    break;
                }
                case Degradacao.DuasLinhas:
                {
                    using var f = new Font(FontFamily.GenericSansSerif, 30f, GraphicsUnit.Pixel);
                    g.DrawString("Recibo de entrega dos materiais", f, Brushes.Black, 90f, 150f);
                    g.DrawString("Assinatura do responsável", f, Brushes.Black, 90f, 210f);
                    break;
                }
                case Degradacao.TabelaDeNumeros or Degradacao.TabelaBorrada:
                {
                    using var f = new Font(FontFamily.GenericSansSerif, 28f, GraphicsUnit.Pixel);
                    g.DrawString("Item      Quantidade      Valor      Total", f, Brushes.Black, 90f, 150f);
                    for (int i = 0; i < 14; i++)
                        g.DrawString($"{i + 1:00}        {(i * 7) % 13 + 1,4}        {12.5 + i * 3.1,8:0.00}      {(i + 1) * 41.75,9:0.00}",
                            f, Brushes.Black, 90f, 210f + i * 50f);
                    break;
                }
                default:
                {
                    using var f = new Font(FontFamily.GenericSansSerif, 30f, GraphicsUnit.Pixel);
                    for (int i = 0; i < 8; i++)
                        g.DrawString("Este documento descreve os serviços prestados durante o mês.", f, Brushes.Black, 90f, 150f + i * 60f);
                    break;
                }
            }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        byte[] png = ms.ToArray();
        int raio = caso switch { Degradacao.Borrada => 4, Degradacao.TabelaBorrada => 3, Degradacao.MuitoBorrada => 9, _ => 0 };
        if (raio > 0)
        {
            using var m = OpenCvSharp.Cv2.ImDecode(png, OpenCvSharp.ImreadModes.Grayscale);
            using var b = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.GaussianBlur(m, b, new OpenCvSharp.Size(raio * 2 + 1, raio * 2 + 1), raio);
            png = b.ImEncode(".png");
        }
        return new PaginaCodificada(png, FormatoDaImagem.Png, 1240, 1754, 150, "teste");
    }

    [Theory]
    [InlineData(Degradacao.Borrada)]
    [InlineData(Degradacao.MuitoBorrada)]
    [InlineData(Degradacao.TextoMiudoDenso)]
    [InlineData(Degradacao.DuasLinhas)]
    [InlineData(Degradacao.TabelaDeNumeros)]
    [InlineData(Degradacao.TabelaBorrada)]
    public void Orientador_TesseractReal_PaginaEmPeDegradada_NaoGira(Degradacao caso)
    {
        using var o = new OrientadorPorOcr();
        Assert.Equal(0, o.RotacaoParaEndireitar(PaginaDegradada(caso), default));
    }

    [Fact]
    public void Orientador_TesseractReal_PaginaEmBranco_NaoGira()
    {
        using var o = new OrientadorPorOcr();
        Assert.Equal(0, o.RotacaoParaEndireitar(Png(1240, 1754), default));
    }
}
