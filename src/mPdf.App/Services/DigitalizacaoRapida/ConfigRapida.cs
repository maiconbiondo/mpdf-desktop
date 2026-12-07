using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// O que um clique no ícone da bandeja (ou o atalho global) faz.
public enum ComportamentoDoClique
{
    /// 1 clique = 1 PDF de 1 página (câmera) / de uma digitalização (scanner). Padrão aprovado.
    UmClique,
    /// 1º clique liga a câmera e captura sozinho a cada folha nova; 2º clique finaliza num PDF só.
    Lote,
}

/// Sensibilidade da captura automática do Lote — quanto a cena precisa mudar para contar como "folha nova".
public enum SensibilidadeDoLote { Baixa, Normal, Alta }

/// "Girar a página" da Digitalização rápida (T7). `Automatico` = pelo texto (OrientadorPorOcr), só quando o OCR está
/// ligado — sem OCR equivale a não girar. Os demais são um giro FIXO (suporte de câmera fixo), aplicado como o giro do
/// usuário: a página sai em pé no PDF e a orientação automática é pulada (como uma página girada à mão no diálogo).
/// Mesma convenção do Girar do diálogo: Direita = 90° no sentido horário.
public enum GiroDaPagina { Automatico, NaoGirar, Direita, MeiaVolta, Esquerda }

/// Digitalizar (Tarefa 6): as opções da Digitalização rápida já TIPADAS (o AppConfig guarda texto, ver
/// <see cref="OpcoesDigitalizacaoRapida"/>). Valor desconhecido/vazio = padrão, nunca lança. `ParaOpcoes` grava null
/// para os padrões — assim a pasta padrão acompanha a pasta Documentos do usuário (redirecionada, OneDrive) em vez de
/// congelar o caminho do dia em que ele abriu a aba.
public sealed record ConfigRapida(
    string? DispositivoId,
    ModoDeCor Modo,
    int Dpi,
    OrigemDoScanner Origem,
    PapelEscolhido Papel,
    bool Ocr,
    string Pasta,
    string PadraoNome,
    ComportamentoDoClique Clique,
    bool IniciarComWindows,
    AtalhoTeclado? Atalho,
    SensibilidadeDoLote Sensibilidade,
    GiroDaPagina Giro = GiroDaPagina.Automatico)
{
    public const string PadraoNomePadrao = "Digitalização {data} {hora}";

    /// v2.21.0: resolução final, realce, nitidez e compressão (padrão = `QualidadeDaImagem.Padrao`). Propriedade `init` (não posicional)
    /// para nenhum construtor existente quebrar; entra na igualdade do record (o "Salvar" da aba vê a alteração).
    public QualidadeDaImagem Qualidade { get; init => field = value ?? QualidadeDaImagem.Padrao; } = QualidadeDaImagem.Padrao;

    private static string Documentos => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// Documentos\Digitalizações — criada no 1º uso.
    public static string PastaPadrao => Path.Combine(Documentos, "Digitalizações");

    /// Documentos\mPDF\Digitalizações — para onde vai o PDF quando a pasta escolhida falha (não existe, sem acesso).
    public static string PastaReserva => Path.Combine(Documentos, "mPDF", "Digitalizações");

    /// Só vale para o scanner (a câmera deriva o DPI do encaixe no papel). 0 = padrão do modo: 300 em P&B, 200 no resto.
    public int DpiEfetivo => Dpi > 0 ? Dpi : Modo == ModoDeCor.PretoEBranco ? 300 : 200;

    /// Papel preferido para o processamento da foto (câmera). Automático = null (o processador encaixa sozinho).
    public PapelDaFolha? PapelPreferido => Papel switch
    {
        PapelEscolhido.A4 => PapelDaFolha.A4,
        PapelEscolhido.Carta => PapelDaFolha.Carta,
        PapelEscolhido.Oficio => PapelDaFolha.Oficio,
        _ => null,
    };

    /// Graus (horário) do giro fixo; Automático e Não girar = 0.
    public int GrausFixos => Giro switch
    {
        GiroDaPagina.Direita => 90,
        GiroDaPagina.MeiaVolta => 180,
        GiroDaPagina.Esquerda => 270,
        _ => 0,
    };

    /// Como uma captura vira página do PDF com esta config (bandeja, lote e a prévia do "Testar agora" — um lugar só).
    /// Giro fixo = `Rotacao` do usuário + `OrientacaoAutomatica = false`.
    public PaginaParaMontar ParaMontar(PaginaCapturada captura) =>
        new(captura, Qualidade.Aplicar(new OpcoesDaFolha(Modo, GrausFixos, null, PapelPreferido)), OrientacaoAutomatica: Giro == GiroDaPagina.Automatico);

    public static ConfigRapida Padrao => De(new OpcoesDigitalizacaoRapida());

    public static ConfigRapida De(OpcoesDigitalizacaoRapida o)
    {
        ArgumentNullException.ThrowIfNull(o);
        AtalhoTeclado? atalho = o.Atalho switch
        {
            null => AtalhoTeclado.Padrao,
            "" => null,
            var t => AtalhoTeclado.TryParse(t, out var a) ? a : AtalhoTeclado.Padrao,
        };
        return new ConfigRapida(
            string.IsNullOrWhiteSpace(o.DispositivoId) ? null : o.DispositivoId,
            Enumerado(o.Modo, ModoDeCor.TonsDeCinza),
            o.Dpi > 0 ? o.Dpi : 0,
            Enumerado(o.Origem, OrigemDoScanner.Vidro),
            Enumerado(o.Papel, PapelEscolhido.Automatico),
            o.Ocr,
            string.IsNullOrWhiteSpace(o.Pasta) ? PastaPadrao : o.Pasta.Trim(),
            string.IsNullOrWhiteSpace(o.PadraoNome) ? PadraoNomePadrao : o.PadraoNome.Trim(),
            Enumerado(o.Clique, ComportamentoDoClique.UmClique),
            o.IniciarComWindows,
            atalho,
            Enumerado(o.Sensibilidade, SensibilidadeDoLote.Normal),
            Enumerado(o.Giro, GiroDaPagina.Automatico))
        {
            Qualidade = QualidadeDaImagem.De(o.Resolucao, o.Realce, o.Nitidez, o.Compressao),
        };
    }

    public OpcoesDigitalizacaoRapida ParaOpcoes()
    {
        var q = Qualidade.ParaTexto();
        return new(
            DispositivoId,
            Modo == ModoDeCor.TonsDeCinza ? null : Modo.ToString(),
            Dpi,
            Origem == OrigemDoScanner.Vidro ? null : Origem.ToString(),
            Papel == PapelEscolhido.Automatico ? null : Papel.ToString(),
            Ocr,
            string.Equals(Pasta, PastaPadrao, StringComparison.OrdinalIgnoreCase) ? null : Pasta,
            PadraoNome == PadraoNomePadrao ? null : PadraoNome,
            Clique == ComportamentoDoClique.UmClique ? null : Clique.ToString(),
            IniciarComWindows,
            Atalho is null ? "" : Atalho == AtalhoTeclado.Padrao ? null : Atalho.ToString(),
            Sensibilidade == SensibilidadeDoLote.Normal ? null : Sensibilidade.ToString(),
            Giro == GiroDaPagina.Automatico ? null : Giro.ToString(),
            q.Resolucao, q.Realce, q.Nitidez, q.Compressao);
    }

    private static T Enumerado<T>(string? texto, T padrao) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(texto) && !int.TryParse(texto, out _) && Enum.TryParse<T>(texto, true, out var v) && Enum.IsDefined(v)
            ? v : padrao;
}
