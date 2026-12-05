using System.IO;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// Onde o PDF foi parar e, se não foi na pasta escolhida, a frase que explica (vai na notificação).
public sealed record ResultadoDaGravacao(string Caminho, string? Aviso);

/// Digitalizar (Tarefa 6): grava o PDF da Digitalização rápida sem nunca perder nada nem sobrescrever.
///  1. Pasta escolhida. A pasta PADRÃO (Documentos\Digitalizações) é criada no 1º uso; uma pasta escolhida pelo
///     usuário que não existe mais (pendrive tirado, rede desconectada) NÃO é recriada — vai para a reserva e avisa.
///  2. Reserva: Documentos\mPDF\Digitalizações (criada se preciso) + aviso "não foi possível salvar em …".
///  3. Último recurso: %TEMP%\mPDF Digitalizações (Documentos inteiro sem acesso) + o mesmo aviso.
/// Só lança (DigitalizacaoException pt-BR) se nem o temporário aceitar. Nome: <see cref="NomeDeArquivoDigitalizacao"/>.
public sealed class GravadorDeDigitalizacao
{
    private readonly ISistemaDeArquivos _fs;
    private readonly string _pastaPadrao, _pastaReserva, _pastaTemporaria;

    public GravadorDeDigitalizacao(ISistemaDeArquivos? fs = null, string? pastaPadrao = null, string? pastaReserva = null,
        string? pastaTemporaria = null)
    {
        _fs = fs ?? SistemaDeArquivosReal.Instancia;
        _pastaPadrao = pastaPadrao ?? ConfigRapida.PastaPadrao;
        _pastaReserva = pastaReserva ?? ConfigRapida.PastaReserva;
        _pastaTemporaria = pastaTemporaria ?? Path.Combine(Path.GetTempPath(), "mPDF Digitalizações");
    }

    public ResultadoDaGravacao Gravar(byte[] pdf, string pasta, string padraoNome, DateTime quando)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        string motivo;
        try
        {
            return new(GravarEm(pdf, pasta, padraoNome, quando, criar: MesmaPasta(pasta, _pastaPadrao)), null);
        }
        catch (Exception ex) when (EhFalhaDeDisco(ex)) { motivo = Motivo(ex); }

