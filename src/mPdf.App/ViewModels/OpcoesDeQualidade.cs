using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.ViewModels;

/// v2.21.0: os itens (pt-BR) dos seletores da seção "Qualidade da imagem" — o diálogo Digitalizar, a aba Digitalização
/// das Configurações e a prévia do "Testar agora" mostram as mesmas listas.
public static class OpcoesDeQualidade
{
    public const string DicaSoCamera = "Resolução final, realce e nitidez valem para a câmera; o scanner já digitaliza na resolução pedida.";
    public const string DicaPretoEBranco = "Em preto e branco, o realce e a nitidez não se aplicam (o limiar tem tratamento próprio).";

    public static IReadOnlyList<OpcaoDoDigitalizar<int>> Resolucoes { get; } =
    [
        new(0, "Original (a da câmera)"),
        new(200, "200 dpi"),
        new(300, "300 dpi"),
        new(400, "400 dpi"),
        new(600, "600 dpi"),
    ];

    public static IReadOnlyList<OpcaoDoDigitalizar<CompressaoDaPagina>> Compressoes { get; } =
    [
        new(CompressaoDaPagina.Economica, "Econômica (menor)"),
        new(CompressaoDaPagina.Normal, "Normal"),
        new(CompressaoDaPagina.Alta, "Alta (mais detalhe)"),
        new(CompressaoDaPagina.SemPerdas, "Sem perdas (maior)"),
    ];

    public static IReadOnlyList<OpcaoDoDigitalizar<RealceDaFolha>> Realces { get; } =
    [
        new(RealceDaFolha.Nenhum, "Nenhum (foto como veio)"),
        new(RealceDaFolha.Suave, "Suave"),
        new(RealceDaFolha.Normal, "Normal"),
        new(RealceDaFolha.Forte, "Forte"),
    ];

    public static IReadOnlyList<OpcaoDoDigitalizar<NitidezDaFolha>> Nitidezes { get; } =
    [
        new(NitidezDaFolha.Nenhuma, "Nenhuma"),
        new(NitidezDaFolha.Suave, "Suave"),
        new(NitidezDaFolha.Forte, "Forte"),
    ];
}
