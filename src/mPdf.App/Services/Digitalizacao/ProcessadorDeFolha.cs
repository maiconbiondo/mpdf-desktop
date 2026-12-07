using System.Runtime.InteropServices;
using OpenCvSharp;

namespace mPdf.App.Services.Digitalizacao;

// Digitalizar (Tarefa 3): foto da câmera de documentos -> folha pronta para o PDF. Pipeline do spike A §8.3
// (`ScanProbe/DocPipeline.cs`), endurecido: borda da folha -> cantos sub-pixel -> perspectiva -> encaixe num tamanho de
// papel (DPI derivado) -> realce (Colorido / Tons de cinza / Preto e branco) -> giro em passos de 90°. Nenhum tipo do
// OpenCV cruza a fronteira: entra `PaginaCapturada`, sai `FolhaProcessada` (pixels crus) — quem codifica (JPEG/PNG com
// DPI) é o `CodificadorDeDigitalizacao`.

/// Tamanho de papel ao qual a folha foi encaixada. `Livre` = proporção fora de todos (aspecto mantido).
public enum PapelDaFolha { Livre, A4, Carta, Oficio, A5 }

/// Ponto na imagem de ORIGEM (px). Os cantos vão sempre na ordem TL, TR, BR, BL.
public readonly record struct PontoDaFolha(double X, double Y);

/// Pixels de saída: `Bgr24` (3 bytes/px), `Cinza8` (1 byte/px), `PretoEBranco` (1 byte/px, só 0 e 255 — o
/// codificador empacota em PNG de 1 bit).
public enum FormatoDePixels { Bgr24, Cinza8, PretoEBranco }

/// Realce de Tons de cinza e Colorido (v2.21.0). `Nenhum` = só a conversão de cor (a foto retificada como veio);
/// `Suave` = aplaina a iluminação sem estourar o branco (branco em 250 + leve gama — traço claro continua visível);
/// `Normal` = o realce da v2.20.0 (branco em 230); `Forte` = mais contraste (branco em 215, preto esticado). Preto e
/// branco tem o próprio tratamento (limiar adaptativo) e ignora esta opção.
public enum RealceDaFolha { Nenhum, Suave, Normal, Forte }

/// Nitidez (v2.21.0): máscara de desfoque (unsharp mask) com raio proporcional ao dpi final. Só Tons de cinza/Colorido.
public enum NitidezDaFolha { Nenhuma, Suave, Forte }

/// Compressão da página codificada (v2.21.0). `Economica` = JPEG q74 (o "q75" do plano — ver o codificador); `Normal` = a da v2.20.0 (cinza q88 ou PNG, o
/// menor; cor q90); `Alta` = JPEG q95 (cinza ainda fica com o PNG se for menor); `SemPerdas` = PNG (8 bits cinza / 24
/// bits cor). Preto e branco é PNG de 1 bit em todas.
public enum CompressaoDaPagina { Economica, Normal, Alta, SemPerdas }

/// Opções do processamento de uma folha. `Rotacao` em graus, múltiplo de 90, positivo = horário. `CantosManuais` =
/// os 4 cantos ajustados pelo usuário na UI (qualquer ordem), em px da imagem de origem; com eles a detecção não roda.
/// `PapelPreferido` desempata papéis de MESMA proporção (A4 e A5 são ambos √2) — sem ele, vale A4.
/// Qualidade (v2.21.0, campos no FIM com default = comportamento da v2.20.0): `Resolucao` = dpi final da folha (0 =
/// a resolução nativa do encaixe; a folha é reamostrada ANTES do realce, o tamanho físico não muda); `Realce`,
/// `Nitidez`; `Compressao` (usada pelo codificador). Câmera usa todos; scanner só a `Compressao` (o dpi é pedido ao
/// aparelho e o vidro já tem luz uniforme). Valor fora do enum = o padrão, nunca lança.
public sealed record OpcoesDaFolha(
    ModoDeCor Modo = ModoDeCor.TonsDeCinza,
    int Rotacao = 0,
    IReadOnlyList<PontoDaFolha>? CantosManuais = null,
    PapelDaFolha? PapelPreferido = null,
    int Resolucao = 0,
    RealceDaFolha Realce = RealceDaFolha.Normal,
    NitidezDaFolha Nitidez = NitidezDaFolha.Nenhuma,
    CompressaoDaPagina Compressao = CompressaoDaPagina.Normal);

/// Resultado da detecção: os 4 cantos (TL, TR, BR, BL) em px da origem. Sem folha, `Encontrada` = false e os cantos
/// são os do quadro inteiro — a UI mostra "borda não encontrada" e deixa o usuário ajustar.
public sealed record DeteccaoDaFolha(IReadOnlyList<PontoDaFolha> Cantos, bool Encontrada, int LarguraPx, int AlturaPx);

