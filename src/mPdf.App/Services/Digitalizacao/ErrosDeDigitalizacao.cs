using System.Runtime.InteropServices;
using Windows.Media.Capture.Frames;

namespace mPdf.App.Services.Digitalizacao;

public enum TipoDeFalhaDeDigitalizacao
{
    AparelhoAusente,
    Ocupado,
    AcessoNegado,
    ScannerOffline,
    Aquecendo,
    PapelAtolado,
    AlimentadorVazio,
    TampaAberta,
    FormatoNaoSuportado,
    OrigemNaoSuportada,
    TempoEsgotado,
    Desconhecida,
}

/// Falha de digitalização já traduzida — `Message` é pt-BR e pode ir direto ao usuário. Cancelamento NUNCA vira esta
/// exceção (é <see cref="OperationCanceledException"/>, que a UI trata como "sem erro").
public sealed class DigitalizacaoException : Exception
{
    public DigitalizacaoException(TipoDeFalhaDeDigitalizacao tipo, string mensagem, Exception? interna = null)
        : base(mensagem, interna) => Tipo = tipo;

    public TipoDeFalhaDeDigitalizacao Tipo { get; }
}

/// Tradução de exceções/HRESULTs de WIA, Media Foundation e WinRT para mensagens do produto. Códigos lidos de
/// `WiaDef.h`/`mferror.h` do Windows SDK 10.0.26100 (tabela do spike A, `ScanProbe/Program.cs`).
public static class TradutorDeErrosDeDigitalizacao
{
    /// Exceções fora da tabela vão para o registro (detalhe técnico) — o usuário só vê a frase genérica.
    internal static Action<Exception> RegistrarFalhaInesperada { get; set; } = CrashLog.Append;

    private const uint E_ABORT = 0x80004004, ERROR_CANCELLED = 0x800704C7;

    public static bool EhCancelamento(Exception ex)
    {
        ex = Desembrulhar(ex);
        return ex is OperationCanceledException
            || (ex is COMException && unchecked((uint)ex.HResult) is E_ABORT or ERROR_CANCELLED);
    }

