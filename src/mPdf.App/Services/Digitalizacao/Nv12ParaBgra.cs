namespace mPdf.App.Services.Digitalizacao;

/// NV12 -> BGRA32 (alfa 255). Sem pedir subtipo ao `MediaFrameReader`, o Media Foundation decodifica o MJPG da
/// câmera e entrega NV12 (spike A §8.1, Gotcha 1) — esta conversão substitui o `SoftwareBitmap.Convert` por quadro e
/// escreve direto no buffer reaproveitado da prévia/foto.
///
/// Matriz BT.601 de faixa limitada (Y 16..235, UV 16..240) em ponto fixo — é a que o `SoftwareBitmap.Convert` do
/// Windows usa (medido: diferença ≤ 1 nível por canal com croma constante; ver Nv12ParaBgraTests). O croma é por
/// bloco 2×2, sem interpolar (o Windows interpola; a diferença só aparece em bordas de cor de 1 px, irrelevante para
/// documentos).
///
/// Layout esperado: plano Y com `strideY` bytes por linha × altura, seguido do plano UV entrelaçado com o MESMO
/// stride × altura/2 (é o que `SoftwareBitmap.CopyToBuffer` entrega, com stride = largura).
public static class Nv12ParaBgra
{
    public static int TamanhoNv12(int largura, int altura, int strideY) => strideY * altura + strideY * (altura / 2);

    public static void Converter(byte[] nv12, int largura, int altura, int strideY, byte[] bgra)
    {
        Validar(nv12.Length, largura, altura, strideY, bgra.Length);
        // Paralelo por pares de linhas (cada par compartilha uma linha UV); abaixo de 256 linhas o sequencial é mais
        // barato que o agendamento.
        if (altura < 256) { Linhas(nv12, largura, altura, strideY, bgra, 0, altura / 2); return; }
        Parallel.For(0, altura / 2, par => Linhas(nv12, largura, altura, strideY, bgra, par, par + 1));
    }

    /// Mesmo resultado, sem paralelismo (usado no teste de equivalência).
    public static void ConverterSequencial(ReadOnlySpan<byte> nv12, int largura, int altura, int strideY, Span<byte> bgra)
    {
        Validar(nv12.Length, largura, altura, strideY, bgra.Length);
        Linhas(nv12, largura, altura, strideY, bgra, 0, altura / 2);
    }

    private static void Validar(int lenSrc, int largura, int altura, int strideY, int lenDst)
    {
        if (largura <= 0 || altura <= 0 || (largura & 1) != 0 || (altura & 1) != 0)
            throw new ArgumentException("NV12 exige largura e altura pares e positivas.");
        if (strideY < largura) throw new ArgumentException("Stride menor que a largura.", nameof(strideY));
        if (lenSrc < TamanhoNv12(largura, altura, strideY)) throw new ArgumentException("Buffer NV12 curto.");
        if (lenDst < largura * altura * 4) throw new ArgumentException("Buffer BGRA curto.");
    }

    private static void Linhas(ReadOnlySpan<byte> src, int w, int h, int stride, Span<byte> dst, int parInicial, int parFinal)
    {
        int baseUv = stride * h;
        for (int par = parInicial; par < parFinal; par++)
        {
            int linhaUv = baseUv + par * stride;
            for (int k = 0; k < 2; k++)
            {
                int y = par * 2 + k;
                int linhaY = y * stride;
                int saida = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int c = src[linhaY + x] - 16;
                    int iuv = linhaUv + (x & ~1);
                    int d = src[iuv] - 128;
                    int e = src[iuv + 1] - 128;
                    int c298 = 298 * c + 128;
                    int o = saida + x * 4;
                    dst[o] = Sat((c298 + 516 * d) >> 8);
                    dst[o + 1] = Sat((c298 - 100 * d - 208 * e) >> 8);
                    dst[o + 2] = Sat((c298 + 409 * e) >> 8);
                    dst[o + 3] = 255;
                }
            }
        }
    }

    private static byte Sat(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}

/// Escolha dos modos de vídeo (spike A §8.1): prévia fluida até 1080p (a resolução máxima de webcams/câmeras em haste
/// costuma ter 2–10 fps — prévia nela trava), foto na maior área.
public static class EscolhaDeModoDeVideo
{
    private const double FpsFluido = 24;
    private const long AreaMaximaDaPrevia = 1920L * 1080;

    /// Comprimido/NV12 antes de YUY2 (YUY2 cru satura o USB e derruba o fps).
    private static int PesoDoSubtipo(string subtipo) => subtipo.ToUpperInvariant() switch
    {
        "MJPG" => 0,
        "NV12" => 1,
        "YUY2" => 3,
        _ => 2,
    };

    public static ModoDeVideo Previa(IReadOnlyList<ModoDeVideo> modos)
    {
        if (modos.Count == 0) throw SemModos();
        var fluidos = modos.Where(m => m.Fps >= FpsFluido - 0.5 && m.Area <= AreaMaximaDaPrevia).ToList();
        if (fluidos.Count > 0)
            return fluidos.OrderByDescending(m => m.Area).ThenBy(m => PesoDoSubtipo(m.Subtipo)).ThenByDescending(m => m.Fps).First();
        // Nenhum modo fluido: o mais rápido (até 1080p se houver), depois o maior.
        var candidatos = modos.Where(m => m.Area <= AreaMaximaDaPrevia).ToList();
        if (candidatos.Count == 0) candidatos = modos.ToList();
        return candidatos.OrderByDescending(m => m.Fps).ThenByDescending(m => m.Area).ThenBy(m => PesoDoSubtipo(m.Subtipo)).First();
    }

    public static ModoDeVideo Foto(IReadOnlyList<ModoDeVideo> modos)
    {
        if (modos.Count == 0) throw SemModos();
        return modos.OrderByDescending(m => m.Area).ThenByDescending(m => m.Fps).ThenBy(m => PesoDoSubtipo(m.Subtipo)).First();
    }

    private static DigitalizacaoException SemModos() =>
        TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera);
}

/// Resoluções que o diálogo oferece para um scanner: as padrão do produto dentro da faixa do aparelho.
public static class ResolucoesDoScanner
{
    public static readonly int[] Padrao = [150, 200, 300, 600];

    public static IReadOnlyList<int> Oferecidas(double minimo, double maximo)
    {
        if (maximo <= 0 || maximo < minimo) return [];
        var dentro = Padrao.Where(r => r >= minimo && r <= maximo).ToList();
        return dentro.Count > 0 ? dentro : [(int)Math.Round(maximo)];
    }
}
