namespace mPdf.App.Services.Digitalizacao;

// Digitalizar (Tarefa 2): modelo NEUTRO da captura — nenhum tipo WinRT cruza esta fronteira. O diálogo (T4), a
// montagem do PDF (T3) e o modo rápido (T6) só enxergam estes tipos; CameraWinRt/ScannerWinRt traduzem para cá.

/// De onde vem a página: câmera de documentos (UVC, principal) ou scanner WIA (secundária).
public enum TipoDeFonte { Camera, Scanner }

/// Origem do papel num scanner. Só as que o aparelho oferece aparecem nas capacidades.
public enum OrigemDoScanner { Vidro, Alimentador, AlimentadorFrenteEVerso }

/// Modo de cor pedido ao aparelho (padrão do produto: Tons de cinza).
public enum ModoDeCor { Colorido, TonsDeCinza, PretoEBranco }

/// Formato dos bytes de <see cref="PaginaCapturada.Imagem"/>. `Bgra32` = pixels crus (câmera; stride = largura × 4).
public enum FormatoDaImagem { Bgra32, Jpeg, Png, Bmp, Tiff, Gif, Desconhecido }

/// Uma página capturada, ainda sem processamento (borda/perspectiva/realce é a T3). `DpiX/DpiY` = 0 quando a fonte
/// não sabe a densidade (câmera: o DPI só existe depois de achar a folha e encaixá-la num tamanho de papel).
public sealed record PaginaCapturada(
    byte[] Imagem,
    FormatoDaImagem Formato,
    double DpiX,
    double DpiY,
    int LarguraPx,
    int AlturaPx,
    TipoDeFonte Fonte)
{
    public bool DpiConhecido => DpiX > 0 && DpiY > 0;

    /// Bytes por linha quando `Formato == Bgra32` (sempre compacto: largura × 4).
    public int Stride => LarguraPx * 4;
}

/// Um aparelho listado — listar NUNCA abre o aparelho (a câmera acenderia o LED só para ler capacidades).
public sealed record DispositivoDeDigitalizacao(string Id, string Nome, TipoDeFonte Tipo);

/// Capacidades de uma origem do scanner (vidro / alimentador / alimentador frente e verso).
public sealed record CapacidadesDaOrigem(
    OrigemDoScanner Origem,
    IReadOnlyList<ModoDeCor> Modos,
    ModoDeCor? ModoPadrao,
    double DpiMinimo,
    double DpiMaximo,
    IReadOnlyList<int> Resolucoes);

public sealed record CapacidadesDoScanner(IReadOnlyList<CapacidadesDaOrigem> Origens)
{
    public CapacidadesDaOrigem? Da(OrigemDoScanner origem) => Origens.FirstOrDefault(o => o.Origem == origem);
}

/// Um modo de vídeo da câmera (o "still" de uma webcam UVC comum é um quadro do stream — ver spike A §8.1).
public sealed record ModoDeVideo(int Largura, int Altura, double Fps, string Subtipo)
{
    public long Area => (long)Largura * Altura;
    public override string ToString() => $"{Largura}×{Altura} @ {Fps:0.#} fps ({Subtipo})";
}

/// Capacidades da câmera: todos os modos, o modo escolhido para a prévia e o modo da foto (resolução máxima).
public sealed record CapacidadesDaCamera(IReadOnlyList<ModoDeVideo> Modos, ModoDeVideo ModoPrevia, ModoDeVideo ModoFoto)
{
    /// Resoluções distintas (maior primeiro) — o que o diálogo mostra.
    public IReadOnlyList<(int Largura, int Altura)> Resolucoes =>
        Modos.Select(m => (m.Largura, m.Altura)).Distinct().OrderByDescending(r => (long)r.Largura * r.Altura).ToList();
}

/// Opções de uma digitalização/captura. A câmera ignora Origem/Dpi/MaximoDePaginas (o DPI dela é derivado na T3).
public sealed record OpcoesDeCaptura(
    OrigemDoScanner Origem = OrigemDoScanner.Vidro,
    ModoDeCor Modo = ModoDeCor.TonsDeCinza,
    int Dpi = 200,
    int MaximoDePaginas = 0);

public enum EtapaDaCaptura { Preparando, AguardandoImagem, TrocandoModo, Digitalizando, LendoPaginas, Concluida }

/// Progresso: `Paginas` = páginas já concluídas (o scanner informa por página).
public sealed record ProgressoDaCaptura(EtapaDaCaptura Etapa, int Paginas = 0);

/// Recebe um quadro da prévia (BGRA32 compacto). O span só vale DURANTE a chamada — quem precisa guardar copia
/// (o <see cref="PintorDePrevia"/> copia para o próprio buffer e descarta quadros enquanto a UI ainda pinta).
public delegate void ReceptorDeQuadro(ReadOnlySpan<byte> bgra, int largura, int altura);
