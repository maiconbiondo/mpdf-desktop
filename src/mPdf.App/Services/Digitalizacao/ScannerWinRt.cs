using Windows.Devices.Enumeration;
using Windows.Devices.Scanners;
using Windows.Storage;

namespace mPdf.App.Services.Digitalizacao;

/// Scanners WIA 2.0 via `Windows.Devices.Scanners` (multifuncionais de rede/WSD e USB com driver WIA). Funciona
/// desempacotado e em qualquer apartamento na enumeração (spike A §2).
public sealed class ProvedorDeScannersWinRt : IProvedorDeFontes
{
    public TipoDeFonte Tipo => TipoDeFonte.Scanner;

    public async Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct)
    {
        var devs = await DeviceInformation.FindAllAsync(ImageScanner.GetDeviceSelector()).AsTask(ct).ConfigureAwait(false);
        return devs.Where(d => d.IsEnabled).Select(d => new DispositivoDeDigitalizacao(d.Id, d.Name, TipoDeFonte.Scanner)).ToList();
    }

    public Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct) =>
        Task.Run<IFonteDeDigitalizacao>(async () =>
        {
            // Id inválido/aparelho sumiu -> COMException 0x80210015 (medido), traduzida pelo catálogo.
            var scanner = await ImageScanner.FromIdAsync(dispositivo.Id).AsTask(ct).ConfigureAwait(false)
                ?? throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Scanner);
            return new ScannerWinRt(dispositivo, scanner);
        }, ct);
}

/// Um scanner aberto. A digitalização final só sai em arquivos numa pasta: <see cref="DigitalizacaoEmPastaTemporaria"/>
/// cria a pasta temporária, lê os bytes/DPI e apaga. Formato pedido sem perdas (PNG > DIB > TIFF) — a compressão da
/// página é decidida num lugar só, na montagem do PDF (T3).
internal sealed class ScannerWinRt : IScannerDeDocumentos
{
    private readonly ImageScanner _scanner;
    private int _liberado;

    internal ScannerWinRt(DispositivoDeDigitalizacao dispositivo, ImageScanner scanner)
    {
        Dispositivo = dispositivo;
        _scanner = scanner;
        Capacidades = LerCapacidades(scanner);
    }

    public DispositivoDeDigitalizacao Dispositivo { get; }
    public CapacidadesDoScanner Capacidades { get; }

    internal static CapacidadesDoScanner LerCapacidades(ImageScanner s)
    {
        var origens = new List<CapacidadesDaOrigem>();
        void Tentar(Action a)
        {
            try { a(); }
            catch (Exception ex) { CrashLog.Append(ex); } // driver que lança numa capacidade: a origem fica de fora
        }
        Tentar(() =>
        {
            if (s.IsScanSourceSupported(ImageScannerScanSource.Flatbed))
                origens.Add(DaOrigem(OrigemDoScanner.Vidro, s.FlatbedConfiguration));
        });
        Tentar(() =>
        {
            if (!s.IsScanSourceSupported(ImageScannerScanSource.Feeder)) return;
            var f = s.FeederConfiguration;
            var cap = DaOrigem(OrigemDoScanner.Alimentador, f);
            origens.Add(cap);
            if (f.CanScanDuplex) origens.Add(cap with { Origem = OrigemDoScanner.AlimentadorFrenteEVerso });
        });
        return new CapacidadesDoScanner(origens);
    }

    private static CapacidadesDaOrigem DaOrigem(OrigemDoScanner origem, IImageScannerSourceConfiguration c)
    {
        var modos = new List<ModoDeCor>();
        foreach (var (nosso, deles) in Modos)
        {
            try { if (c.IsColorModeSupported(deles)) modos.Add(nosso); } catch (Exception) { /* modo não consultável */ }
        }
        ModoDeCor? padrao = Modos.Where(m => m.Deles == c.DefaultColorMode).Select(m => (ModoDeCor?)m.Nosso).FirstOrDefault();
        double min = c.MinResolution.DpiX, max = c.MaxResolution.DpiX;
        return new CapacidadesDaOrigem(origem, modos, padrao, min, max, ResolucoesDoScanner.Oferecidas(min, max));
    }

