using System.IO;
using System.Text;
using mPdf.App.Services;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Rendering;

namespace mPdf.App.Tests;

/// Abrir textos, Task 3 (2026-10-17): fachada `TextoImport` do App — lê o arquivo (`DecodificacaoDeTexto`), lê o CSV
/// (`LeitorCsv`) e chama o motor (`TextoParaPdf`/`CsvParaPdf`). É o que a Task 5 vai rotear em OpenPath/Juntar/Inserir.
/// Toda falha sai como `PdfEditingException` pt-BR NOMEANDO o arquivo. Fixtures sintéticas em pasta temporária.
public class TextoImportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-texto-").FullName;
    private static readonly Encoding Win1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Arquivo(string nome, byte[] conteudo)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, conteudo);
        return p;
    }

    private static string TextoDoPdf(byte[] pdf)
    {
        using var r = new PdfDocumentRenderer(pdf);
        return string.Concat(Enumerable.Range(0, r.PageCount).Select(i => r.GetTextPage(i).Text));
    }

    [Theory]
    [InlineData("a.txt", true)]
    [InlineData("B.TXT", true)]
    [InlineData("dados.csv", true)]
    [InlineData("DADOS.CSV", true)]
    [InlineData("x.rtf", false)]
    [InlineData("x.pdf", false)]
    [InlineData("x.txt.pdf", false)]
    [InlineData("txt", false)]
    public void IsTextoPath(string nome, bool esperado) => Assert.Equal(esperado, TextoImport.IsTextoPath(nome));

    [Fact]
    public void Txt_Windows1252_ViraPdfComAcentos()
    {
        var p = Arquivo("nota.txt", Win1252.GetBytes("Relatório de ação\r\nPreço: € 10,00\r\n"));
        var pdf = TextoImport.ConvertToPdf(p, PdfEditorFactory.Create());
        var texto = TextoDoPdf(pdf);
        Assert.Contains("Relatório de ação", texto);
        Assert.Contains("€ 10,00", texto);
    }

    [Fact]
    public void Txt_Utf16ComBom()
    {
        var p = Arquivo("u16.txt", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("olá “mundo”")).ToArray());
        Assert.Contains("olá “mundo”", TextoDoPdf(TextoImport.ConvertToPdf(p, PdfEditorFactory.Create())));
    }

    [Fact]
    public void Csv_ExcelPtBr_ComBomESep_ChegaAoMotorComCabecalho()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("sep=;\r\nNome;Valor\r\nJoão;1.234,56\r\n\"Silva; Ana\";-5,00\r\n")).ToArray();
        var p = Arquivo("planilha.csv", bytes);
        var fake = new FakePdfEditor();
        TextoImport.ConvertToPdf(p, fake);
        var (linhas, cabecalho) = Assert.Single(fake.CsvParaPdfInputs);
        Assert.True(cabecalho);
        Assert.Equal(3, linhas.Count);
        Assert.Equal(["Nome", "Valor"], linhas[0]);
        Assert.Equal(["Silva; Ana", "-5,00"], linhas[2]);
        Assert.Empty(fake.TextoParaPdfInputs);
    }

    [Fact]
    public void Csv_MotorReal_TabelaComCabecalho()
    {
        var p = Arquivo("t.csv", Win1252.GetBytes("Município;Total\r\nSão José;1.234,56\r\n"));
        var texto = TextoDoPdf(TextoImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Contains("Município", texto);
        Assert.Contains("São José", texto);
        Assert.Contains("1.234,56", texto);
    }

    [Fact] // revisão final I3: extrato com título -> título vai como preâmbulo, cabeçalho e valores intactos
    public void Csv_ExtratoComTitulo_PreambuloChegaAoMotor_ValoresIntactos()
    {
        var p = Arquivo("extrato.csv", Win1252.GetBytes("Extrato, conta 1234-5\r\nData;Histórico;Valor\r\n01/02;PIX;1.234,56\r\n02/02;TED;-50,00\r\n"));
        var fake = new FakePdfEditor();
        TextoImport.ConvertToPdf(p, fake);
        Assert.Equal(["Extrato, conta 1234-5"], Assert.Single(fake.CsvParaPdfPreambulos)!);
        var (linhas, _) = Assert.Single(fake.CsvParaPdfInputs);
        Assert.Equal(["Data", "Histórico", "Valor"], linhas[0]);
        Assert.Equal(["01/02", "PIX", "1.234,56"], linhas[1]);

        var texto = TextoDoPdf(TextoImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Contains("Extrato, conta 1234-5", texto);
        Assert.Contains("1.234,56", texto);
    }

    [Fact]
    public void Txt_ChegaAoMotorNormalizado()
    {
        var fake = new FakePdfEditor();
        TextoImport.ConvertToPdf(Arquivo("a.txt", "a\r\nb\rc"u8.ToArray()), fake);
        Assert.Equal("a\nb\nc", Assert.Single(fake.TextoParaPdfInputs));
        Assert.Empty(fake.CsvParaPdfInputs);
    }

    [Fact]
    public void CsvVazio_MensagemNomeandoArquivo()
    {
        var p = Arquivo("vazio.csv", "\r\n\r\n"u8.ToArray());
        var ex = Assert.Throws<PdfEditingException>(() => TextoImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível converter 'vazio.csv': o arquivo está vazio.", ex.Message);
    }

    [Fact]
    public void CsvColunasDemais_MensagemDoLeitorNomeandoArquivo()
    {
        var p = Arquivo("largo.csv", Encoding.UTF8.GetBytes("a;b\n" + string.Join(";", Enumerable.Range(0, LeitorCsv.MaxColunas + 1))));
        var ex = Assert.Throws<PdfEditingException>(() => TextoImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.StartsWith("Não foi possível converter 'largo.csv': o CSV tem colunas demais", ex.Message);
        Assert.IsType<ArquivoDeTextoException>(ex.InnerException);
    }

    [Fact]
    public void TxtGrandeDemais_RecusaSemLer()
    {
        var p = Path.Combine(_dir, "enorme.txt");
        using (var fs = File.Create(p)) fs.SetLength(DecodificacaoDeTexto.MaxBytes + 1);
        var ex = Assert.Throws<PdfEditingException>(() => TextoImport.ConvertToPdf(p, new FakePdfEditor()));
        Assert.Equal("Não foi possível converter 'enorme.txt': o arquivo é grande demais para converter (o limite é 50 MB).", ex.Message);
    }

    [Fact]
    public void TxtPaginasDemais_MensagemDoMotorNomeandoArquivo()
    {
        var p = Arquivo("longo.txt", Encoding.ASCII.GetBytes(new string('\n', LimitesDeTexto.MaxPaginasTexto * 60 + 1) + "x"));
        var ex = Assert.Throws<PdfEditingException>(() => TextoImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível converter 'longo.txt': ele daria mais de 5.000 páginas.", ex.Message);
    }

    [Fact]
    public void ArquivoAusente_FileNotFound() =>
        Assert.Throws<FileNotFoundException>(() => TextoImport.ConvertToPdf(Path.Combine(_dir, "nao-existe.txt"), new FakePdfEditor()));

    [Fact]
    public void ArquivoBloqueado_MensagemPtBr()
    {
        var p = Arquivo("travado.txt", "x"u8.ToArray());
        using var trava = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var ex = Assert.Throws<PdfEditingException>(() => TextoImport.ConvertToPdf(p, new FakePdfEditor()));
        Assert.Equal("Não foi possível ler 'travado.txt': o arquivo está em uso por outro programa ou sem permissão de leitura.", ex.Message);
        Assert.IsAssignableFrom<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task ConvertToPdfAsync_MesmoResultado()
    {
        var fake = new FakePdfEditor();
        await TextoImport.ConvertToPdfAsync(Arquivo("a.txt", "oi"u8.ToArray()), fake);
        Assert.Equal("oi", Assert.Single(fake.TextoParaPdfInputs));
    }

    /// Os limites do leitor (Documents) e do motor (Editing) são os MESMOS números — senão um CSV passaria pelo leitor
    /// e seria recusado pelo motor com outra mensagem (ou vice-versa).
    [Fact]
    public void LimitesDoLeitorIguaisAosDoMotor()
    {
        Assert.Equal(LimitesDeTexto.MaxLinhasCsv, LeitorCsv.MaxLinhas);
        Assert.Equal(LimitesDeTexto.MaxColunasCsv, LeitorCsv.MaxColunas);
        Assert.Equal(LimitesDeTexto.MaxCaracteresPorCelulaCsv, LeitorCsv.MaxCaracteresPorCelula);
    }
}