    public static DigitalizacaoException Traduzir(Exception ex, TipoDeFonte fonte)
    {
        ex = Desembrulhar(ex);
        if (ex is DigitalizacaoException pronta) return pronta;
        if (ex is TimeoutException) return Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, fonte, ex);
        if (ex is UnauthorizedAccessException) return Criar(TipoDeFalhaDeDigitalizacao.AcessoNegado, fonte, ex);
        if (TipoDoHresult(unchecked((uint)ex.HResult)) is { } tipo) return Criar(tipo, fonte, ex);
        RegistrarFalhaInesperada(ex);
        return Criar(TipoDeFalhaDeDigitalizacao.Desconhecida, fonte, ex);
    }

    /// Para APIs que entregam um código em vez de exceção (ex.: `MediaCaptureFailedEventArgs.Code`).
    public static DigitalizacaoException DeCodigo(uint hresult, TipoDeFonte fonte) =>
        Criar(TipoDoHresult(hresult) ?? TipoDeFalhaDeDigitalizacao.Desconhecida, fonte, null);

    public static DigitalizacaoException Criar(TipoDeFalhaDeDigitalizacao tipo, TipoDeFonte fonte, Exception? interna = null) =>
        new(tipo, Mensagem(tipo, fonte), interna);

    private static Exception Desembrulhar(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } a) ex = a.InnerExceptions[0];
        return ex;
    }

    private static TipoDeFalhaDeDigitalizacao? TipoDoHresult(uint hr) => hr switch
    {
        0x80210015 // WIA_S_NO_DEVICE_AVAILABLE
            or 0x8007048F // ERROR_DEVICE_NOT_CONNECTED
            or 0x80070490 // E_NOTFOUND (id que sumiu)
            or 0x80070015 // ERROR_NOT_READY
            or 0xC00DABE0 // MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED (desconectada)
            or 0x80210009 // WIA_ERROR_ITEM_DELETED
            => TipoDeFalhaDeDigitalizacao.AparelhoAusente,
        0x80210006 // WIA_ERROR_BUSY
            or 0x8021000D // WIA_ERROR_DEVICE_LOCKED
            or 0xC00D3704 // MF_E_HW_MFT_FAILED_START_STREAMING (outro app com a câmera)
            or 0xC00DABE4 // MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED
            or 0x800700AA // ERROR_BUSY
            or 0x80070020 // ERROR_SHARING_VIOLATION
            => TipoDeFalhaDeDigitalizacao.Ocupado,
        0x80070005 // E_ACCESSDENIED (privacidade da câmera)
            => TipoDeFalhaDeDigitalizacao.AcessoNegado,
        0x80210005 // WIA_ERROR_OFFLINE
            or 0x8021000A // WIA_ERROR_DEVICE_COMMUNICATION
            or 0x80210013 // WIA_ERROR_NETWORK_RESERVATION_FAILED
            or 0x80210011 // WIA_ERROR_LAMP_OFF
            => TipoDeFalhaDeDigitalizacao.ScannerOffline,
        0x80210007 // WIA_ERROR_WARMING_UP
            => TipoDeFalhaDeDigitalizacao.Aquecendo,
        0x80210002 // WIA_ERROR_PAPER_JAM
            or 0x80210014 // WIA_ERROR_MULTI_FEED
            or 0x80210004 // WIA_ERROR_PAPER_PROBLEM
            => TipoDeFalhaDeDigitalizacao.PapelAtolado,
        0x80210003 // WIA_ERROR_PAPER_EMPTY
            => TipoDeFalhaDeDigitalizacao.AlimentadorVazio,
        0x80210010 // WIA_ERROR_COVER_OPEN
            => TipoDeFalhaDeDigitalizacao.TampaAberta,
        0xC00D36B4 // MF_E_INVALIDMEDIATYPE
            or 0xC00D5212 // MF_E_TOPO_CODEC_NOT_FOUND
            => TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado,
        0x800705B4 // ERROR_TIMEOUT
            or 0x80070079 // ERROR_SEM_TIMEOUT
            => TipoDeFalhaDeDigitalizacao.TempoEsgotado,
        _ => null,
    };

    private static string Mensagem(TipoDeFalhaDeDigitalizacao tipo, TipoDeFonte fonte) => (tipo, fonte) switch
    {
        (TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera) =>
            "A câmera não foi encontrada. Confira se ela está conectada ao computador e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.AparelhoAusente, _) =>
            "O scanner não foi encontrado. Confira se ele está ligado e conectado (ou na mesma rede) e, se preciso, " +
            "adicione-o em Configurações > Bluetooth e dispositivos > Impressoras e scanners.",
        (TipoDeFalhaDeDigitalizacao.Ocupado, TipoDeFonte.Camera) =>
            "A câmera está sendo usada por outro programa (por exemplo Teams, Zoom ou o app Câmera). " +
            "Feche esse programa e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.Ocupado, _) =>
            "O scanner está ocupado com outra tarefa. Aguarde terminar e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.AcessoNegado, TipoDeFonte.Camera) =>
            "O Windows bloqueou o acesso à câmera. Abra Configurações > Privacidade e segurança > Câmera e ative " +
            "\"Acesso à câmera\" e \"Permitir que aplicativos da área de trabalho acessem a câmera\".",
        (TipoDeFalhaDeDigitalizacao.AcessoNegado, _) =>
            "O Windows negou o acesso ao scanner. Confira as permissões do aparelho e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.ScannerOffline, _) =>
            "O scanner não está respondendo — pode estar desligado, fora da rede ou em modo de economia de energia. " +
            "Ligue-o e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.Aquecendo, _) =>
            "O scanner ainda está aquecendo. Aguarde alguns segundos e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.PapelAtolado, _) =>
            "O papel atolou no scanner. Retire a folha presa, confira o alimentador e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.AlimentadorVazio, _) =>
            "O alimentador do scanner está vazio. Coloque as folhas e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.TampaAberta, _) =>
            "A tampa do scanner está aberta. Feche-a e tente de novo.",
        (TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Camera) =>
            "A câmera não entregou imagens num formato que o mPDF consiga ler.",
        (TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, _) =>
            "O scanner não entregou imagens num formato que o mPDF consiga ler.",
        (TipoDeFalhaDeDigitalizacao.OrigemNaoSuportada, _) =>
            "Este scanner não oferece a origem escolhida (vidro, alimentador ou frente e verso). Escolha outra origem.",
        (TipoDeFalhaDeDigitalizacao.TempoEsgotado, TipoDeFonte.Camera) =>
            "A câmera parou de responder. Desconecte-a, conecte de novo e tente outra vez.",
        (TipoDeFalhaDeDigitalizacao.TempoEsgotado, _) =>
            "O scanner demorou demais para responder. Confira se ele está ligado e tente de novo.",
        (_, TipoDeFonte.Camera) =>
            "Não foi possível usar a câmera. Tente de novo; se o problema continuar, desconecte e conecte a câmera.",
        _ =>
            "Não foi possível usar o scanner. Tente de novo; se o problema continuar, desligue e ligue o scanner.",
    };
}

/// APIs de captura que devolvem STATUS em vez de lançar (ex.: pedir BGRA a uma fonte MJPG dá
/// `OutputFormatNotSupported` sem exceção — spike A §8.1, Gotcha 1). Todo status é lido e passa por aqui.
public static class VerificadorDeStatus
{
    public static void Garantir(MediaFrameReaderStartStatus status)
    {
        TipoDeFalhaDeDigitalizacao? tipo = status switch
        {
            MediaFrameReaderStartStatus.Success => null,
            MediaFrameReaderStartStatus.DeviceNotAvailable => TipoDeFalhaDeDigitalizacao.AparelhoAusente,
            MediaFrameReaderStartStatus.ExclusiveControlNotAvailable => TipoDeFalhaDeDigitalizacao.Ocupado,
            MediaFrameReaderStartStatus.OutputFormatNotSupported => TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado,
            _ => TipoDeFalhaDeDigitalizacao.Desconhecida,
        };
        if (tipo is { } t) throw TradutorDeErrosDeDigitalizacao.Criar(t, TipoDeFonte.Camera);
    }
}

/// Todo await de EVENTO de aparelho tem prazo — um quadro que nunca chega não pode travar o diálogo.
public static class EsperaComTempo
{
    public static async Task<T> AguardarAsync<T>(Task<T> tarefa, TimeSpan prazo, TipoDeFonte fonte, CancellationToken ct)
    {
        try
        {
            return await tarefa.WaitAsync(prazo, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!tarefa.IsCompleted)
        {
            throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, fonte, ex);
        }
    }

    public static async Task AguardarAsync(Task tarefa, TimeSpan prazo, TipoDeFonte fonte, CancellationToken ct)
    {
        try
        {
            await tarefa.WaitAsync(prazo, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!tarefa.IsCompleted)
        {
            throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, fonte, ex);
        }
    }
}