/// Folha pronta: pixels crus no `Formato`, `Dpi` derivado do encaixe no papel (px ÷ polegadas do papel) — ou o da
/// Resolução final, quando reamostrada. `DpiNativo` (v2.21.0, revisão I2) = o do encaixe, ANTES da reamostragem: o
/// detalhe real que a câmera entregou (0 = igual a `Dpi`).
public sealed record FolhaProcessada(
    byte[] Pixels,
    FormatoDePixels Formato,
    int Largura,
    int Altura,
    double Dpi,
    PapelDaFolha Papel,
    IReadOnlyList<PontoDaFolha> Cantos,
    bool BordaEncontrada,
    bool CantosManuais,
    ModoDeCor Modo,
    double AnguloEndireitado,
    double DpiNativo = 0)
{
    /// O detalhe que a folha tem de fato: o menor entre o dpi final e o nativo (ampliar não cria detalhe; reduzir tira).
    public double DpiEfetivo => DpiNativo > 0 ? Math.Min(Dpi, DpiNativo) : Dpi;

    /// A detecção falhou e o quadro inteiro foi usado — a UI avisa "borda não encontrada".
    public bool BordaNaoEncontrada => !BordaEncontrada && !CantosManuais;

    /// Abaixo de 150 dpi o OCR tende a falhar (webcam 1080p dá ~74 dpi numa A4) — o diálogo avisa. Pelo detalhe real
    /// (<see cref="DpiEfetivo"/>): Resolução final 300 sobre uma webcam de 74 dpi continua avisando.
    public bool ResolucaoBaixaParaOcr => DpiEfetivo < ProcessadorDeFolha.DpiMinimoParaOcr;

    public int Stride => Formato == FormatoDePixels.Bgr24 ? Largura * 3 : Largura;
}

public static class ProcessadorDeFolha
{
    public const double DpiMinimoParaOcr = 150;

    /// Faixa aceita da `Resolucao` final; fora dela = Original.
    public const int ResolucaoMinima = 50, ResolucaoMaxima = 1200;

    /// Teto de pixels da folha reamostrada: acima disso o dpi final é reduzido até caber. Revisão I1: ABAIXO do limite
    /// do motor de PDF (`PdfEditor.MaxImagePixels` = 50 MP, privado lá; travado por teste) com folga — uma tira estreita
    /// (papel Livre, lado curto = largura de uma A4) a 600 dpi passava de 50 MP e derrubava o PDF inteiro.
    public const long PixelsMaximos = 48_000_000;

    /// Tolerância do encaixe no papel (diferença relativa de proporção). ±4 % = o do spike.
    public const double ToleranciaDoPapel = 0.04;

    /// Recorte depois da perspectiva (tira o filete de fundo que sobra na borda detectada).
    private const double Recorte = 0.004;

    /// Lado maior da imagem reduzida usada na detecção.
    private const int LadoDaDeteccao = 1000;

    /// Largura (pol.) suposta quando o papel é `Livre` ou a borda não foi achada: a de uma A4 — página com tamanho
    /// plausível em vez de 0 dpi.
    private const double PolegadasSupostas = 210 / 25.4;

    private static readonly (PapelDaFolha Papel, double LadoCurtoPol, double LadoLongoPol)[] Papeis =
    [
        (PapelDaFolha.A4, 210 / 25.4, 297 / 25.4),
        (PapelDaFolha.Carta, 8.5, 11),
        (PapelDaFolha.Oficio, 8.5, 14), // Ofício/Legal 216 × 356 mm
        (PapelDaFolha.A5, 148 / 25.4, 210 / 25.4),
    ];

    /// Só a detecção (a UI mostra os cantos para o usuário ajustar).
    public static DeteccaoDaFolha Detectar(PaginaCapturada pagina)
    {
        using var img = ParaBgr(pagina);
        var quad = DetectarQuadrilatero(img);
        return quad is null
            ? new DeteccaoDaFolha(CantosDoQuadro(img), false, img.Width, img.Height)
            : new DeteccaoDaFolha(ParaPontos(quad), true, img.Width, img.Height);
    }

