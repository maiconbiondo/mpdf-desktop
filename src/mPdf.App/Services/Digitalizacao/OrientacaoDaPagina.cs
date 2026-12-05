using System.Runtime.InteropServices;
using mPdf.Ocr;
using OpenCvSharp;

namespace mPdf.App.Services.Digitalizacao;

/// Quanto girar (graus, horário, múltiplo de 90) uma página já codificada para o texto ficar de pé. 0 = deixar como está.
/// Pode lançar (quem chama trata: a página segue como está); cancelamento = `OperationCanceledException`.
public interface IOrientadorDePagina
{
    int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct);
}

/// Digitalizar (achado do teste no aparelho real): câmera de lado = página deitada, e o OCR não detecta giros de
/// 90/180/270 — sai lixo. Regra PURA de pontuação/escolha (testável sem motor): roda o OCR na página em 0/90/180/270 e
/// fica com o giro de mais letras em palavras "de verdade" — só gira com margem clara sobre 0° (página certa ou sem
/// texto NUNCA gira).
public static class OrientacaoDaPagina
{
    /// Giros tentados, na ordem (0 primeiro: com texto farto em pé, os outros nem rodam).
    public static readonly int[] Rotacoes = [0, 90, 270, 180];

    /// Palavra conta só com confiança do Tesseract (0–100) a partir daqui — o lixo de texto deitado vem baixo.
    public const float ConfiancaMinima = 50;

    /// O giro vencedor precisa de pelo menos isto de letras (≈ 8 palavras) — uma foto sem texto não gira por acaso.
    public const int MinimoDeLetras = 40;

    /// … e de pelo menos `Margem` × a pontuação de 0°.
    public const double Margem = 2.0;

    /// Com isto de letras já em 0°, a página está de pé — poupa as outras 3 passadas do OCR. Também é o "confiante" de um
    /// giro: uma passada girada que chega aqui (e tem a `Margem` sobre 0°) encerra a busca (revisão I4: página deitada
    /// roda 2 ou 3 passadas, não 4).
    public const int BastaEmZero = 300;

    /// O vencedor ainda precisa de pelo menos isto × a pontuação do 2º melhor giro (revisão M3: 150 contra 149 não decide).
    public const double MargemSobreOSegundo = 1.5;

    private const string Vogais = "aeiouyáéíóúâêôãõàü";

    /// Letras das palavras plausíveis: ≥ 3 letras, ≥ 70 % do token em letras, com vogal, confiança ≥ `ConfiancaMinima` e
    /// caixa DEITADA (mais larga que alta). A caixa é o que separa 0° de 90°: o Tesseract lê linhas verticais sozinho
    /// (a página de lado sai com o MESMO texto em 0° e em 90°, medido) — mas aí as caixas das palavras ficam em pé.
    public static int Pontuar(OcrEngineResult resultado)
    {
        ArgumentNullException.ThrowIfNull(resultado);
        int total = 0;
        foreach (var w in resultado.Words)
        {
            if (w.Confidence < ConfiancaMinima || string.IsNullOrWhiteSpace(w.Text) || w.WidthPx <= w.HeightPx) continue;
            string t = w.Text.Trim();
            int letras = 0;
            bool vogal = false;
            foreach (char c in t)
            {
                if (!char.IsLetter(c)) continue;
                letras++;
                if (Vogais.Contains(char.ToLowerInvariant(c))) vogal = true;
            }
            if (letras < 3 || !vogal || letras * 10 < t.Length * 7) continue;
            total += letras;
        }
        return total;
    }

    /// Já deu para decidir só com 0°?
    public static bool BastaAPrimeira(int pontosEmZero) => pontosEmZero >= BastaEmZero;

    /// Uma passada girada já decide sozinha? Texto farto (≥ `BastaEmZero`) e margem clara sobre 0° (as mesmas regras de
    /// <see cref="Escolher"/>).
    public static bool BastaAGirada(int pontosGirada, int pontosEmZero) =>
        pontosGirada >= BastaEmZero && pontosGirada >= Margem * pontosEmZero && pontosGirada - pontosEmZero >= MinimoDeLetras;

    /// Ordem das passadas: 0° sempre primeiro; depois o giro que venceu a página anterior (câmera de lado = o lote
    /// inteiro deitado do mesmo jeito — revisão I4), depois os demais.
    public static IReadOnlyList<int> OrdemDasPassadas(int giroAnterior)
    {
        int g = ((giroAnterior % 360) + 360) % 360;
        if (g == 0 || !Rotacoes.Contains(g)) return Rotacoes;
        return [0, g, .. Rotacoes.Where(r => r != 0 && r != g)];
    }

