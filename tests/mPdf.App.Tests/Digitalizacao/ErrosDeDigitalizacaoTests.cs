using System.Runtime.InteropServices;
using mPdf.App.Services.Digitalizacao;
using Windows.Media.Capture.Frames;

namespace mPdf.App.Tests.Digitalizacao;

public class ErrosDeDigitalizacaoTests
{
    private static Exception Com(uint hr) => new COMException("texto cru do sistema em inglês", unchecked((int)hr));

    [Theory]
    [InlineData(0x80210015u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.AparelhoAusente)] // WIA_S_NO_DEVICE_AVAILABLE
    [InlineData(0x8007048Fu, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.AparelhoAusente)]  // ERROR_DEVICE_NOT_CONNECTED
    [InlineData(0xC00DABE0u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.AparelhoAusente)]  // MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED
    [InlineData(0x80070490u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.AparelhoAusente)]  // E_NOTFOUND
    [InlineData(0x80210006u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.Ocupado)]         // WIA_ERROR_BUSY
    [InlineData(0x8021000Du, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.Ocupado)]         // WIA_ERROR_DEVICE_LOCKED
    [InlineData(0xC00D3704u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.Ocupado)]          // MF_E_HW_MFT_FAILED_START_STREAMING
    [InlineData(0xC00DABE4u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.Ocupado)]          // MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED
    [InlineData(0x800700AAu, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.Ocupado)]          // ERROR_BUSY
    [InlineData(0x80070005u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.AcessoNegado)]     // E_ACCESSDENIED (privacidade)
    [InlineData(0x80210005u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.ScannerOffline)]  // WIA_ERROR_OFFLINE
    [InlineData(0x8021000Au, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.ScannerOffline)]  // WIA_ERROR_DEVICE_COMMUNICATION
    [InlineData(0x80210013u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.ScannerOffline)]  // NETWORK_RESERVATION_FAILED
    [InlineData(0x80210007u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.Aquecendo)]       // WIA_ERROR_WARMING_UP
    [InlineData(0x80210002u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.PapelAtolado)]    // WIA_ERROR_PAPER_JAM
    [InlineData(0x80210014u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.PapelAtolado)]    // WIA_ERROR_MULTI_FEED
    [InlineData(0x80210004u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.PapelAtolado)]    // WIA_ERROR_PAPER_PROBLEM
    [InlineData(0x80210003u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.AlimentadorVazio)] // WIA_ERROR_PAPER_EMPTY
    [InlineData(0x80210010u, TipoDeFonte.Scanner, TipoDeFalhaDeDigitalizacao.TampaAberta)]     // WIA_ERROR_COVER_OPEN
    [InlineData(0xC00D36B4u, TipoDeFonte.Camera, TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado)] // MF_E_INVALIDMEDIATYPE
    public void Hresult_ViraTipoCerto(uint hr, TipoDeFonte fonte, TipoDeFalhaDeDigitalizacao esperado)
    {
        var t = TradutorDeErrosDeDigitalizacao.Traduzir(Com(hr), fonte);
        Assert.Equal(esperado, t.Tipo);
        Assert.DoesNotContain("inglês", t.Message);
        Assert.False(string.IsNullOrWhiteSpace(t.Message));
    }