    public static FolhaProcessada Processar(PaginaCapturada pagina, OpcoesDaFolha opcoes)
    {
        ArgumentNullException.ThrowIfNull(pagina);
        ArgumentNullException.ThrowIfNull(opcoes);
        int rotacao = NormalizarRotacao(opcoes.Rotacao);
        Point2f[]? manuais = opcoes.CantosManuais is null ? null : ValidarCantosManuais(opcoes.CantosManuais);

        using var img = ParaBgr(pagina);
        Point2f[]? quad = manuais ?? DetectarQuadrilatero(img);

        Mat folha;
        double dpi, angulo = 0;
        PapelDaFolha papel;
        IReadOnlyList<PontoDaFolha> cantos;
        if (quad is not null)
        {
            (folha, dpi, papel) = Retificar(img, quad, opcoes.PapelPreferido, manuais is null ? Recorte : 0);
            cantos = ParaPontos(quad);
        }
        else
        {
            // Borda não encontrada: quadro inteiro, sem encaixe; endireita pelo texto se ele estiver inclinado.
            folha = img.Clone();
            angulo = Endireitar(folha);
            papel = PapelDaFolha.Livre;
            dpi = Math.Min(folha.Width, folha.Height) / PolegadasSupostas;
            cantos = CantosDoQuadro(img);
        }

        int alvo = opcoes.Resolucao is >= ResolucaoMinima and <= ResolucaoMaxima ? opcoes.Resolucao : 0;
        double dpiNativo = dpi;
        // Revisão I4: ao AMPLIAR (Colorido / Tons de cinza), realce e nitidez rodam na resolução nativa e a folha é
        // reamostrada depois — a curva e a superfície do papel não ganham nada com pixels interpolados e o custo
        // (memória e tempo, vários Mats do tamanho cheio) cai pelo quadrado da escala. Reduzir: antes, como sempre. P&B
        // reamostra antes do limiar (a saída tem de continuar só 0/255).
        bool ampliarDepois = alvo > dpi && dpi > 0 && opcoes.Modo != ModoDeCor.PretoEBranco;
        if (alvo > 0 && !ampliarDepois) (folha, dpi) = Reamostrar(folha, dpi, alvo);

        Mat realcada;
        using (folha) realcada = Realcar(folha, opcoes.Modo, dpi, opcoes.Realce, opcoes.Nitidez);
        if (ampliarDepois) (realcada, dpi) = Reamostrar(realcada, dpi, alvo);
        using (realcada)
        using (var girada = Girar(realcada, rotacao))
        {
            var formato = opcoes.Modo switch
            {
                ModoDeCor.Colorido => FormatoDePixels.Bgr24,
                ModoDeCor.PretoEBranco => FormatoDePixels.PretoEBranco,
                _ => FormatoDePixels.Cinza8,
            };
            return new FolhaProcessada(Bytes(girada), formato, girada.Width, girada.Height, dpi, papel, cantos,
                BordaEncontrada: manuais is null && quad is not null, CantosManuais: manuais is not null, opcoes.Modo, angulo, dpiNativo);
        }
    }

    // ---- entrada --------------------------------------------------------------------------------------------------

    private static Mat ParaBgr(PaginaCapturada p)
    {
        if (p.Formato == FormatoDaImagem.Bgra32)
        {
            if (p.LarguraPx <= 0 || p.AlturaPx <= 0 || p.Stride < p.LarguraPx * 4 || p.Imagem.Length < (long)p.Stride * p.AlturaPx)
                throw new ArgumentException("Quadro da câmera incompleto.", nameof(p));
            // Revisão final (Minor 7): o Mat lê com o stride declarado (antes copiava Stride × Altura para um Mat de
            // Largura × 4 × Altura — estouro de memória nativa no dia em que o stride não for compacto).
            using var bgra = Mat.FromPixelData(p.AlturaPx, p.LarguraPx, MatType.CV_8UC4, p.Imagem, p.Stride);
            var bgr = new Mat();
            Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
            return bgr;
        }
        var dec = Cv2.ImDecode(p.Imagem, ImreadModes.Color);
        if (dec.Empty())
        {
            dec.Dispose();
            throw new ArgumentException("Imagem da câmera ilegível.", nameof(p));
        }
        return dec;
    }

    private static int NormalizarRotacao(int graus)
    {
        int r = ((graus % 360) + 360) % 360;
        if (r % 90 != 0) throw new ArgumentException("A rotação tem de ser múltiplo de 90°.", nameof(graus));
        return r;
    }

    private static Point2f[] ValidarCantosManuais(IReadOnlyList<PontoDaFolha> cantos)
    {
        if (cantos.Count != 4) throw new ArgumentException("São necessários exatamente 4 cantos.", nameof(cantos));
        var q = Ordenar(cantos.Select(c => new Point2f((float)c.X, (float)c.Y)).ToArray());
        if (Math.Abs(Cv2.ContourArea(q)) < 100) throw new ArgumentException("Os cantos não formam uma folha.", nameof(cantos));
        return q;
    }

    // ---- detecção -------------------------------------------------------------------------------------------------