        foreach (var alternativa in new[] { _pastaReserva, _pastaTemporaria })
        {
            if (MesmaPasta(alternativa, pasta)) continue;
            try
            {
                var c = GravarEm(pdf, alternativa, padraoNome, quando, criar: true);
                return new(c, $"Não foi possível salvar em \"{pasta}\" ({motivo}). O PDF foi salvo em \"{alternativa}\".");
            }
            catch (Exception ex) when (EhFalhaDeDisco(ex)) { /* tenta a próxima */ }
        }
        throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.Desconhecida,
            $"Não foi possível salvar a digitalização em \"{pasta}\" ({motivo}) nem na pasta de reserva \"{_pastaReserva}\". " +
            "Confira o espaço em disco e as permissões da pasta.");
    }

    private string GravarEm(byte[] pdf, string pasta, string padraoNome, DateTime quando, bool criar)
    {
        if (string.IsNullOrWhiteSpace(pasta) || !Path.IsPathFullyQualified(pasta))
            throw new DirectoryNotFoundException(pasta);
        if (criar) _fs.CriarPasta(pasta);
        else if (!_fs.PastaExiste(pasta)) throw new DirectoryNotFoundException(pasta);
        for (int tentativa = 0; ; tentativa++)
        {
            var caminho = NomeDeArquivoDigitalizacao.CaminhoLivre(pasta, padraoNome, quando, _fs.Existe);
            try
            {
                _fs.GravarNovo(caminho, pdf);
                return caminho;
            }
            catch (IOException) when (tentativa < 5 && _fs.Existe(caminho))
            {
                // Outro processo criou o mesmo nome entre a escolha e a gravação: escolhe o próximo livre.
            }
        }
    }

    /// Revisão final (I4/I9): NADA SE PERDE. Quando o PDF não pôde ser montado/gravado (ou não deu tempo ao sair), as
    /// páginas capturadas vão como imagens para "Lote recuperado &lt;data&gt; &lt;hora&gt;" na pasta de reserva (ou no
    /// temporário): `pagina-001.jpg`, `pagina-002.png`… no formato em que já estão (o lote guarda JPEG; BGRA cru vira
    /// BMP). Devolve a pasta. Só lança (DigitalizacaoException pt-BR) se nenhuma pasta aceitar.
    public string GuardarPaginasSoltas(IReadOnlyList<PaginaCapturada> paginas, DateTime quando)
    {
        ArgumentNullException.ThrowIfNull(paginas);
        var nome = $"Lote recuperado {quando:yyyy-MM-dd} {quando:HH}h{quando:mm}";
        foreach (var raiz in new[] { _pastaReserva, _pastaTemporaria })
        {
            try
            {
                _fs.CriarPasta(raiz);
                var pasta = Path.Combine(raiz, nome);
                for (int n = 2; _fs.Existe(pasta) && n < 1000; n++) pasta = Path.Combine(raiz, $"{nome} ({n})");
                _fs.CriarPasta(pasta);
                for (int i = 0; i < paginas.Count; i++)
                {
                    var (dados, extensao) = ComoArquivo(paginas[i]);
                    _fs.GravarNovo(Path.Combine(pasta, $"pagina-{i + 1:000}{extensao}"), dados);
                }
                return pasta;
            }
            catch (Exception ex) when (EhFalhaDeDisco(ex)) { /* tenta a próxima */ }
        }
        throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.Desconhecida,
            $"Não foi possível guardar as páginas digitalizadas nem em \"{_pastaReserva}\". Confira o espaço em disco.");
    }

    internal static (byte[] Dados, string Extensao) ComoArquivo(PaginaCapturada p) => p.Formato switch
    {
        FormatoDaImagem.Jpeg => (p.Imagem, ".jpg"),
        FormatoDaImagem.Png => (p.Imagem, ".png"),
        FormatoDaImagem.Bmp => (p.Imagem, ".bmp"),
        FormatoDaImagem.Tiff => (p.Imagem, ".tif"),
        FormatoDaImagem.Gif => (p.Imagem, ".gif"),
        FormatoDaImagem.Bgra32 when p.LarguraPx > 0 && p.AlturaPx > 0 && p.Imagem.Length >= p.Stride * p.AlturaPx =>
            (BmpDeBgra(p.Imagem, p.LarguraPx, p.AlturaPx), ".bmp"),
        _ => (p.Imagem, ".bin"),
    };

    /// BMP 32 bits de cima para baixo (altura negativa) — nenhum codificador necessário para não perder a página.
    internal static byte[] BmpDeBgra(byte[] bgra, int largura, int altura)
    {
        int tamanhoPixels = largura * 4 * altura;
        var b = new byte[54 + tamanhoPixels];
        b[0] = (byte)'B'; b[1] = (byte)'M';
        BitConverter.TryWriteBytes(b.AsSpan(2), 54 + tamanhoPixels);
        BitConverter.TryWriteBytes(b.AsSpan(10), 54);
        BitConverter.TryWriteBytes(b.AsSpan(14), 40);
        BitConverter.TryWriteBytes(b.AsSpan(18), largura);
        BitConverter.TryWriteBytes(b.AsSpan(22), -altura);
        BitConverter.TryWriteBytes(b.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(b.AsSpan(28), (short)32);
        BitConverter.TryWriteBytes(b.AsSpan(34), tamanhoPixels);
        Buffer.BlockCopy(bgra, 0, b, 54, tamanhoPixels);
        return b;
    }

    private static bool EhFalhaDeDisco(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;

    internal static string Motivo(Exception ex) => ex switch
    {
        DirectoryNotFoundException => "a pasta não existe",
        UnauthorizedAccessException or System.Security.SecurityException => "sem permissão de gravação",
        PathTooLongException => "caminho longo demais",
        ArgumentException or NotSupportedException => "caminho inválido",
        _ => "erro de gravação",
    };

    private static bool MesmaPasta(string a, string b)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
