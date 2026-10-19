using System.IO;
using System.Text;
using mPdf.App.Services;
using mPdf.Editing;
using mPdf.Rendering;
using Xunit;

namespace mPdf.App.Tests;

/// Abrir imagens e textos, Task 5 (2026-10-17): classificador ÚNICO `ImportacaoDeArquivos` (tipo por extensão, filtros
/// dos diálogos, roteamento da conversão) e fachada `SvgImport`. Fixtures sintéticas em pasta temporária.
public class ImportacaoDeArquivosTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-import-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Arquivo(string nome, byte[] conteudo)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, conteudo);
        return p;
    }

    private string Arquivo(string nome, string conteudo) => Arquivo(nome, Encoding.UTF8.GetBytes(conteudo));

    // ---- classificador -----------------------------------------------------------------------------

    [Theory]
    [InlineData(@"C:\x\a.pdf", TipoDeArquivo.Pdf)]
    [InlineData(@"C:\x\A.PDF", TipoDeArquivo.Pdf)]
    [InlineData(@"C:\x\foto.jpg", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\FOTO.JPEG", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.Png", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.bmp", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.GIF", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.tif", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.TIFF", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.webp", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.HEIC", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\f.heif", TipoDeArquivo.Imagem)]
    [InlineData(@"C:\x\d.svg", TipoDeArquivo.Svg)]
    [InlineData(@"C:\x\d.SVGZ", TipoDeArquivo.Svg)]
    [InlineData(@"C:\x\n.txt", TipoDeArquivo.Texto)]
    [InlineData(@"C:\x\N.TXT", TipoDeArquivo.Texto)]
    [InlineData(@"C:\x\t.csv", TipoDeArquivo.Csv)]
    [InlineData(@"C:\x\t.CSV", TipoDeArquivo.Csv)]
    [InlineData(@"C:\x\r.rtf", TipoDeArquivo.Rtf)]
    [InlineData(@"C:\x\r.RTF", TipoDeArquivo.Rtf)]
    [InlineData(@"C:\x\w.docx", TipoDeArquivo.NaoSuportado)]
    [InlineData(@"C:\x\semextensao", TipoDeArquivo.NaoSuportado)]
    [InlineData(@"txt", TipoDeArquivo.NaoSuportado)] // um arquivo chamado "txt" não tem extensão
    [InlineData(@"C:\x\a.txt.docx", TipoDeArquivo.NaoSuportado)]
    [InlineData(@"C:\x\a.docx.pdf", TipoDeArquivo.Pdf)]
    [InlineData("", TipoDeArquivo.NaoSuportado)]
    [InlineData(null, TipoDeArquivo.NaoSuportado)]
    public void TipoDe_PelaExtensao(string? caminho, TipoDeArquivo esperado) =>
        Assert.Equal(esperado, ImportacaoDeArquivos.TipoDe(caminho));

    [Theory]
    [InlineData(".svg", TipoDeArquivo.Svg)]
    [InlineData("svg", TipoDeArquivo.Svg)]
    [InlineData("SVG", TipoDeArquivo.Svg)]
    [InlineData(".RTF", TipoDeArquivo.Rtf)]
    [InlineData("csv", TipoDeArquivo.Csv)]
    [InlineData("TIFF", TipoDeArquivo.Imagem)]
    [InlineData("pdf", TipoDeArquivo.Pdf)]
    [InlineData(" .txt ", TipoDeArquivo.Texto)]
    [InlineData("doc", TipoDeArquivo.NaoSuportado)]
    [InlineData(".", TipoDeArquivo.NaoSuportado)]
    [InlineData("", TipoDeArquivo.NaoSuportado)]
    [InlineData(null, TipoDeArquivo.NaoSuportado)]
    public void TipoDaExtensao_ComOuSemPonto_QualquerCaixa(string? ext, TipoDeArquivo esperado) =>
        Assert.Equal(esperado, ImportacaoDeArquivos.TipoDaExtensao(ext));

    [Fact] // as fachadas consultam a MESMA tabela (nenhuma mantém lista própria)
    public void Fachadas_ConcordamComOClassificador()
    {
        foreach (var nome in new[] { "a.jpg", "a.heic", "a.svg", "a.svgz", "a.txt", "a.csv", "a.rtf", "a.pdf", "a.docx" })
        {
            var tipo = ImportacaoDeArquivos.TipoDe(nome);
            Assert.Equal(tipo == TipoDeArquivo.Imagem, ImageImport.IsImagePath(nome));
            Assert.Equal(tipo == TipoDeArquivo.Svg, SvgImport.IsSvgPath(nome));
            Assert.Equal(tipo is TipoDeArquivo.Texto or TipoDeArquivo.Csv, TextoImport.IsTextoPath(nome));
            Assert.Equal(tipo == TipoDeArquivo.Rtf, RtfImport.IsRtfPath(nome));
        }
    }

    [Theory]
    [InlineData("a.pdf", false)]
    [InlineData("a.jpg", true)]
    [InlineData("a.svg", true)]
    [InlineData("a.csv", true)]
    [InlineData("a.rtf", true)]
    [InlineData("a.docx", false)]
    public void PrecisaConverter(string nome, bool esperado) =>
        Assert.Equal(esperado, ImportacaoDeArquivos.PrecisaConverter(nome));

    // ---- filtros -----------------------------------------------------------------------------------

    [Fact]
    public void FiltroDeAbertura_TodosOsSuportadosPrimeiro_DepoisUmGrupoPorTipo()
    {
        const string todos = "*.pdf;*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic;*.heif;*.svg;*.svgz;*.txt;*.csv;*.rtf";
        const string imagens = "*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic;*.heif";
        Assert.Equal(
            $"Todos os suportados|{todos}|" +
            "PDF (*.pdf)|*.pdf|" +
            $"Imagens ({imagens})|{imagens}|" +
            "Textos (*.txt;*.csv;*.rtf)|*.txt;*.csv;*.rtf|" +
            "SVG (*.svg;*.svgz)|*.svg;*.svgz",
            ImportacaoDeArquivos.FiltroDeAbertura);
    }

    [Fact] // Abrir, Inserir (FileDialogService.PickPdfToOpen) e Juntar (MergeFilesDialog) usam o MESMO filtro
    public void Dialogos_AbrirInserirEJuntar_UsamOFiltroDeAbertura()
    {
        Assert.Equal(ImportacaoDeArquivos.FiltroDeAbertura, FileDialogService.FiltroAbrir);
        Assert.Equal(ImportacaoDeArquivos.FiltroDeAbertura, mPdf.App.Views.MergeFilesDialog.FiltroArquivos);
    }

    [Fact] // pares rótulo|padrão bem formados (o OpenFileDialog lança ArgumentException com número ímpar de partes)
    public void FiltroDeAbertura_AceitoPeloOpenFileDialog()
    {
        Assert.Equal(0, ImportacaoDeArquivos.FiltroDeAbertura.Split('|').Length % 2);
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = ImportacaoDeArquivos.FiltroDeAbertura }; // não lança
        Assert.Equal(ImportacaoDeArquivos.FiltroDeAbertura, dlg.Filter);
    }

    [Fact] // o filtro e o classificador vêm da mesma tabela: todo padrão do "Todos" é um tipo suportado e vice-versa
    public void FiltroDeAbertura_CobreExatamenteOsTiposSuportados()
    {
        var todos = ImportacaoDeArquivos.FiltroDeAbertura.Split('|')[1].Split(';');
        Assert.All(todos, p => Assert.NotEqual(TipoDeArquivo.NaoSuportado, ImportacaoDeArquivos.TipoDaExtensao(p.TrimStart('*'))));
        foreach (var tipo in Enum.GetValues<TipoDeArquivo>().Where(t => t != TipoDeArquivo.NaoSuportado))
            Assert.Contains(todos, p => ImportacaoDeArquivos.TipoDaExtensao(p.TrimStart('*')) == tipo);
    }

    // ---- ponte do arrastar e soltar (Views.ArquivosArrastados) --------------------------------------

    [Fact] // TODOS os arquivos soltos chegam ao VM (não só o 1º PDF, como era na tela de boas-vindas)
    public void ArquivosArrastados_DevolveTodosOsCaminhos()
    {
        var dados = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { @"C:\a.pdf", @"C:\b.jpg", @"C:\c.docx" });
        Assert.Equal(new[] { @"C:\a.pdf", @"C:\b.jpg", @"C:\c.docx" }, mPdf.App.Views.ArquivosArrastados.Caminhos(dados));
    }

    [Fact] // arrasto que não é de arquivo (texto) -> nada (a ponte não interfere)
    public void ArquivosArrastados_TextoArrastado_Vazio()
    {
        Assert.Empty(mPdf.App.Views.ArquivosArrastados.Caminhos(new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "olá")));
        Assert.Empty(mPdf.App.Views.ArquivosArrastados.Caminhos(null));
    }

    // ---- rótulos / mensagens -----------------------------------------------------------------------

    [Theory]
    [InlineData("a.jpg", "(imagem)")]
    [InlineData("a.SVG", "(SVG)")]
    [InlineData("a.txt", "(texto)")]
    [InlineData("a.csv", "(CSV)")]
    [InlineData("a.rtf", "(RTF)")]
    [InlineData("a.pdf", null)]
    [InlineData("a.docx", null)]
    public void RotuloDeConversao(string nome, string? esperado) =>
        Assert.Equal(esperado, ImportacaoDeArquivos.RotuloDeConversao(nome));

    [Fact]
    public void MensagemNaoSuportado_PtBrNomeiaOArquivoEListaOsTipos()
    {
        var msg = ImportacaoDeArquivos.MensagemNaoSuportado(@"C:\x\carta.docx");
        Assert.StartsWith("'carta.docx' não é um tipo de arquivo que o mPDF abre.", msg);
        foreach (var t in new[] { "PDF", "JPG", "PNG", "TIFF", "HEIC", "SVG", "TXT", "CSV", "RTF" }) Assert.Contains(t, msg);
    }

    // ---- roteamento da conversão -------------------------------------------------------------------

    [Fact]
    public async Task ConvertToPdfAsync_Pdf_DevolveBytesCrus_SemTocarNoMotor()
    {
        var p = Arquivo("doc.pdf", Fixtures.A4());
        var fake = new FakePdfEditor();
        var r = await ImportacaoDeArquivos.ConvertToPdfAsync(p, fake);
        Assert.Equal(Fixtures.A4(), r.Pdf);
        Assert.Null(r.Aviso);
        Assert.Empty(fake.ImageToPdfInputs);
    }

    [Theory]
    [InlineData("a.jpg")]
    [InlineData("a.svg")]
    [InlineData("a.txt")]
    [InlineData("a.csv")]
    [InlineData("a.rtf")]
    public async Task ConvertToPdfAsync_CadaTipo_ChegaAoConversorCerto(string nome)
    {
        var conteudo = nome switch
        {
            "a.jpg" => new byte[] { 0xFF, 0xD8, 0xFF },
            "a.svg" => Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>"),
            "a.csv" => Encoding.UTF8.GetBytes("a;b\n1;2\n"),
            "a.rtf" => Encoding.ASCII.GetBytes(@"{\rtf1\ansi Ol\'e1\par}"),
            _ => Encoding.UTF8.GetBytes("olá"),
        };
        var p = Arquivo(nome, conteudo);
        var fake = new FakePdfEditor { ImageToPdfResult = Fixtures.ThirtyPages() };

        var r = await ImportacaoDeArquivos.ConvertToPdfAsync(p, fake);

        Assert.Equal(Fixtures.ThirtyPages(), r.Pdf);
        Assert.Equal(nome == "a.jpg" ? 1 : 0, fake.ImageToPdfInputs.Count);
        Assert.Equal(nome == "a.svg" ? 1 : 0, fake.SvgToPdfInputs.Count);
        Assert.Equal(nome == "a.txt" ? 1 : 0, fake.TextoParaPdfInputs.Count);
        Assert.Equal(nome == "a.csv" ? 1 : 0, fake.CsvParaPdfInputs.Count);
        Assert.Equal(nome == "a.rtf" ? 1 : 0, fake.DocumentoFormatadoParaPdfInputs.Count);
    }

    // ---- PDF com extensão desconhecida (Task 6) ----------------------------------------------------

    [Theory]
    [InlineData("relatorio.dat")]
    [InlineData("semextensao")]
    [InlineData("baixado.PDF_")]
    public void ConteudoEhPdf_PdfComExtensaoEstranha_Verdadeiro(string nome) =>
        Assert.True(ImportacaoDeArquivos.ConteudoEhPdf(Arquivo(nome, Fixtures.A4())));

    [Fact] // lixo antes do cabeçalho, dentro dos 1024 bytes (tolerância do PDFium) -> PDF; depois -> não
    public void ConteudoEhPdf_JanelaDe1024Bytes()
    {
        Assert.True(ImportacaoDeArquivos.ConteudoEhPdf(Arquivo("a.bin", new byte[1019].Concat(Fixtures.A4()).ToArray())));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(Arquivo("b.bin", new byte[1020].Concat(Fixtures.A4()).ToArray())));
    }

    [Fact] // não é PDF / vazio / inexistente / pasta / travado sem compartilhamento -> falso, nunca exceção
    public void ConteudoEhPdf_NaoPdfOuIlegivel_Falso()
    {
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(Arquivo("carta.docx", new byte[] { 0x50, 0x4B, 3, 4 })));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(Arquivo("vazio.dat", Array.Empty<byte>())));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(Path.Combine(_dir, "nao-existe.dat")));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(_dir));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(""));
        Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(null));
        var travado = Arquivo("travado.dat", Fixtures.A4());
        using (new FileStream(travado, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(ImportacaoDeArquivos.ConteudoEhPdf(travado));
    }

    [Fact] // lê SÓ o começo: um arquivo enorme não é carregado (o PDF do teste tem o cabeçalho no byte 0)
    public void ConteudoEhPdf_ArquivoGrande_LeSoOComeco()
    {
        var p = Path.Combine(_dir, "grande.dat");
        using (var fs = new FileStream(p, FileMode.CreateNew))
        {
            fs.Write(Fixtures.A4());
            fs.SetLength(2L * 1024 * 1024 * 1024); // 2 GB esparso
        }
        long antes = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(ImportacaoDeArquivos.ConteudoEhPdf(p));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - antes < 1024 * 1024, "leu muito mais que o cabeçalho");
    }

    [Fact]
    public async Task ConvertToPdfAsync_NaoSuportado_MensagemPtBr()
    {
        var p = Arquivo("carta.docx", new byte[] { 1, 2, 3 });
        var ex = await Assert.ThrowsAsync<PdfEditingException>(() => ImportacaoDeArquivos.ConvertToPdfAsync(p, new FakePdfEditor()));
        Assert.Equal(ImportacaoDeArquivos.MensagemNaoSuportado(p), ex.Message);
    }

    [Theory]
    [InlineData("sumiu.txt")]
    [InlineData("sumiu.svg")]
    [InlineData("sumiu.rtf")]
    [InlineData("sumiu.png")]
    [InlineData("sumiu.pdf")]
    public async Task ConvertToPdfAsync_ArquivoInexistente_MensagemPtBrComONome(string nome)
    {
        var ex = await Assert.ThrowsAsync<PdfEditingException>(() =>
            ImportacaoDeArquivos.ConvertToPdfAsync(Path.Combine(_dir, nome), new FakePdfEditor()));
        Assert.Equal($"'{nome}' não foi encontrado.", ex.Message);
    }

    [Fact]
    public async Task ConvertToPdfAsync_ArquivoTravado_MensagemPtBrComONome()
    {
        var p = Arquivo("travado.csv", "a;b\n");
        using var trava = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None);
        var ex = await Assert.ThrowsAsync<PdfEditingException>(() => ImportacaoDeArquivos.ConvertToPdfAsync(p, new FakePdfEditor()));
        Assert.Contains("'travado.csv'", ex.Message);
    }

    [Fact] // mensagem do motor sem o nome do arquivo ganha o nome
    public async Task ConvertToPdfAsync_FalhaDoMotor_NomeiaOArquivo()
    {
        var p = Arquivo("desenho.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>");
        var fake = new FakePdfEditor { ThrowOnImageToPdf = new PdfEditingException("Não foi possível converter o SVG: quebrado.") };
        var ex = await Assert.ThrowsAsync<PdfEditingException>(() => ImportacaoDeArquivos.ConvertToPdfAsync(p, fake));
        Assert.Equal("Não foi possível converter 'desenho.svg': quebrado.", ex.Message);
    }

    // ---- revisão final I2: nenhuma exceção sai crua (em inglês, sem o nome do arquivo) -------------------------------

    public static TheoryData<string, Exception> ExcecoesInesperadas()
    {
        var dados = new TheoryData<string, Exception>();
        Exception[] excecoes =
        [
            new System.Runtime.InteropServices.ExternalException("A generic error occurred in GDI+."),
            new System.Runtime.InteropServices.COMException("Exception from HRESULT: 0x88982F50"),
            new NotSupportedException("No imaging component suitable to complete this operation was found."),
            new InvalidCastException("Unable to cast object."),
            new OverflowException("Arithmetic operation resulted in an overflow."),
            new System.Xml.XmlException("Data at the root level is invalid."),
            new NullReferenceException("Object reference not set to an instance of an object."),
            new InvalidOperationException("Operation is not valid due to the current state of the object."),
            new ArgumentException("Value does not fall within the expected range."),
            new IndexOutOfRangeException("Index was outside the bounds of the array."),
            new KeyNotFoundException("The given key was not present in the dictionary."),
            new FormatException("Input string was not in a correct format."),
            new OperationCanceledException("The operation was canceled."),
            new Exception("Something unexpected happened."),
        ];
        foreach (var nome in new[] { "a.svg", "a.txt", "a.csv", "a.rtf" })
            foreach (var ex in excecoes) dados.Add(nome, ex);
        return dados;
    }

    [Theory] // qualquer tipo de exceção do motor/decodificador -> PdfEditingException pt-BR NOMEANDO o arquivo; o
             // detalhe técnico vai para o registro de erros (CrashLog), não para o usuário
    [MemberData(nameof(ExcecoesInesperadas))]
    public async Task ConvertToPdf_ExcecaoInesperada_PtBrComONome_DetalheNoRegistro(string nome, Exception lancada)
    {
        var conteudo = nome switch
        {
            "a.svg" => "<svg xmlns='http://www.w3.org/2000/svg'/>",
            "a.csv" => "a;b\n1;2\n",
            "a.rtf" => @"{\rtf1\ansi x\par}",
            _ => "olá",
        };
        var p = Arquivo(nome, conteudo);
        var registradas = new List<Exception>();
        var anterior = ImportacaoDeArquivos.RegistrarFalhaInesperada;
        ImportacaoDeArquivos.RegistrarFalhaInesperada = registradas.Add;
        try
        {
            var fake = new FakePdfEditor { ThrowOnImageToPdf = lancada };
            var assincrona = await Assert.ThrowsAsync<PdfEditingException>(() => ImportacaoDeArquivos.ConvertToPdfAsync(p, fake));
            var sincrona = Assert.Throws<PdfEditingException>(() => ImportacaoDeArquivos.ConvertToPdf(p, fake));
            foreach (var ex in new[] { assincrona, sincrona })
            {
                Assert.Equal($"Não foi possível converter '{nome}': o arquivo está corrompido ou usa recursos que não são suportados.", ex.Message);
                Assert.DoesNotContain(lancada.Message, ex.Message);
            }
            Assert.Equal(2, registradas.Count);
            Assert.All(registradas, r => Assert.Same(lancada, r));
        }
        finally { ImportacaoDeArquivos.RegistrarFalhaInesperada = anterior; }
    }

    [Fact] // a sonda Gdi_Cru da revisão: RTF com WMF fora da 1ª posição -> antes, ExternalException crua do GDI+
    public async Task ConvertToPdf_RtfComWmf_NaoVazaGdi()
    {
        var p = Arquivo("wmf-b0.rtf", Encoding.ASCII.GetBytes(@"{\rtf1\ansi A{\b0\pict\wmetafile8 0102030405}B\par}"));
        var r = await ImportacaoDeArquivos.ConvertToPdfAsync(p, new FakePdfEditor());
        Assert.Equal("1 imagem(ns)/objeto(s) do RTF 'wmf-b0.rtf' não foram incluídos no PDF.", r.Aviso);
    }

    [Fact] // RTF com imagem: o aviso diz quantos elementos ficaram de fora
    public async Task ConvertToPdfAsync_RtfComImagem_DevolveAviso()
    {
        var p = Arquivo("carta.rtf", Encoding.ASCII.GetBytes(
            @"{\rtf1\ansi antes {\pict\pngblip\picw10\pich10 89504e470d0a1a0a} depois\par}"));
        var r = await ImportacaoDeArquivos.ConvertToPdfAsync(p, new FakePdfEditor());
        Assert.Equal("1 imagem(ns)/objeto(s) do RTF 'carta.rtf' não foram incluídos no PDF.", r.Aviso);

        var sync = ImportacaoDeArquivos.ConvertToPdf(p, new FakePdfEditor());
        Assert.Equal(r.Aviso, sync.Aviso);
    }

    [Fact]
    public async Task ConvertToPdfAsync_RtfSemImagem_SemAviso()
    {
        var p = Arquivo("limpo.rtf", Encoding.ASCII.GetBytes(@"{\rtf1\ansi s\'f3 texto\par}"));
        Assert.Null((await ImportacaoDeArquivos.ConvertToPdfAsync(p, new FakePdfEditor())).Aviso);
    }

    // ---- SvgImport ---------------------------------------------------------------------------------

    [Fact] // motor REAL: SVG vetorial com texto -> PDF de 1 página com o texto extraível
    public void SvgImport_MotorReal_TextoExtraivel()
    {
        var p = Arquivo("logo.svg",
            "<svg xmlns='http://www.w3.org/2000/svg' width='200' height='100'><rect width='200' height='100' fill='#36c'/>" +
            "<text x='10' y='50' font-family='Helvetica' font-size='20'>Olá mPDF</text></svg>");
        var pdf = SvgImport.ConvertToPdf(p, PdfEditorFactory.Create());
        using var r = new PdfDocumentRenderer(pdf);
        Assert.Equal(1, r.PageCount);
        Assert.Contains("Olá mPDF", r.GetTextPage(0).Text);
    }

    [Fact] // tamanho conferido ANTES de ler: arquivo de 21 MB (esparso) nem chega ao motor
    public void SvgImport_AcimaDe20MB_RecusaSemLer()
    {
        var p = Path.Combine(_dir, "grande.svg");
        using (var fs = File.Create(p)) fs.SetLength(21L * 1024 * 1024);
        var fake = new FakePdfEditor();
        var ex = Assert.Throws<PdfEditingException>(() => SvgImport.ConvertToPdf(p, fake));
        Assert.StartsWith("Não foi possível converter 'grande.svg': o arquivo tem 21,0 MB; o limite é 20 MB.", ex.Message);
        Assert.Empty(fake.SvgToPdfInputs);
    }

    [Fact] // exatamente 20 MB ainda passa da fachada para o motor
    public void SvgImport_Exatos20MB_ChegaAoMotor()
    {
        var p = Path.Combine(_dir, "limite.svg");
        using (var fs = File.Create(p)) fs.SetLength(SvgImport.MaxBytes);
        var fake = new FakePdfEditor();
        SvgImport.ConvertToPdf(p, fake);
        Assert.Single(fake.SvgToPdfInputs);
    }

    [Fact]
    public void SvgImport_Invalido_MotorReal_MensagemPtBrComONome()
    {
        var p = Arquivo("ruim.svg", "isto não é svg");
        var ex = Assert.Throws<PdfEditingException>(() => SvgImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.StartsWith("Não foi possível converter 'ruim.svg': ", ex.Message);
    }

    [Fact] // validação 6b: o quebrado.svg da geradora de amostras abria como A4 em branco — agora é recusado
    public void SvgImport_QuebradoDaValidacao_MotorReal_NaoEUmSvgValido()
    {
        var p = Arquivo("quebrado.svg", "<svg><rect></svg");
        var ex = Assert.Throws<PdfEditingException>(() => SvgImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível converter 'quebrado.svg': o arquivo está corrompido ou não é um SVG válido.", ex.Message);
    }

    [Fact]
    public async Task SvgImport_Async_RodaForaDaThreadChamadora()
    {
        var p = Arquivo("t.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>");
        int chamadora = Environment.CurrentManagedThreadId;
        var fake = new FakePdfEditor();
        await SvgImport.ConvertToPdfAsync(p, fake);
        Assert.NotNull(fake.SvgToPdfThreadId);
        Assert.NotEqual(chamadora, fake.SvgToPdfThreadId);
    }

    [Fact]
    public void SvgImport_Inexistente_FileNotFound() =>
        Assert.Throws<FileNotFoundException>(() => SvgImport.ConvertToPdf(Path.Combine(_dir, "nada.svg"), new FakePdfEditor()));
}