    /// Borda da folha na imagem reduzida: duas estratégias (bordas de Canny; papel claro por Otsu), primeira que der
    /// um quadrilátero plausível vence. Cantos refinados sub-pixel na imagem cheia. `null` = folha não encontrada.
    private static Point2f[]? DetectarQuadrilatero(Mat img)
    {
        double escala = Math.Min(1.0, (double)LadoDaDeteccao / Math.Max(img.Width, img.Height));
        using var pequena = new Mat();
        if (escala < 1) Cv2.Resize(img, pequena, new Size(), escala, escala, InterpolationFlags.Area);
        else img.CopyTo(pequena);
        using var cinza = new Mat();
        Cv2.CvtColor(pequena, cinza, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(cinza, cinza, new Size(5, 5), 0);

        var quad = PorBordas(cinza) ?? PorPapelClaro(cinza);
        if (quad is null) return null;

        var cheio = Ordenar(quad.Select(p => new Point2f((float)(p.X / escala), (float)(p.Y / escala))).ToArray());
        using var g = new Mat();
        Cv2.CvtColor(img, g, ColorConversionCodes.BGR2GRAY);
        var refinados = (Point2f[])cheio.Clone();
        Cv2.CornerSubPix(g, refinados, new Size(11, 11), new Size(-1, -1),
            new TermCriteria(CriteriaTypes.Eps | CriteriaTypes.Count, 30, 0.1));
        // O refinamento só ajusta: um canto que "pulou" para outra quina (texto perto da borda) volta ao bruto.
        double limite = 0.01 * Math.Max(img.Width, img.Height);
        for (int i = 0; i < 4; i++)
            if (Distancia(refinados[i], cheio[i]) > limite) refinados[i] = cheio[i];
        return refinados;
    }

    private static Point2f[]? PorBordas(Mat cinza)
    {
        using var bordas = new Mat();
        Cv2.Canny(cinza, bordas, 40, 120);
        Cv2.Dilate(bordas, bordas, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3)));
        return MaiorQuadrilatero(bordas);
    }

    private static Point2f[]? PorPapelClaro(Mat cinza)
    {
        using var bin = new Mat();
        Cv2.Threshold(cinza, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        Cv2.MorphologyEx(bin, bin, MorphTypes.Close, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(15, 15)));
        Cv2.MorphologyEx(bin, bin, MorphTypes.Open, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 9)));
        return MaiorQuadrilatero(bin);
    }

    /// Maior contorno externo -> casca convexa -> polígono de 4 vértices (ou o retângulo mínimo, se o contorno já for
    /// retangular). Recusa: área < 15 % do quadro, quadrilátero colado no quadro inteiro (é a moldura, não uma folha),
    /// não convexo ou com ângulos absurdos.
    private static Point2f[]? MaiorQuadrilatero(Mat binaria)
    {
        Cv2.FindContours(binaria, out Point[][] contornos, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        double areaQuadro = (double)binaria.Width * binaria.Height;
        foreach (var c in contornos.OrderByDescending(x => Cv2.ContourArea(x)).Take(3))
        {
            double area = Cv2.ContourArea(c);
            if (area < 0.15 * areaQuadro) break;
            var casca = Cv2.ConvexHull(c);
            var ap = Cv2.ApproxPolyDP(casca, 0.02 * Cv2.ArcLength(casca, true), true);
            Point2f[] pts;
            if (ap.Length == 4) pts = ap.Select(p => new Point2f(p.X, p.Y)).ToArray();
            else
            {
                var r = Cv2.MinAreaRect(c);
                if (area / (r.Size.Width * r.Size.Height) < 0.85) continue; // não é retangular
                pts = r.Points();
            }
            var q = Ordenar(pts);
            if (Plausivel(q, binaria.Width, binaria.Height)) return q;
        }
        return null;
    }

    private static bool Plausivel(Point2f[] q, int w, int h)
    {
        double area = Math.Abs(Cv2.ContourArea(q));
        if (area < 0.15 * w * h || area > 0.97 * w * h) return false;
        if (!Cv2.IsContourConvex(q)) return false;
        // Um lado deitado sobre a borda do quadro = região cortada pela moldura (metade de um degradê do fundo, folha
        // saindo da foto), não uma folha inteira.
        double mx = 0.015 * w, my = 0.015 * h;
        bool Esq(Point2f p) => p.X < mx; bool Dir(Point2f p) => p.X > w - 1 - mx;
        bool Topo(Point2f p) => p.Y < my; bool Base(Point2f p) => p.Y > h - 1 - my;
        for (int i = 0; i < 4; i++)
        {
            Point2f a = q[i], b = q[(i + 1) % 4];
            if ((Esq(a) && Esq(b)) || (Dir(a) && Dir(b)) || (Topo(a) && Topo(b)) || (Base(a) && Base(b))) return false;
        }
        for (int i = 0; i < 4; i++)
        {
            Point2f a = q[(i + 3) % 4], b = q[i], c = q[(i + 1) % 4];
            double ang = Math.Abs(Angulo(a - b, c - b));
            if (ang < 45 || ang > 135) return false;
        }
        return true;
    }

    private static double Angulo(Point2f u, Point2f v) =>
        Math.Acos(Math.Clamp((u.X * v.X + u.Y * v.Y) / (Math.Sqrt(u.X * u.X + u.Y * u.Y) * Math.Sqrt(v.X * v.X + v.Y * v.Y) + 1e-9), -1, 1)) * 180 / Math.PI;

    /// TL, TR, BR, BL (soma mínima, diferença y−x mínima, soma máxima, diferença máxima).
    private static Point2f[] Ordenar(Point2f[] p) =>
    [
        p.OrderBy(q => q.X + q.Y).First(), p.OrderBy(q => q.Y - q.X).First(),
        p.OrderBy(q => q.X + q.Y).Last(), p.OrderBy(q => q.Y - q.X).Last(),
    ];

    // ---- perspectiva e papel --------------------------------------------------------------------------------------

    private static (Mat Folha, double Dpi, PapelDaFolha Papel) Retificar(Mat img, Point2f[] q, PapelDaFolha? preferido, double recorte)
    {
        double w = Math.Max(Distancia(q[0], q[1]), Distancia(q[3], q[2]));
        double h = Math.Max(Distancia(q[0], q[3]), Distancia(q[1], q[2]));
        bool paisagem = w > h;
        double curto = paisagem ? h : w, longo = paisagem ? w : h;
        var (papel, curtoPol, aspecto) = Encaixar(longo / curto, preferido);

        int W = (int)Math.Round(paisagem ? curto * aspecto : curto);
        int H = (int)Math.Round(paisagem ? curto : curto * aspecto);
        var destino = new[] { new Point2f(0, 0), new Point2f(W - 1, 0), new Point2f(W - 1, H - 1), new Point2f(0, H - 1) };
        using var M = Cv2.GetPerspectiveTransform(q, destino);
        using var o = new Mat();
        Cv2.WarpPerspective(img, o, M, new Size(W, H), InterpolationFlags.Cubic, BorderTypes.Replicate);
        int ix = (int)(W * recorte), iy = (int)(H * recorte);
        var folha = new Mat(o, new Rect(ix, iy, W - 2 * ix, H - 2 * iy)).Clone();
        return (folha, curto / curtoPol, papel);
    }

    /// Papel mais próximo dentro da tolerância (o preferido ganha o empate de proporção); senão `Livre` com o aspecto
    /// medido e a largura suposta de uma A4.
    private static (PapelDaFolha Papel, double CurtoPol, double Aspecto) Encaixar(double aspecto, PapelDaFolha? preferido)
    {
        var candidatos = Papeis
            .Select(p => (p.Papel, p.LadoCurtoPol, Aspecto: p.LadoLongoPol / p.LadoCurtoPol, Erro: Math.Abs(aspecto - p.LadoLongoPol / p.LadoCurtoPol) / (p.LadoLongoPol / p.LadoCurtoPol)))
            .Where(p => p.Erro < ToleranciaDoPapel)
            .ToList();
        // A5 tem a proporção da A4 (ambas √2, 0,3 % de diferença): pela foto não se distingue — só entra se o usuário
        // escolheu A5.
        if (preferido != PapelDaFolha.A5) candidatos.RemoveAll(c => c.Papel == PapelDaFolha.A5);
        if (candidatos.Count == 0) return (PapelDaFolha.Livre, PolegadasSupostas, aspecto);
        var escolhido = candidatos.FirstOrDefault(c => c.Papel == preferido);
        if (escolhido.Papel != preferido || preferido is null)
            escolhido = candidatos.OrderBy(c => c.Erro).ThenBy(c => Array.FindIndex(Papeis, p => p.Papel == c.Papel)).First();
        return (escolhido.Papel, escolhido.LadoCurtoPol, escolhido.Aspecto);
    }

    /// Leva a folha ao dpi `alvo` (Lanczos4 ao aumentar, Area ao reduzir) e devolve o dpi gravado. O tamanho físico
    /// (px ÷ dpi) não muda. Descarta a folha de entrada quando cria outra. Acima de <see cref="PixelsMaximos"/>, o dpi
    /// cai até caber.
    private static (Mat Folha, double Dpi) Reamostrar(Mat folha, double dpi, int alvo)
    {
        if (dpi <= 0) return (folha, dpi);
        double escala = alvo / dpi, dpiFinal = alvo;
        double pixels = (double)folha.Width * folha.Height * escala * escala;
        bool noTeto = pixels > PixelsMaximos;
        if (noTeto)
        {
            escala *= Math.Sqrt(PixelsMaximos / pixels);
            dpiFinal = dpi * escala;
        }
        // No teto, arredonda para BAIXO: o arredondamento comum passava do teto por alguns milhares de pixels.
        Func<double, double> arredondar = noTeto ? Math.Floor : Math.Round;
        int w = Math.Max(1, (int)arredondar(folha.Width * escala)), h = Math.Max(1, (int)arredondar(folha.Height * escala));
        if (w == folha.Width && h == folha.Height) return (folha, dpiFinal);
        var saida = new Mat();
        Cv2.Resize(folha, saida, new Size(w, h), 0, 0, escala > 1 ? InterpolationFlags.Lanczos4 : InterpolationFlags.Area);
        folha.Dispose();
        return (saida, dpiFinal);
    }

    // ---- endireitar (só quando a borda não foi achada) ------------------------------------------------------------

    /// Inclinação do texto pelo perfil de projeção (variância das somas das linhas numa versão binária reduzida): busca
    /// grossa em ±10° (1°) e fina (0,1°). Só gira se houver "tinta" de texto e o ganho for claro. Devolve o ângulo
    /// aplicado (graus, convenção do OpenCV: positivo = anti-horário).
    private static double Endireitar(Mat folha)
    {
        double escala = Math.Min(1.0, 800.0 / Math.Max(folha.Width, folha.Height));
        using var pequena = new Mat();
        Cv2.Resize(folha, pequena, new Size(), escala, escala, InterpolationFlags.Area);
        using var bin = new Mat();
        Cv2.CvtColor(pequena, bin, ColorConversionCodes.BGR2GRAY);
        Cv2.AdaptiveThreshold(bin, bin, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.BinaryInv, 25, 15);
        double tinta = Cv2.CountNonZero(bin) / (double)(bin.Width * bin.Height);
        if (tinta < 0.005 || tinta > 0.35) return 0;

        double Pontuar(double ang)
        {
            using var m = Cv2.GetRotationMatrix2D(new Point2f(bin.Width / 2f, bin.Height / 2f), ang, 1);
            using var r = new Mat();
            Cv2.WarpAffine(bin, r, m, bin.Size(), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            using var somas = new Mat();
            Cv2.Reduce(r, somas, ReduceDimension.Column, ReduceTypes.Sum, MatType.CV_64F);
            Cv2.MeanStdDev(somas, out _, out var desvio);
            return desvio.Val0 * desvio.Val0;
        }

        double melhor = 0, pontos = Pontuar(0), zero = pontos;
        for (double a = -10; a <= 10; a += 1)
        {
            double s = Pontuar(a);
            if (s > pontos) { pontos = s; melhor = a; }
        }
        double centro = melhor;
        for (double a = centro - 0.9; a <= centro + 0.9; a += 0.1)
        {
            double s = Pontuar(a);
            if (s > pontos) { pontos = s; melhor = a; }
        }
        melhor = Math.Round(melhor, 1);
        if (Math.Abs(melhor) < 0.3 || pontos < zero * 1.15) return 0;

        // As cunhas dos cantos (fora do quadro original) saem BRANCAS, a cor do papel. Com BorderTypes.Replicate elas
        // repetiam o pixel da borda e viravam faixas "esticadas" na beira esquerda/de baixo (teste real T7, C925e).
        using var rot = Cv2.GetRotationMatrix2D(new Point2f(folha.Width / 2f, folha.Height / 2f), melhor, 1);
        Cv2.WarpAffine(folha, folha, rot, folha.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(255));
        return melhor;
    }

    // ---- realce ---------------------------------------------------------------------------------------------------

    /// Colorido e Tons de cinza: cada canal dividido por uma superfície SUAVE do papel (quadrática, ajustada só nos
    /// pontos de papel) + contraste (papel a branco) — tira a sombra e neutraliza a dominante sem apagar preenchimentos
    /// (carimbo, logotipo, foto, bloco sólido), que uma divisão pelo fundo LOCAL "comeria" (o miolo de um bloco grande
    /// virava "papel escuro" e saía branco — só o contorno ficava). P&B: divisão pelo fundo local + limiar adaptativo
    /// gaussiano — áreas sólidas grandes viram contorno vazado (aceito: P&B é para texto).
    /// v2.21.0: `realce` escolhe a curva (Nenhum = sem aplainar) e `nitidez` passa a máscara de desfoque depois — só em
    /// Colorido e Tons de cinza (P&B ignora os dois).
    private static Mat Realcar(Mat bgr, ModoDeCor modo, double dpi, RealceDaFolha realce, NitidezDaFolha nitidez)
    {
        if (!Enum.IsDefined(realce)) realce = RealceDaFolha.Normal;
        if (modo == ModoDeCor.Colorido)
        {
            var cor = realce == RealceDaFolha.Nenhum ? bgr.Clone() : AplainarCor(bgr, Curva(realce));
            Afiar(cor, nitidez, dpi);
            return cor;
        }

        var cinza = new Mat();
        Cv2.CvtColor(bgr, cinza, ColorConversionCodes.BGR2GRAY);
        if (modo == ModoDeCor.TonsDeCinza)
        {
            if (realce != RealceDaFolha.Nenhum) AplainarSuave(cinza, Curva(realce));
            Afiar(cinza, nitidez, dpi);
            return cinza;
        }

        DividirPeloFundo(cinza);
        int bloco = Math.Max(15, (int)(dpi / 8) | 1);
        var pb = new Mat();
        Cv2.AdaptiveThreshold(cinza, pb, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, bloco, 15);
        cinza.Dispose();
        return pb;
    }

    /// Branco do papel: tudo acima deste nível (depois de dividir pelo fundo) vira 255; abaixo, esticado.
    private const int BrancoDoPapel = 230;

    private static readonly Lazy<Mat> CurvaDeContraste = new(() =>
    {
        var lut = new Mat(1, 256, MatType.CV_8UC1);
        var v = new byte[256];
        for (int i = 0; i < 256; i++) v[i] = (byte)Math.Min(255, (int)Math.Round(i * 255.0 / BrancoDoPapel));
        Marshal.Copy(v, 0, lut.Data, 256);
        return lut;
    });

    /// Suave: branco em 250 (cinza claro não satura) e gama 1,1 (meios-tons um pouco mais escuros, o traço não "lava").
    private static readonly Lazy<Mat> CurvaSuave = new(() => CriarCurva(i => 255 * Math.Pow(Math.Min(1.0, i / 250.0), 1.1)));

    /// Forte: branco em 215 e preto esticado (abaixo de 40 vira 0).
    private static readonly Lazy<Mat> CurvaForte = new(() => CriarCurva(i => (i - 40) * 255.0 / (215 - 40)));

    private static Mat CriarCurva(Func<int, double> f)
    {
        var lut = new Mat(1, 256, MatType.CV_8UC1);
        var v = new byte[256];
        for (int i = 0; i < 256; i++) v[i] = (byte)Math.Clamp((int)Math.Round(f(i)), 0, 255);
        Marshal.Copy(v, 0, lut.Data, 256);
        return lut;
    }

    private static Mat Curva(RealceDaFolha realce) => realce switch
    {
        RealceDaFolha.Suave => CurvaSuave.Value,
        RealceDaFolha.Forte => CurvaForte.Value,
        _ => CurvaDeContraste.Value,
    };

    /// Máscara de desfoque no lugar: saída = (1 + a)·img − a·desfoque(σ). σ proporcional ao dpi final (≈ 0,5 px a cada
    /// 100 dpi, mínimo 0,6) — o mesmo "raio físico" do traço em qualquer resolução.
    private static void Afiar(Mat img, NitidezDaFolha nitidez, double dpi)
    {
        double a = nitidez switch { NitidezDaFolha.Suave => 0.6, NitidezDaFolha.Forte => 1.2, _ => 0 };
        if (a <= 0) return;
        double sigma = Math.Max(0.6, dpi / 200.0);
        using var borrada = new Mat();
        Cv2.GaussianBlur(img, borrada, new Size(0, 0), sigma);
        Cv2.AddWeighted(img, 1 + a, borrada, -a, 0, img);
    }

    private static Mat AplainarCor(Mat bgr, Mat curva)
    {
        var canais = Cv2.Split(bgr);
        try
        {
            foreach (var c in canais) AplainarSuave(c, curva);
            var saida = new Mat();
            Cv2.Merge(canais, saida);
            return saida;
        }
        finally
        {
            foreach (var m in canais) m.Dispose();
        }
    }

    /// Um canal 8 bits, no lugar: ÷ superfície suave do papel (estimada numa cópia de ≤ 256 px, dilatada para tirar
    /// o texto) e curva de contraste.
    private static void AplainarSuave(Mat canal, Mat curva)
    {
        double esc = Math.Min(1.0, 256.0 / Math.Max(canal.Width, canal.Height));
        using var pequeno = new Mat();
        Cv2.Resize(canal, pequeno, new Size(Math.Max(8, (int)(canal.Width * esc)), Math.Max(8, (int)(canal.Height * esc))), 0, 0, InterpolationFlags.Area);
        Cv2.Dilate(pequeno, pequeno, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5))); // tira o texto
        using var sup = SuperficieDoPapel(pequeno);
        using var supCheia = new Mat();
        Cv2.Resize(sup, supCheia, canal.Size(), 0, 0, InterpolationFlags.Linear);
        Cv2.Max(supCheia, Scalar.All(1), supCheia);
        using var f = new Mat();
        canal.ConvertTo(f, MatType.CV_32F);
        Cv2.Divide(f, supCheia, f, 255);
        f.ConvertTo(canal, MatType.CV_8U); // satura em 255
        Cv2.LUT(canal, curva, canal);
    }

    /// Superfície quadrática (1, x, y, x², xy, y²) por mínimos quadrados, com recorte iterativo: pontos abaixo de 90 %
    /// do ajuste (tinta, preenchimentos) saem e o ajuste se refaz — sobra a iluminação do papel. Devolve CV_32F.
    private static Mat SuperficieDoPapel(Mat canal8u)
    {
        int w = canal8u.Width, h = canal8u.Height, n = w * h;
        var v = new byte[n];
        using (var cont = canal8u.Clone()) Marshal.Copy(cont.Data, v, 0, n);
        var usa = new bool[n];
        Array.Fill(usa, true);
        var coef = new double[6];
        Span<double> t = stackalloc double[6];
        for (int iter = 0; iter < 4; iter++)
        {
            var ata = new double[6, 6];
            var atb = new double[6];
            int usados = 0;
            for (int y = 0, i = 0; y < h; y++)
                for (int x = 0; x < w; x++, i++)
                {
                    if (!usa[i]) continue;
                    Termos(x, y, w, h, t);
                    for (int a = 0; a < 6; a++)
                    {
                        atb[a] += t[a] * v[i];
                        for (int b = a; b < 6; b++) ata[a, b] += t[a] * t[b];
                    }
                    usados++;
                }
            if (usados < 12) break;
            for (int a = 0; a < 6; a++) for (int b = 0; b < a; b++) ata[a, b] = ata[b, a];
            if (!Resolver(ata, atb, coef)) break;
            int mantidos = 0;
            for (int y = 0, i = 0; y < h; y++)
                for (int x = 0; x < w; x++, i++)
                {
                    Termos(x, y, w, h, t);
                    double fit = 0;
                    for (int a = 0; a < 6; a++) fit += coef[a] * t[a];
                    usa[i] = v[i] >= 0.9 * fit;
                    if (usa[i]) mantidos++;
                }
            if (mantidos < n / 10) break; // quase nada de papel: fica o último ajuste
        }
        var mapa = new float[n];
        for (int y = 0, i = 0; y < h; y++)
            for (int x = 0; x < w; x++, i++)
            {
                Termos(x, y, w, h, t);
                double fit = 0;
                for (int a = 0; a < 6; a++) fit += coef[a] * t[a];
                mapa[i] = (float)Math.Clamp(fit, 1, 255);
            }
        var saida = new Mat(h, w, MatType.CV_32FC1);
        Marshal.Copy(mapa, 0, saida.Data, n);
        return saida;
    }

    private static void Termos(int x, int y, int w, int h, Span<double> t)
    {
        double u = (double)x / w - 0.5, z = (double)y / h - 0.5;
        t[0] = 1; t[1] = u; t[2] = z; t[3] = u * u; t[4] = u * z; t[5] = z * z;
    }

    /// Eliminação de Gauss com pivô parcial (6×6). Falso = sistema singular.
    private static bool Resolver(double[,] a, double[] b, double[] x)
    {
        int n = b.Length;
        var m = (double[,])a.Clone();
        var r = (double[])b.Clone();
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            for (int i = c + 1; i < n; i++) if (Math.Abs(m[i, c]) > Math.Abs(m[piv, c])) piv = i;
            if (Math.Abs(m[piv, c]) < 1e-12) return false;
            if (piv != c)
            {
                for (int j = 0; j < n; j++) (m[c, j], m[piv, j]) = (m[piv, j], m[c, j]);
                (r[c], r[piv]) = (r[piv], r[c]);
            }
            for (int i = c + 1; i < n; i++)
            {
                double f = m[i, c] / m[c, c];
                for (int j = c; j < n; j++) m[i, j] -= f * m[c, j];
                r[i] -= f * r[c];
            }
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double s = r[i];
            for (int j = i + 1; j < n; j++) s -= m[i, j] * x[j];
            x[i] = s / m[i, i];
        }
        return true;
    }

    /// Fundo estimado (dilatação + mediana numa cópia a 1/4, que remove traços de texto e deixa a iluminação) e
    /// divisão por ele: papel ≈ 255 em toda a folha, sombra e dominante somem. Núcleo ≈ 1/25 do lado curto (remove
    /// traços e preenchimentos de até ~4 mm numa A4; acima disso, o miolo clareia — limite da técnica).
    private static void DividirPeloFundo(Mat canal)
    {
        const int reducao = 4;
        int k = Math.Max(31, Math.Min(canal.Width, canal.Height) / 25);
        int kp = Math.Max(3, (k / reducao) | 1);
        using var pequeno = new Mat();
        Cv2.Resize(canal, pequeno, new Size(Math.Max(1, canal.Width / reducao), Math.Max(1, canal.Height / reducao)), 0, 0, InterpolationFlags.Area);
        Cv2.Dilate(pequeno, pequeno, Cv2.GetStructuringElement(MorphShapes.Rect, new Size(kp, kp)));
        Cv2.MedianBlur(pequeno, pequeno, kp);
        using var fundo = new Mat();
        Cv2.Resize(pequeno, fundo, canal.Size(), 0, 0, InterpolationFlags.Linear);
        Cv2.Max(fundo, Scalar.All(1), fundo); // sem divisão por zero
        Cv2.Divide(canal, fundo, canal, 255);
    }

    // ---- saída ----------------------------------------------------------------------------------------------------

    private static Mat Girar(Mat m, int graus)
    {
        var saida = new Mat();
        switch (graus)
        {
            case 90: Cv2.Rotate(m, saida, RotateFlags.Rotate90Clockwise); break;
            case 180: Cv2.Rotate(m, saida, RotateFlags.Rotate180); break;
            case 270: Cv2.Rotate(m, saida, RotateFlags.Rotate90Counterclockwise); break;
            default: m.CopyTo(saida); break;
        }
        return saida;
    }

    private static byte[] Bytes(Mat m)
    {
        int linha = m.Cols * m.ElemSize(), linhas = m.Rows;
        var bytes = new byte[(long)linha * linhas];
        if (m.IsContinuous()) Marshal.Copy(m.Data, bytes, 0, bytes.Length);
        else
            for (int y = 0; y < linhas; y++) Marshal.Copy(m.Ptr(y), bytes, y * linha, linha);
        return bytes;
    }

    private static IReadOnlyList<PontoDaFolha> CantosDoQuadro(Mat img) =>
        [new(0, 0), new(img.Width - 1, 0), new(img.Width - 1, img.Height - 1), new(0, img.Height - 1)];

    private static IReadOnlyList<PontoDaFolha> ParaPontos(Point2f[] q) => q.Select(p => new PontoDaFolha(p.X, p.Y)).ToArray();

    private static double Distancia(Point2f a, Point2f b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
