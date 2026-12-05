using System.IO;
using System.Windows.Media.Imaging;

namespace mPdf.App.Services.Digitalizacao;

/// O aparelho que só sabe digitalizar PARA UMA PASTA (`ImageScanner.ScanFilesToFolderAsync` — spike A §2: a
/// digitalização final do WinRT não sai em memória). Seam para testar a pasta temporária sem scanner.
public interface IMotorDeScanner
{
    /// Digitaliza para `pasta` e devolve os arquivos na ordem das páginas. `paginas` = nº de páginas já concluídas.
    Task<IReadOnlyList<string>> DigitalizarParaPastaAsync(string pasta, IProgress<uint>? paginas, CancellationToken ct);
}

/// Pasta temporária por digitalização (`%TEMP%\mPDF\scan-<guid>`): o motor grava, lemos os bytes e o DPI, e a pasta
/// é apagada SEMPRE — sucesso, falha ou cancelamento. A limpeza nunca lança (falha vai para o registro).
public static class DigitalizacaoEmPastaTemporaria
{
    public static string RaizPadrao => ConversaoTemporaria.Raiz;

    public static async Task<IReadOnlyList<PaginaCapturada>> ExecutarAsync(
        IMotorDeScanner motor, string raiz, double dpiRealX, double dpiRealY, bool alimentador,
        IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct, Action<Exception> registrarFalha)
    {
        ct.ThrowIfCancellationRequested();
        string pasta = Path.Combine(raiz, "scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(pasta);
            progresso?.Report(new(EtapaDaCaptura.Digitalizando));
            var porPagina = progresso is null ? null : new Repasse(n => progresso.Report(new(EtapaDaCaptura.Digitalizando, (int)n)));

            IReadOnlyList<string> arquivos;
            try
            {
                arquivos = await motor.DigitalizarParaPastaAsync(pasta, porPagina, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
            {
                throw new OperationCanceledException("Digitalização cancelada.", ex, ct);
            }
            catch (Exception ex)
            {
                var traduzida = TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Scanner);
                // PAPER_EMPTY é tanto "nem havia papel" quanto o fim normal do alimentador em alguns drivers (spike A
                // §4): com folhas já gravadas, é fim normal.
                string[] gravados = traduzida.Tipo == TipoDeFalhaDeDigitalizacao.AlimentadorVazio ? ArquivosDaPasta(pasta) : [];
                if (gravados.Length == 0) throw traduzida;
                arquivos = gravados;
            }
            ct.ThrowIfCancellationRequested();
            if (arquivos.Count == 0)
                throw TradutorDeErrosDeDigitalizacao.Criar(
                    alimentador ? TipoDeFalhaDeDigitalizacao.AlimentadorVazio : TipoDeFalhaDeDigitalizacao.Desconhecida, TipoDeFonte.Scanner);

            progresso?.Report(new(EtapaDaCaptura.LendoPaginas, arquivos.Count));
            var paginas = new List<PaginaCapturada>(arquivos.Count);
            foreach (string arquivo in arquivos)
            {
                ct.ThrowIfCancellationRequested();
                paginas.Add(Ler(arquivo, dpiRealX, dpiRealY));
            }
            progresso?.Report(new(EtapaDaCaptura.Concluida, paginas.Count));
            return paginas;
        }
        finally
        {
            Apagar(pasta, registrarFalha);
        }
    }

    /// DPI gravado no arquivo vs. resolução real informada pelo aparelho. O WIC devolve 96 quando o arquivo não traz
    /// densidade (BMP/DIB de vários drivers) — nesse caso, e quando vem 0, vale a resolução real.
    public static double DpiEfetivo(double doArquivo, double real)
    {
        if (real <= 0) return doArquivo > 1 ? doArquivo : 0;
        if (doArquivo <= 1) return real;
        if (Math.Abs(doArquivo - 96) < 0.5 && Math.Abs(real - 96) > 1) return real;
        return doArquivo;
    }

    private static string[] ArquivosDaPasta(string pasta)
    {
        try { return Directory.Exists(pasta) ? Directory.GetFiles(pasta).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray() : []; }
        catch (Exception) { return []; }
    }

    private static PaginaCapturada Ler(string arquivo, double dpiRealX, double dpiRealY)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(arquivo);
        }
        catch (Exception ex)
        {
            throw TradutorDeErrosDeDigitalizacao.Traduzir(ex, TipoDeFonte.Scanner);
        }
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(ms,
                BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var quadro = decoder.Frames[0];
            return new PaginaCapturada(bytes, FormatoDe(decoder), DpiEfetivo(quadro.DpiX, dpiRealX), DpiEfetivo(quadro.DpiY, dpiRealY),
                quadro.PixelWidth, quadro.PixelHeight, TipoDeFonte.Scanner);
        }
        catch (Exception ex)
        {
            throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.FormatoNaoSuportado, TipoDeFonte.Scanner, ex);
        }
    }

    private static FormatoDaImagem FormatoDe(BitmapDecoder d) => d switch
    {
        JpegBitmapDecoder => FormatoDaImagem.Jpeg,
        PngBitmapDecoder => FormatoDaImagem.Png,
        BmpBitmapDecoder => FormatoDaImagem.Bmp,
        TiffBitmapDecoder => FormatoDaImagem.Tiff,
        GifBitmapDecoder => FormatoDaImagem.Gif,
        _ => FormatoDaImagem.Desconhecido,
    };

    private static void Apagar(string pasta, Action<Exception> registrarFalha)
    {
        Exception? ultima = null;
        for (int tentativa = 0; tentativa < 3; tentativa++)
        {
            try
            {
                if (Directory.Exists(pasta)) Directory.Delete(pasta, recursive: true);
                return;
            }
            catch (Exception ex)
            {
                ultima = ex; // o driver pode segurar o último arquivo por instantes depois do cancelamento
                Thread.Sleep(100);
            }
        }
        try { registrarFalha(ultima!); } catch { /* registrar nunca pode derrubar a digitalização */ }
    }

    /// IProgress síncrono (o `Progress<T>` postaria fora de ordem em relação ao "Concluída").
    private sealed class Repasse(Action<uint> a) : IProgress<uint>
    {
        public void Report(uint value) => a(value);
    }
}
