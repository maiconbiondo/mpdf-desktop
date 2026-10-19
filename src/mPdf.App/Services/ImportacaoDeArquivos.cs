using System.IO;
using System.Linq;
using System.Threading.Tasks;
using mPdf.Editing;

namespace mPdf.App.Services;

/// Tipo de um arquivo do ponto de vista de Abrir/Arrastar/Juntar/Inserir (Task 5, plano 2026-10-17).
public enum TipoDeArquivo
{
    NaoSuportado,
    Pdf,
    Imagem,
    Svg,
    Texto,
    Csv,
    Rtf,
}

/// PDF pronto para o motor + aviso pt-BR opcional sobre o que a conversão deixou de fora (hoje só o RTF:
/// imagens/objetos descartados). `Aviso` é null quando não há nada a avisar.
internal sealed record ArquivoConvertido(byte[] Pdf, string? Aviso);

/// Task 5 (plano 2026-10-17): ponto ÚNICO de roteamento "arquivo -> PDF" do App. Todo chamador — Abrir
/// (`MainViewModel.OpenPath`), argumento de linha de comando e instância única (`App.IsSupportedOpenArgument`),
/// arrastar e soltar (`MainViewModel.AbrirArrastadosAsync`), Juntar (`MainViewModel.Merge`), Inserir
/// (`OrganizerViewModel.Insert`), os filtros dos diálogos e o rótulo da lista do Juntar
/// (`ImageFileLabelConverter`) — pergunta AQUI que tipo é o arquivo, em vez de manter a sua própria lista de
/// extensões. As fachadas (`ImageImport`, `SvgImport`, `TextoImport`, `RtfImport`) fazem a conversão de cada tipo e
/// também consultam esta tabela no seu `Is*Path`.
///
/// Critério: EXTENSÃO (sem diferenciar maiúsculas), mesma convenção que o app já usava para JPG/PNG — o conteúdo é
/// conferido depois, por cada fachada (magic bytes, decodificador, leitor de RTF...).
internal static class ImportacaoDeArquivos
{
    /// A tabela. A ORDEM dentro de cada grupo é a ordem em que as extensões aparecem nos filtros dos diálogos.
    private static readonly (string Extensao, TipoDeArquivo Tipo)[] Tabela =
    [
        (".pdf", TipoDeArquivo.Pdf),
        (".jpg", TipoDeArquivo.Imagem), (".jpeg", TipoDeArquivo.Imagem), (".png", TipoDeArquivo.Imagem),
        (".bmp", TipoDeArquivo.Imagem), (".gif", TipoDeArquivo.Imagem), (".tif", TipoDeArquivo.Imagem),
        (".tiff", TipoDeArquivo.Imagem), (".webp", TipoDeArquivo.Imagem), (".heic", TipoDeArquivo.Imagem),
        (".heif", TipoDeArquivo.Imagem),
        (".svg", TipoDeArquivo.Svg), (".svgz", TipoDeArquivo.Svg),
        (".txt", TipoDeArquivo.Texto), (".csv", TipoDeArquivo.Csv), (".rtf", TipoDeArquivo.Rtf),
    ];

    /// Extensões (com o ponto, minúsculas) de todo tipo que vira PDF por CONVERSÃO — tudo da tabela menos o .pdf. É a
    /// lista do verbo "Converter em PDF com mPDF" do menu do Explorer (`tools/installer/mpdf.iss`, task "converterpdf"):
    /// `InstaladorConverterPdfTests` deriva dela o que o instalador tem de registrar, então as duas não se separam.
    public static IReadOnlyList<string> ExtensoesConvertiveis { get; } =
        Tabela.Where(t => t.Tipo != TipoDeArquivo.Pdf).Select(t => t.Extensao).ToArray();