    private static readonly (ModoDeCor Nosso, ImageScannerColorMode Deles)[] Modos =
    [
        (ModoDeCor.Colorido, ImageScannerColorMode.Color),
        (ModoDeCor.TonsDeCinza, ImageScannerColorMode.Grayscale),
        (ModoDeCor.PretoEBranco, ImageScannerColorMode.Monochrome),
    ];

    /// Sem perdas primeiro; JPEG só se for o que o driver oferece.
    internal static ImageScannerFormat? EscolherFormato(Func<ImageScannerFormat, bool> suportado)
    {
        foreach (var f in new[] { ImageScannerFormat.Png, ImageScannerFormat.DeviceIndependentBitmap, ImageScannerFormat.Tiff, ImageScannerFormat.Jpeg })
        {
            try { if (suportado(f)) return f; } catch (Exception) { /* driver que lança na consulta */ }
        }
        return null;
    }

    public Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(OpcoesDeCaptura opcoes, IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _liberado) != 0, this);
        return Task.Run(async () =>
        {
            try
            {
                progresso?.Report(new(EtapaDaCaptura.Preparando));
                var (fonte, dpiReal) = Configurar(opcoes);
                return await DigitalizacaoEmPastaTemporaria.ExecutarAsync(new Motor(_scanner, fonte), DigitalizacaoEmPastaTemporaria.RaizPadrao,
                    dpiReal.DpiX, dpiReal.DpiY, fonte == ImageScannerScanSource.Feeder, progresso, ct, CrashLog.Append).ConfigureAwait(false);
            }
            catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
            {
                throw new OperationCanceledException("Digitalização cancelada.", ex, ct);
            }
            catch (Exception ex)
            {
                throw TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Scanner);
            }
        }, ct);
    }

    private (ImageScannerScanSource Fonte, ImageScannerResolution DpiReal) Configurar(OpcoesDeCaptura o)
    {
        var fonte = o.Origem == OrigemDoScanner.Vidro ? ImageScannerScanSource.Flatbed : ImageScannerScanSource.Feeder;
        if (Capacidades.Da(o.Origem) is null || !_scanner.IsScanSourceSupported(fonte))
            throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.OrigemNaoSuportada, TipoDeFonte.Scanner);

        IImageScannerSourceConfiguration cfg = fonte == ImageScannerScanSource.Flatbed ? _scanner.FlatbedConfiguration : _scanner.FeederConfiguration;
        var modo = Modos.First(m => m.Nosso == o.Modo).Deles;
        if (cfg.IsColorModeSupported(modo)) cfg.ColorMode = modo; // senão fica o padrão do aparelho

        float dpi = (float)Math.Clamp(o.Dpi, cfg.MinResolution.DpiX, Math.Max(cfg.MinResolution.DpiX, cfg.MaxResolution.DpiX));
        cfg.DesiredResolution = new ImageScannerResolution { DpiX = dpi, DpiY = dpi };

        if (EscolherFormato(cfg.IsFormatSupported) is { } formato) cfg.Format = formato;

        if (fonte == ImageScannerScanSource.Feeder)
        {
            var f = _scanner.FeederConfiguration;
            f.Duplex = o.Origem == OrigemDoScanner.AlimentadorFrenteEVerso && f.CanScanDuplex;
            f.MaxNumberOfPages = (uint)Math.Max(0, o.MaximoDePaginas); // 0 = todas as folhas
        }
        return (fonte, cfg.ActualResolution);
    }

    public void Dispose() => Interlocked.Exchange(ref _liberado, 1); // ImageScanner não segura recurso exclusivo
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }

    private sealed class Motor(ImageScanner scanner, ImageScannerScanSource fonte) : IMotorDeScanner
    {
        public async Task<IReadOnlyList<string>> DigitalizarParaPastaAsync(string pasta, IProgress<uint>? paginas, CancellationToken ct)
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(pasta).AsTask(ct).ConfigureAwait(false);
            var operacao = scanner.ScanFilesToFolderAsync(fonte, folder);
            var resultado = paginas is null
                ? await operacao.AsTask(ct).ConfigureAwait(false)
                : await operacao.AsTask(ct, paginas).ConfigureAwait(false);
            return resultado.ScannedFiles.Select(f => f.Path).ToList();
        }
    }
}
