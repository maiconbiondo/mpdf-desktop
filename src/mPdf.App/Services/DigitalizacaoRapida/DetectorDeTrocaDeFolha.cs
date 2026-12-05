namespace mPdf.App.Services.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): captura automática do Lote — decide, quadro a quadro da prévia, QUANDO fotografar.
/// Mede a diferença média de luminância entre miniaturas 80×60 (protótipo do spike A §8.4):
///  - diferença &gt; <see cref="LimiarMovimento"/> = cena mudando (mão trocando a folha);
///  - diferença &lt; <see cref="LimiarParado"/> (2,25 — o ruído da webcam parada mediu p99 1,53, então 1,5 era apertado)
///    por <see cref="Assentamento"/> = cena parada de novo → dispara;
///  - e só dispara se a cena parada for DIFERENTE da última folha capturada (&gt; <see cref="LimiarFolhaNova"/>) —
///    tirar a mão e devolver a mesma folha não gera página repetida. Essa comparação usa a diferença NORMALIZADA
///    (<see cref="DiferencaNormalizada"/>: média e contraste igualados) — revisão final I7: depois da foto a câmera volta
///    do modo máximo e a exposição automática reassenta noutro nível; a mesma folha 8 tons mais clara não é folha nova.
/// A 1ª folha do lote é capturada assim que a cena fica parada (sem exigir movimento antes: o usuário clica com a folha
/// já no lugar). Depois de um disparo o detector espera a confirmação (<see cref="ConfirmarCaptura"/>) ou a falha
/// (<see cref="CapturaFalhou"/>) — nunca dispara duas vezes para a mesma cena. Puro: o tempo vem de fora (testável com
/// uma sequência sintética de quadros).
public sealed class DetectorDeTrocaDeFolha
{
    public const int Largura = 80, Altura = 60;

    public static readonly TimeSpan Assentamento = TimeSpan.FromMilliseconds(800);

    public const double LimiarParado = 2.25;

    public DetectorDeTrocaDeFolha(SensibilidadeDoLote sensibilidade = SensibilidadeDoLote.Normal)
    {
        (LimiarMovimento, LimiarFolhaNova) = sensibilidade switch
        {
            SensibilidadeDoLote.Baixa => (12.0, 10.0),
            SensibilidadeDoLote.Alta => (5.0, 3.0),
            _ => (8.0, 6.0),
        };
    }

    public double LimiarMovimento { get; }

    public double LimiarFolhaNova { get; }

    /// Aguardando o resultado de um disparo (a foto em curso).
    public bool AguardandoCaptura { get; private set; }

    public int Capturas { get; private set; }

    private byte[]? _anterior, _ultimaCapturada, _candidata;
    private bool _emMovimento;
    private TimeSpan? _paradoDesde;

    /// Um quadro novo (miniatura <see cref="Largura"/>×<see cref="Altura"/>). True = fotografar agora.
    public bool Alimentar(byte[] miniatura, TimeSpan instante)
    {
        ArgumentNullException.ThrowIfNull(miniatura);
        if (miniatura.Length != Largura * Altura) throw new ArgumentException("Miniatura com tamanho errado.", nameof(miniatura));
        var anterior = _anterior;
        _anterior = miniatura;
        if (AguardandoCaptura) return false;
        if (anterior is null) { _paradoDesde = instante; return false; }

        double d = Diferenca(anterior, miniatura);
        if (d > LimiarMovimento) { _emMovimento = true; _paradoDesde = null; return false; }
        if (d >= LimiarParado) { _paradoDesde = null; return false; }

        _paradoDesde ??= instante;
        if (instante - _paradoDesde.Value < Assentamento) return false;

        bool primeira = _ultimaCapturada is null;
        if (!primeira && !_emMovimento) return false;
        if (!primeira && DiferencaNormalizada(_ultimaCapturada!, miniatura) < LimiarFolhaNova)
        {
            _emMovimento = false; // a mesma folha voltou: espera o próximo movimento
            return false;
        }
        _emMovimento = false;
        _candidata = miniatura;
        AguardandoCaptura = true;
        return true;
    }