    /// Tipo pela EXTENSÃO, com ou sem o ponto e em qualquer caixa: ".svg", "svg", "SVG" -> `Svg`. Vazio/nulo ->
    /// `NaoSuportado`.
    public static TipoDeArquivo TipoDaExtensao(string? extensao)
    {
        if (string.IsNullOrWhiteSpace(extensao)) return TipoDeArquivo.NaoSuportado;
        string ext = extensao.Trim();
        if (!ext.StartsWith('.')) ext = "." + ext;
        foreach (var (e, tipo) in Tabela)
            if (string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)) return tipo;
        return TipoDeArquivo.NaoSuportado;
    }

    /// Tipo de um CAMINHO (ou nome de arquivo) pela sua extensão. Sem extensão -> `NaoSuportado` (um arquivo chamado
    /// só "txt" não é um texto).
    public static TipoDeArquivo TipoDe(string? caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho)) return TipoDeArquivo.NaoSuportado;
        string ext;
        try { ext = Path.GetExtension(caminho); }
        catch (ArgumentException) { return TipoDeArquivo.NaoSuportado; }
        return ext.Length == 0 ? TipoDeArquivo.NaoSuportado : TipoDaExtensao(ext);
    }

    public static bool EhSuportado(string? caminho) => TipoDe(caminho) != TipoDeArquivo.NaoSuportado;

    /// Tipos que viram PDF por conversão (tudo que é suportado e não é PDF).
    public static bool PrecisaConverter(string? caminho) => TipoDe(caminho) is not (TipoDeArquivo.Pdf or TipoDeArquivo.NaoSuportado);

    /// Task 6 (plano 2026-10-17): o CONTEÚDO de `caminho` é um PDF? Lê só os primeiros
    /// <see cref="mPdf.Documents.PdfEnvelope.JanelaDoCabecalho"/> bytes e procura "%PDF-" pelo MESMO critério do
    /// desembrulho do Base64 (`PdfEnvelope.TemCabecalhoPdf`, tolerância do PDFium a lixo antes do cabeçalho). Usado só
    /// para extensão que a tabela NÃO conhece (PDF salvo como ".dat", sem extensão, ".pdf.part"...): extensão conhecida
    /// segue o classificador, sem ler nada. Qualquer falha de leitura (inexistente, pasta, travado, sem permissão) ->
    /// false: quem chama mostra a mensagem de tipo não suportado. Síncrono (1 KB); a VM chama fora da UI.
    public static bool ConteudoEhPdf(string? caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho)) return false;
        try
        {
            using var fs = new FileStream(caminho, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1);
            Span<byte> inicio = stackalloc byte[mPdf.Documents.PdfEnvelope.JanelaDoCabecalho];
            int lidos = fs.ReadAtLeast(inicio, inicio.Length, throwOnEndOfStream: false);
            return mPdf.Documents.PdfEnvelope.TemCabecalhoPdf(inicio[..lidos]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                      or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// Revisão final M12: tipo pela extensão e, para extensão DESCONHECIDA, pelo conteúdo (PDF com "%PDF-" no 1º KB
    /// -> `Pdf`; senão `NaoSuportado`). Ponto ÚNICO do "PDF de extensão estranha" para Abrir, arrastar, Juntar e
    /// Inserir. Extensão conhecida não lê nada; desconhecida lê 1 KB — chamar fora da thread da UI.
    public static TipoDeArquivo TipoComConteudo(string? caminho)
    {
        var tipo = TipoDe(caminho);
        return tipo == TipoDeArquivo.NaoSuportado && ConteudoEhPdf(caminho) ? TipoDeArquivo.Pdf : tipo;
    }

    /// `TipoComConteudo` + arquivo inexistente vira `FileNotFoundException` (a mensagem "não foi encontrado" em vez de
    /// "não é um tipo que o mPDF abre" — revisão M14). Só para extensão desconhecida: as conhecidas seguem o fluxo de
    /// cada fachada, que já trata o inexistente.
    private static TipoDeArquivo TipoParaConverter(string caminho)
    {
        var tipo = TipoDe(caminho);
        if (tipo != TipoDeArquivo.NaoSuportado) return tipo;
        if (!File.Exists(caminho)) throw new FileNotFoundException("Arquivo não encontrado.", caminho);
        return ConteudoEhPdf(caminho) ? TipoDeArquivo.Pdf : TipoDeArquivo.NaoSuportado;
    }

    // ---- filtros dos diálogos ----------------------------------------------------------------------

    private static string Padroes(Func<TipoDeArquivo, bool> filtro) =>
        string.Join(";", Tabela.Where(t => filtro(t.Tipo)).Select(t => "*" + t.Extensao));

    private static string Grupo(string rotulo, Func<TipoDeArquivo, bool> filtro)
    {
        string p = Padroes(filtro);
        return $"{rotulo} ({p})|{p}";
    }

    /// Filtro dos diálogos de Abrir, Juntar e Inserir — "Todos os suportados" primeiro (é o selecionado ao abrir o
    /// diálogo), depois um grupo por tipo. Montado da MESMA tabela do classificador: um tipo novo entra nos dois.
    public static string FiltroDeAbertura { get; } = string.Join("|",
        $"Todos os suportados|{Padroes(_ => true)}",
        Grupo("PDF", t => t == TipoDeArquivo.Pdf),
        Grupo("Imagens", t => t == TipoDeArquivo.Imagem),
        Grupo("Textos", t => t is TipoDeArquivo.Texto or TipoDeArquivo.Csv or TipoDeArquivo.Rtf),
        Grupo("SVG", t => t == TipoDeArquivo.Svg));

    // ---- mensagens / rótulos -----------------------------------------------------------------------

    public static string MensagemNaoSuportado(string caminho) =>
        $"'{Path.GetFileName(caminho)}' não é um tipo de arquivo que o mPDF abre. " + TiposAceitos;

    private const string TiposAceitos = "Tipos aceitos: PDF; imagens JPG, PNG, BMP, GIF, TIFF, WEBP, HEIC e SVG; textos TXT, CSV e RTF.";

    /// Vários arquivos ignorados de uma vez (arrastar e soltar): um só aviso nomeando todos.
    public static string MensagemNaoSuportados(IReadOnlyList<string> caminhos) => caminhos.Count == 1
        ? MensagemNaoSuportado(caminhos[0])
        : $"{caminhos.Count} arquivos não foram abertos porque não são de um tipo que o mPDF abre: " +
          string.Join(", ", caminhos.Select(c => $"'{Path.GetFileName(c)}'")) + ". " + TiposAceitos;

    /// Sufixo da linha da lista do Juntar: "(imagem)", "(SVG)", "(texto)", "(CSV)", "(RTF)"; PDF e não suportado ->
    /// null (sem sufixo).
    public static string? RotuloDeConversao(string? caminho) => TipoDe(caminho) switch
    {
        TipoDeArquivo.Imagem => "(imagem)",
        TipoDeArquivo.Svg => "(SVG)",
        TipoDeArquivo.Texto => "(texto)",
        TipoDeArquivo.Csv => "(CSV)",
        TipoDeArquivo.Rtf => "(RTF)",
        _ => null,
    };

    internal static string AvisoRtf(string caminho, int descartados) =>
        $"{descartados} imagem(ns)/objeto(s) do RTF '{Path.GetFileName(caminho)}' não foram incluídos no PDF.";

    // ---- conversão ---------------------------------------------------------------------------------

    /// Lê `caminho` como PDF pronto para o motor: PDF (inclusive de extensão desconhecida com conteúdo PDF —
    /// `TipoComConteudo`) -> bytes crus (nada é convertido); imagem/SVG/TXT/CSV/RTF -> a fachada do tipo, fora da
    /// thread da UI. Toda falha sai como `PdfEditingException` pt-BR NOMEANDO o arquivo
    /// (inclusive arquivo inexistente, travado, sem permissão e tipo não suportado) — nunca uma exceção crua do .NET.
    public static async Task<ArquivoConvertido> ConvertToPdfAsync(string caminho, IPdfEditor editor)
    {
        try
        {
            var tipo = TipoDe(caminho);
            if (tipo == TipoDeArquivo.NaoSuportado) tipo = await Task.Run(() => TipoParaConverter(caminho)).ConfigureAwait(false);
            return tipo switch
            {
                TipoDeArquivo.Pdf => new(await Task.Run(() => File.ReadAllBytes(caminho)).ConfigureAwait(false), null),
                TipoDeArquivo.Imagem => new(await ImageImport.ConvertToPdfAsync(caminho, editor).ConfigureAwait(false), null),
                TipoDeArquivo.Svg => new(await SvgImport.ConvertToPdfAsync(caminho, editor).ConfigureAwait(false), null),
                TipoDeArquivo.Texto or TipoDeArquivo.Csv =>
                    new(await TextoImport.ConvertToPdfAsync(caminho, editor).ConfigureAwait(false), null),
                TipoDeArquivo.Rtf => ComAvisoRtf(caminho, await RtfImport.ConvertToPdfComRelatorioAsync(caminho, editor).ConfigureAwait(false)),
                _ => throw new PdfEditingException(MensagemNaoSuportado(caminho)),
            };
        }
        catch (Exception ex) when (Traduzir(caminho, ex) is { } traduzida) { throw traduzida; }
    }

    /// Versão síncrona de `ConvertToPdfAsync` — para quem já está DENTRO de um `Task.Run` processando vários
    /// arquivos de uma vez (Juntar). Mesmas mensagens.
    public static ArquivoConvertido ConvertToPdf(string caminho, IPdfEditor editor)
    {
        try
        {
            var tipo = TipoParaConverter(caminho);
            return tipo switch
            {
                TipoDeArquivo.Pdf => new(File.ReadAllBytes(caminho), null),
                TipoDeArquivo.Imagem => new(ImageImport.ConvertToPdf(caminho, editor), null),
                TipoDeArquivo.Svg => new(SvgImport.ConvertToPdf(caminho, editor), null),
                TipoDeArquivo.Texto or TipoDeArquivo.Csv => new(TextoImport.ConvertToPdf(caminho, editor), null),
                TipoDeArquivo.Rtf => ComAvisoRtf(caminho, RtfImport.ConvertToPdfComRelatorio(caminho, editor)),
                _ => throw new PdfEditingException(MensagemNaoSuportado(caminho)),
            };
        }
        catch (Exception ex) when (Traduzir(caminho, ex) is { } traduzida) { throw traduzida; }
    }

    private static ArquivoConvertido ComAvisoRtf(string caminho, (byte[] Pdf, int ElementosDescartados) r) =>
        new(r.Pdf, r.ElementosDescartados > 0 ? AvisoRtf(caminho, r.ElementosDescartados) : null);

    /// Registro do detalhe técnico de uma falha INESPERADA (o usuário só vê a frase genérica pt-BR). Produção:
    /// `CrashLog.Append` (%AppData%\mPDF\logs\erros.log, nunca lança). Costura de teste (os testes do App rodam em
    /// série — `xunit.runner.json`).
    internal static Action<Exception> RegistrarFalhaInesperada { get; set; } = CrashLog.Append;

    /// Falhas de disco -> pt-BR nomeando o arquivo (mesmos textos que o Juntar já usava, revisão N3). Mensagem das
    /// fachadas que não cita o arquivo ganha o nome na frente. `null` = deixa a exceção seguir como está (já é pt-BR
    /// e já nomeia o arquivo, ou é a instrução de instalação do codec). Revisão final I2: QUALQUER outro tipo (GDI+
    /// `ExternalException`, COM/WIC, XML, `NotSupportedException`, `InvalidCast`, cancelamento...) vira a frase genérica
    /// pt-BR nomeando o arquivo — o texto cru (em inglês) nunca chega ao usuário; o detalhe vai para o registro.
    private static Exception? Traduzir(string caminho, Exception ex)
    {
        string nome = Path.GetFileName(caminho);
        switch (ex)
        {
            case FileNotFoundException or DirectoryNotFoundException:
                return new PdfEditingException($"'{nome}' não foi encontrado.", ex);
            case UnauthorizedAccessException:
                return new PdfEditingException($"Sem permissão para ler '{nome}'.", ex);
            case IOException:
                return new PdfEditingException($"'{nome}' não pôde ser lido — pode estar aberto em outro programa.", ex);
            case OutOfMemoryException:
                return new PdfEditingException($"Não foi possível converter '{nome}': o arquivo é grande demais para converter.", ex);
            case CodecDeImagemAusenteException:
                return null; // instrução de instalação: vale para qualquer arquivo daquele formato, vai inteira
            case PdfEditingException p when !p.Message.Contains(nome, StringComparison.OrdinalIgnoreCase):
                return new PdfEditingException($"Não foi possível converter '{nome}': {p.Message}", ex);
            case PdfEditingException:
                return null; // já pt-BR e já nomeia o arquivo
            default:
                RegistrarFalhaInesperada(ex);
                return new PdfEditingException(
                    $"Não foi possível converter '{nome}': o arquivo está corrompido ou usa recursos que não são suportados.", ex);
        }
    }
}