    [Fact]
    public void AcessoNegado_DaCamera_ApontaParaPrivacidade()
    {
        var t = TradutorDeErrosDeDigitalizacao.Traduzir(new UnauthorizedAccessException("Access is denied."), TipoDeFonte.Camera);
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AcessoNegado, t.Tipo);
        Assert.Contains("Configurações > Privacidade", t.Message);
        Assert.Contains("Câmera", t.Message);
    }

    [Fact]
    public void AparelhoAusente_MensagemDifereEntreCameraEScanner()
    {
        var cam = TradutorDeErrosDeDigitalizacao.Traduzir(Com(0x80210015), TipoDeFonte.Camera);
        var scn = TradutorDeErrosDeDigitalizacao.Traduzir(Com(0x80210015), TipoDeFonte.Scanner);
        Assert.Contains("câmera", cam.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scanner", scn.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Impressoras e scanners", scn.Message);
    }

    [Fact]
    public void Ocupado_DaCamera_FalaDeOutroPrograma()
    {
        var t = TradutorDeErrosDeDigitalizacao.Traduzir(Com(0xC00D3704), TipoDeFonte.Camera);
        Assert.Contains("outro programa", t.Message);
    }

    [Fact]
    public void Timeout_ViraTempoEsgotado()
    {
        var t = TradutorDeErrosDeDigitalizacao.Traduzir(new TimeoutException("x"), TipoDeFonte.Scanner);
        Assert.Equal(TipoDeFalhaDeDigitalizacao.TempoEsgotado, t.Tipo);
    }

    [Fact]
    public void JaTraduzida_PassaIntacta()
    {
        var original = new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.Ocupado, "msg pt-BR");
        Assert.Same(original, TradutorDeErrosDeDigitalizacao.Traduzir(original, TipoDeFonte.Camera));
    }

    [Fact]
    public void AggregateException_Desembrulha()
    {
        var t = TradutorDeErrosDeDigitalizacao.Traduzir(new AggregateException(Com(0x80210002)), TipoDeFonte.Scanner);
        Assert.Equal(TipoDeFalhaDeDigitalizacao.PapelAtolado, t.Tipo);
    }

    [Fact]
    public void Desconhecida_MensagemGenerica_SemTextoCru_ERegistraNoLog()
    {
        var registradas = new List<Exception>();
        var antes = TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada;
        TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada = registradas.Add;
        try
        {
            var cru = new InvalidOperationException("Catastrophic failure in the frobnicator");
            var t = TradutorDeErrosDeDigitalizacao.Traduzir(cru, TipoDeFonte.Camera);
            Assert.Equal(TipoDeFalhaDeDigitalizacao.Desconhecida, t.Tipo);
            Assert.DoesNotContain("frobnicator", t.Message);
            Assert.Same(cru, t.InnerException);
            Assert.Same(cru, Assert.Single(registradas));
        }
        finally { TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada = antes; }
    }

    [Theory]
    [InlineData(0x80004004u)] // E_ABORT
    [InlineData(0x800704C7u)] // ERROR_CANCELLED
    public void HresultDeCancelamento_EhCancelamento(uint hr) =>
        Assert.True(TradutorDeErrosDeDigitalizacao.EhCancelamento(Com(hr)));

    [Fact]
    public void OperationCanceled_EhCancelamento_ErroComum_Nao()
    {
        Assert.True(TradutorDeErrosDeDigitalizacao.EhCancelamento(new TaskCanceledException()));
        Assert.True(TradutorDeErrosDeDigitalizacao.EhCancelamento(new AggregateException(new OperationCanceledException())));
        Assert.False(TradutorDeErrosDeDigitalizacao.EhCancelamento(Com(0x80210002)));
    }

    [Fact]
    public void CodigoDeFalhaDaCaptura_UsaAMesmaTabela()
    {
        // MediaCapture.Failed entrega um uint (HRESULT), não uma exceção.
        var t = TradutorDeErrosDeDigitalizacao.DeCodigo(0xC00DABE0, TipoDeFonte.Camera);
        Assert.Equal(TipoDeFalhaDeDigitalizacao.AparelhoAusente, t.Tipo);
    }
}

public class VerificadorDeStatusTests
{
    [Fact]
    public void StartSuccess_NaoLanca() =>
        VerificadorDeStatus.Garantir(MediaFrameReaderStartStatus.Success);

    [Theory]
    [InlineData(MediaFrameReaderStartStatus.DeviceNotAvailable, TipoDeFalhaDeDigitalizacao.AparelhoAusente)]
    [InlineData(MediaFrameReaderStartStatus.ExclusiveControlNotAvailable, TipoDeFalhaDeDigitalizacao.Ocupado)]
    [InlineData(MediaFrameReaderStartStatus.OutputFormatNotSupported, TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado)]
    [InlineData(MediaFrameReaderStartStatus.UnknownFailure, TipoDeFalhaDeDigitalizacao.Desconhecida)]
    public void StartComFalha_LancaTraduzida(MediaFrameReaderStartStatus status, TipoDeFalhaDeDigitalizacao tipo)
    {
        var ex = Assert.Throws<DigitalizacaoException>(() => VerificadorDeStatus.Garantir(status));
        Assert.Equal(tipo, ex.Tipo);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void StatusDesconhecidoNoEnum_TrataComoFalha()
    {
        var ex = Assert.Throws<DigitalizacaoException>(() => VerificadorDeStatus.Garantir((MediaFrameReaderStartStatus)99));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.Desconhecida, ex.Tipo);
    }
}

public class EsperaComTempoTests
{
    [Fact]
    public async Task Concluida_DevolveResultado()
    {
        int v = await EsperaComTempo.AguardarAsync(Task.FromResult(7), TimeSpan.FromSeconds(1), TipoDeFonte.Camera, CancellationToken.None);
        Assert.Equal(7, v);
    }

    [Fact]
    public async Task NuncaConclui_LancaTempoEsgotado()
    {
        var nunca = new TaskCompletionSource<int>().Task;
        var ex = await Assert.ThrowsAsync<DigitalizacaoException>(() =>
            EsperaComTempo.AguardarAsync(nunca, TimeSpan.FromMilliseconds(50), TipoDeFonte.Camera, CancellationToken.None));
        Assert.Equal(TipoDeFalhaDeDigitalizacao.TempoEsgotado, ex.Tipo);
    }

    [Fact]
    public async Task Cancelado_LancaOperationCanceled_NaoTempoEsgotado()
    {
        using var cts = new CancellationTokenSource();
        var nunca = new TaskCompletionSource<int>().Task;
        var t = EsperaComTempo.AguardarAsync(nunca, TimeSpan.FromSeconds(30), TipoDeFonte.Camera, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
    }

    [Fact]
    public async Task FalhaDaTarefa_PropagaAOriginal()
    {
        var falha = Task.FromException<int>(new InvalidOperationException("x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EsperaComTempo.AguardarAsync(falha, TimeSpan.FromSeconds(1), TipoDeFonte.Camera, CancellationToken.None));
    }
}