    /// A foto do último disparo entrou no lote: essa cena vira a referência de "folha já capturada".
    public void ConfirmarCaptura()
    {
        if (!AguardandoCaptura) return;
        _ultimaCapturada = _candidata;
        _candidata = null;
        AguardandoCaptura = false;
        _paradoDesde = null;
        Capturas++;
    }

    /// A foto falhou: volta a procurar (a mesma cena pode disparar de novo quando ficar parada).
    public void CapturaFalhou()
    {
        if (!AguardandoCaptura) return;
        _candidata = null;
        AguardandoCaptura = false;
        _paradoDesde = null;
        if (_ultimaCapturada is not null) _emMovimento = true;
    }

    /// Diferença média absoluta (0..255) entre duas miniaturas do mesmo tamanho.
    public static double Diferenca(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Miniaturas de tamanhos diferentes.");
        long soma = 0;
        for (int i = 0; i < a.Length; i++) soma += Math.Abs(a[i] - b[i]);
        return a.Length == 0 ? 0 : (double)soma / a.Length;
    }

    /// Diferença média absoluta depois de levar `b` à média e ao desvio-padrão de `a` (ganho e deslocamento globais da
    /// exposição automática somem; a estrutura da folha fica). Em níveis de cinza de `a`. Cena lisa (desvio ~0) = só a
    /// média é igualada.
    public static double DiferencaNormalizada(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) throw new ArgumentException("Miniaturas de tamanhos diferentes.");
        if (a.Length == 0) return 0;
        var (ma, da) = MediaEDesvio(a);
        var (mb, db) = MediaEDesvio(b);
        double escala = da < 0.5 || db < 0.5 ? 1.0 : da / db;
        double soma = 0;
        for (int i = 0; i < a.Length; i++) soma += Math.Abs(a[i] - ((b[i] - mb) * escala + ma));
        return soma / a.Length;
    }

    private static (double Media, double Desvio) MediaEDesvio(byte[] v)
    {
        double s = 0, s2 = 0;
        foreach (var x in v) { s += x; s2 += (double)x * x; }
        double m = s / v.Length;
        return (m, Math.Sqrt(Math.Max(0, s2 / v.Length - m * m)));
    }

    /// Miniatura de luminância 80×60 de um quadro BGRA (média de até 4×4 amostras por célula — barato o bastante para
    /// rodar em todo quadro da prévia, na thread do Media Foundation).
    public static byte[] Miniatura(ReadOnlySpan<byte> bgra, int largura, int altura)
    {
        if (largura <= 0 || altura <= 0 || bgra.Length < (long)largura * altura * 4)
            throw new ArgumentException("Quadro BGRA inválido.");
        var m = new byte[Largura * Altura];
        int stride = largura * 4;
        for (int cy = 0; cy < Altura; cy++)
        {
            int y0 = cy * altura / Altura, y1 = Math.Max(y0 + 1, (cy + 1) * altura / Altura);
            int py = Math.Max(1, (y1 - y0) / 4);
            for (int cx = 0; cx < Largura; cx++)
            {
                int x0 = cx * largura / Largura, x1 = Math.Max(x0 + 1, (cx + 1) * largura / Largura);
                int px = Math.Max(1, (x1 - x0) / 4);
                long soma = 0; int n = 0;
                for (int y = y0; y < y1 && y < altura; y += py)
                {
                    int linha = y * stride;
                    for (int x = x0; x < x1 && x < largura; x += px)
                    {
                        int i = linha + x * 4;
                        soma += (bgra[i + 2] * 299 + bgra[i + 1] * 587 + bgra[i] * 114) / 1000;
                        n++;
                    }
                }
                m[cy * Largura + cx] = (byte)(n == 0 ? 0 : soma / n);
            }
        }
        return m;
    }
}
