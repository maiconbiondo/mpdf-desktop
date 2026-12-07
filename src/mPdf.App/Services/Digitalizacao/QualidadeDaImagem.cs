using System.Globalization;

namespace mPdf.App.Services.Digitalizacao;

/// v2.21.0: as 4 opções de qualidade da imagem juntas (diálogo, Digitalização rápida, prévia do "Testar agora").
/// `Resolucao` = dpi final da câmera (0 = Original, a do encaixe). O padrão reproduz a v2.20.0. O AppConfig guarda texto
/// (os enums moram aqui): <see cref="De"/> tolera qualquer valor (desconhecido = padrão, nunca lança) e
/// <see cref="ParaTexto"/> grava null para os padrões.
public sealed record QualidadeDaImagem(
    int Resolucao = 0,
    RealceDaFolha Realce = RealceDaFolha.Normal,
    NitidezDaFolha Nitidez = NitidezDaFolha.Nenhuma,
    CompressaoDaPagina Compressao = CompressaoDaPagina.Normal)
{
    public static QualidadeDaImagem Padrao { get; } = new();

    /// As resoluções finais oferecidas (além de Original).
    public static IReadOnlyList<int> ResolucoesFinais { get; } = [200, 300, 400, 600];

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static QualidadeDaImagem De(int? resolucao, string? realce, string? nitidez, string? compressao) => new(
        resolucao is { } r && ResolucoesFinais.Contains(r) ? r : 0,
        Enumerado(realce, RealceDaFolha.Normal),
        Enumerado(nitidez, NitidezDaFolha.Nenhuma),
        Enumerado(compressao, CompressaoDaPagina.Normal));

    public (int? Resolucao, string? Realce, string? Nitidez, string? Compressao) ParaTexto() => (
        Resolucao > 0 ? Resolucao : null,
        Realce == RealceDaFolha.Normal ? null : Realce.ToString(),
        Nitidez == NitidezDaFolha.Nenhuma ? null : Nitidez.ToString(),
        Compressao == CompressaoDaPagina.Normal ? null : Compressao.ToString());

    /// As opções da folha com esta qualidade (o resto fica como veio).
    public OpcoesDaFolha Aplicar(OpcoesDaFolha o) =>
        o with { Resolucao = Resolucao, Realce = Realce, Nitidez = Nitidez, Compressao = Compressao };

    /// "≈ 450 KB" / "≈ 1,2 MB" / "≈ 12 MB" (base 1024, pt-BR).
    public static string TextoDoTamanho(long bytes)
    {
        double kb = Math.Max(0, bytes) / 1024.0;
        if (bytes > 0 && kb < 1) kb = 1; // "≈ 0 KB" para uma página que existe confunde
        if (kb < 1000) return $"≈ {Math.Round(kb, MidpointRounding.AwayFromZero).ToString("0", PtBr)} KB";
        double mb = kb / 1024.0;
        return mb < 10 ? $"≈ {mb.ToString("0.0", PtBr)} MB" : $"≈ {mb.ToString("0", PtBr)} MB";
    }

    private static T Enumerado<T>(string? texto, T padrao) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(texto) && !int.TryParse(texto, out _) && Enum.TryParse<T>(texto, true, out var v) && Enum.IsDefined(v)
            ? v : padrao;
}