    /// O giro a aplicar (0 na dúvida: giros próximos entre si, pouco texto, margem curta sobre 0°).
    public static int Escolher(IReadOnlyDictionary<int, int> pontos)
    {
        ArgumentNullException.ThrowIfNull(pontos);
        int zero = pontos.TryGetValue(0, out var z) ? z : 0;
        var outros = pontos.Where(p => p.Key % 360 != 0).OrderByDescending(p => p.Value).ToList();
        if (outros.Count == 0) return 0;
        var melhor = outros[0];
        if (melhor.Value < MinimoDeLetras || melhor.Value < Margem * zero || melhor.Value - zero < MinimoDeLetras) return 0;
        if (outros.Count > 1 && melhor.Value < MargemSobreOSegundo * outros[1].Value) return 0;
        return ((melhor.Key % 360) + 360) % 360;
    }
}

/// Produção: decodifica a página, reduz (lado maior ≤ `LadoMaximo`) e pontua cada giro com o motor de OCR. O motor é
/// emprestado (`motor`) ou próprio (Tesseract, criado no 1º uso e liberado no Dispose). Motor que não cria (tessdata
/// ausente) = não orienta mais nada (lança uma vez; as próximas páginas devolvem 0).
public sealed class OrientadorPorOcr : IOrientadorDePagina, IDisposable
{
    /// Lado maior da cópia reduzida que vai ao OCR (4 passadas por página: o custo cabe).
    public const int LadoMaximo = 1600;

    private readonly Func<IOcrEngine>? _emprestado;
    private readonly Func<IOcrEngine> _criarProprio;
    private IOcrEngine? _proprio;
    private bool _motorFalhou;
    private int _giroAnterior; // o último giro ≠ 0 que venceu nesta montagem (tentado logo depois de 0°)

    public OrientadorPorOcr(Func<IOcrEngine>? motor = null, Func<IOcrEngine>? motorProprio = null)
    {
        _emprestado = motor;
        _criarProprio = motorProprio ?? (() => new TesseractOcrEngine());
    }

    public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pagina);
        ct.ThrowIfCancellationRequested();
        if (_motorFalhou) return 0;
        using var cinza = Cv2.ImDecode(pagina.Imagem, ImreadModes.Grayscale);
        if (cinza.Empty()) return 0;
        using var reduzida = Reduzir(cinza);
        var motor = Motor();
        var pontos = new Dictionary<int, int>();
        foreach (int r in OrientacaoDaPagina.OrdemDasPassadas(_giroAnterior))
        {
            ct.ThrowIfCancellationRequested();
            using var girada = Girar(reduzida, r);
            using var bgra = new Mat();
            Cv2.CvtColor(girada, bgra, ColorConversionCodes.GRAY2BGRA);
            var bytes = new byte[(long)bgra.Width * bgra.Height * 4];
            Marshal.Copy(bgra.Data, bytes, 0, bytes.Length); // Mat novo do CvtColor: contínuo
            pontos[r] = OrientacaoDaPagina.Pontuar(motor.Recognize(bytes, bgra.Width, bgra.Height, ServicoDeOcr.Idiomas));
            if (r == 0 && OrientacaoDaPagina.BastaAPrimeira(pontos[0])) return 0;
            if (r != 0 && OrientacaoDaPagina.BastaAGirada(pontos[r], pontos[0])) return Lembrar(r);
        }
        ct.ThrowIfCancellationRequested();
        return Lembrar(OrientacaoDaPagina.Escolher(pontos));
    }

    private int Lembrar(int giro)
    {
        if (giro != 0) _giroAnterior = giro;
        return giro;
    }

    private IOcrEngine Motor()
    {
        if (_emprestado is not null) return _emprestado();
        if (_proprio is not null) return _proprio;
        try { return _proprio = _criarProprio(); }
        catch { _motorFalhou = true; throw; }
    }

    private static Mat Reduzir(Mat m)
    {
        int lado = Math.Max(m.Width, m.Height);
        if (lado <= LadoMaximo) return m.Clone();
        double f = (double)LadoMaximo / lado;
        var saida = new Mat();
        Cv2.Resize(m, saida, new Size(Math.Max(1, (int)Math.Round(m.Width * f)), Math.Max(1, (int)Math.Round(m.Height * f))),
            0, 0, InterpolationFlags.Area);
        return saida;
    }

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

    public void Dispose()
    {
        (_proprio as IDisposable)?.Dispose();
        _proprio = null;
    }
}
