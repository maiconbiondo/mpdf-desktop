using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using mPdf.App.Services;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Rendering;
using Xunit.Abstractions;

namespace mPdf.App.Tests;

/// Abrir textos, Task 4 (2026-10-17): RTF -> modelo neutro (leitor do WPF numa thread STA dedicada) -> PDF (motor
/// real). Fixtures sintéticas em strings, com o cabeçalho que o WordPad grava. Oráculos: o modelo lido, e o PDF final
/// (extração/fonte/tamanho/cor de cada caractere pelo iText, render PDFium).
public class RtfImportTests(ITestOutputHelper saida) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-rtf-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    /// Cabeçalho do WordPad (Windows 11): \ansicpg1252, tabela de fontes/cores, \generator Riched20, \viewkind4\uc1.
    private const string CabecalhoWordPad =
        @"{\rtf1\ansi\ansicpg1252\deff0\nouicompat\deflang1046{\fonttbl{\f0\fnil\fcharset0 Calibri;}" +
        @"{\f1\froman\fprq2\fcharset0 Times New Roman;}{\f2\fmodern\fprq1\fcharset0 Courier New;}}" + "\r\n" +
        @"{\colortbl ;\red255\green0\blue0;\red0\green0\blue255;}" + "\r\n" +
        @"{\*\generator Riched20 10.0.22621}\viewkind4\uc1 " + "\r\n";

    private static string Doc(string corpo) => CabecalhoWordPad + corpo + "\r\n}\r\n\0";

    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);

    private string Arquivo(string nome, string rtf)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, B(rtf));
        return p;
    }

    private static DocumentoFormatado Ler(string rtf) => RtfImport.Ler(B(rtf), RtfImport.TempoMaximo).GetAwaiter().GetResult();

    private static IEnumerable<TrechoFormatado> Trechos(DocumentoFormatado d) => d.Paragrafos.SelectMany(p => p.Trechos);

    private static TrechoFormatado TrechoCom(DocumentoFormatado d, string texto) =>
        Trechos(d).FirstOrDefault(t => t.Texto.Contains(texto))
        ?? throw new Xunit.Sdk.XunitException($"'{texto}' não está no modelo: {string.Join(" / ", Trechos(d).Select(t => t.Texto))}");

    private static ParagrafoFormatado ParagrafoCom(DocumentoFormatado d, string texto) =>
        d.Paragrafos.First(p => string.Concat(p.Trechos.Select(t => t.Texto)).Contains(texto));

    private static string TextoDe(ParagrafoFormatado p) => string.Concat(p.Trechos.Select(t => t.Texto));

    private sealed record Car(int Pagina, string C, float X0, string Fonte, float Tamanho, float[] Cor);

    private sealed class Coletor(int pagina, List<Car> destino) : IEventListener
    {
        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is not TextRenderInfo info) return;
            foreach (var c in info.GetCharacterRenderInfos())
                destino.Add(new Car(pagina, c.GetText(), c.GetBaseline().GetStartPoint().Get(0),
                    c.GetFont().GetFontProgram().GetFontNames().GetFontName() ?? "",
                    c.GetFontSize() * c.GetTextMatrix().Get(0), c.GetFillColor().GetColorValue()));
        }

        public ICollection<EventType> GetSupportedEvents() => [EventType.RENDER_TEXT];
    }

    private static List<Car> Carac(byte[] pdf)
    {
        var lista = new List<Car>();
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            new PdfCanvasProcessor(new Coletor(p, lista)).ProcessPageContent(doc.GetPage(p));
        return lista;
    }

    private static List<Car> Palavra(List<Car> cs, string palavra)
    {
        for (int i = 0; i + palavra.Length <= cs.Count; i++)
            if (Enumerable.Range(0, palavra.Length).All(k => cs[i + k].C == palavra[k].ToString()))
                return cs.GetRange(i, palavra.Length);
        throw new Xunit.Sdk.XunitException($"'{palavra}' não foi desenhada");
    }

    private static string TextoDoPdf(byte[] pdf, int pagina = 0)
    {
        using var r = new PdfDocumentRenderer(pdf);
        return r.GetTextPage(pagina).Text;
    }

    private static int Paginas(byte[] pdf)
    {
        using var r = new PdfDocumentRenderer(pdf);
        return r.PageCount;
    }

    // ================================================================================================================
    // fachada
    // ================================================================================================================

    [Theory]
    [InlineData("a.rtf", true)]
    [InlineData("B.RTF", true)]
    [InlineData("x.txt", false)]
    [InlineData("x.rtf.pdf", false)]
    [InlineData("rtf", false)]
    [InlineData("x.doc", false)]
    public void IsRtfPath(string nome, bool esperado) => Assert.Equal(esperado, RtfImport.IsRtfPath(nome));

    [Fact]
    public void ArquivoInexistente_FileNotFound() =>
        Assert.Throws<FileNotFoundException>(() => RtfImport.ConvertToPdf(Path.Combine(_dir, "nao.rtf"), PdfEditorFactory.Create()));

    [Fact]
    public void NaoRtf_MensagemPtBrComONome()
    {
        var p = Arquivo("falso.rtf", "isto é um texto comum, não RTF");
        var ex = Assert.Throws<PdfEditingException>(() => RtfImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível converter 'falso.rtf': o arquivo não é um documento RTF válido.", ex.Message);
    }

    [Fact]
    public void RecusaDoWpf_ViraMensagemPtBr()
    {
        // o próprio WPF recusa a imagem malformada; aqui ela chega sem passar pelo saneador (costura interna)
        var ex = Assert.Throws<ArquivoDeTextoException>(() =>
            RtfImport.LerSemSanearParaTeste(B(Doc(@"{\pict\pngblip\picw10\pich10 89504e470d0a1a0a}\par"))));
        Assert.Equal("o arquivo RTF está corrompido ou usa recursos que não são suportados.", ex.Message);
    }

    [Fact] // revisão I2/T3: o GDI+ lança ExternalException (fora do filtro antigo) com um WMF malformado — vira pt-BR
    public void RecusaDoGdi_ExternalException_ViraMensagemPtBr()
    {
        var ex = Assert.Throws<ArquivoDeTextoException>(() =>
            RtfImport.LerSemSanearParaTeste(B(Doc(@"A{\b0\pict\wmetafile8 0102030405}B\par"))));
        Assert.Equal("o arquivo RTF está corrompido ou usa recursos que não são suportados.", ex.Message);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public void ArquivoGrandeDemais_RecusadoSemLer()
    {
        var p = Path.Combine(_dir, "grande.rtf");
        using (var f = File.Create(p)) f.SetLength(SaneadorRtf.MaxBytes + 1L);
        var ex = Assert.Throws<PdfEditingException>(() => RtfImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível converter 'grande.rtf': o arquivo é grande demais para converter (o limite é 20 MB).", ex.Message);
    }

    [Fact]
    public void ArquivoTravado_MensagemDeLeitura()
    {
        var p = Arquivo("travado.rtf", Doc("x\\par"));
        using var trava = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var ex = Assert.Throws<PdfEditingException>(() => RtfImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.Equal("Não foi possível ler 'travado.rtf': o arquivo está em uso por outro programa ou sem permissão de leitura.", ex.Message);
    }

    [Fact] // erro do motor ganha o nome do arquivo no lugar do sujeito "o documento"
    public void ErroDoMotor_GanhaONomeDoArquivo()
    {
        var p = Arquivo("x.rtf", Doc("x\\par"));
        var fake = new FakePdfEditor { ThrowOnImageToPdf = new PdfEditingException("Não foi possível converter o documento: ele daria mais de 3.000 páginas.") };
        var ex = Assert.Throws<PdfEditingException>(() => RtfImport.ConvertToPdf(p, fake));
        Assert.Equal("Não foi possível converter 'x.rtf': ele daria mais de 3.000 páginas.", ex.Message);
        Assert.Single(fake.DocumentoFormatadoParaPdfInputs);
    }

    [Fact]
    public async Task Assincrono_MesmoResultado()
    {
        var p = Arquivo("a.rtf", Doc(@"\pard ol\'e1 \b mundo\b0\par"));
        var pdf = await RtfImport.ConvertToPdfAsync(p, PdfEditorFactory.Create());
        Assert.Contains("olá mundo", TextoDoPdf(pdf));
        var ex = await Assert.ThrowsAsync<PdfEditingException>(() => RtfImport.ConvertToPdfAsync(Arquivo("b.rtf", "nada"), PdfEditorFactory.Create()));
        Assert.StartsWith("Não foi possível converter 'b.rtf': ", ex.Message);
    }

    // ================================================================================================================
    // thread STA e tempo máximo
    // ================================================================================================================

    [Fact] // a leitura roda numa thread STA própria — não a do chamador, não do pool
    public async Task Leitura_EmThreadStaDedicada()
    {
        ApartmentState? apartamento = null;
        bool? doPool = null;
        int? id = null;
        int chamador = Environment.CurrentManagedThreadId;
        await RtfImport.Ler(B(Doc("x\\par")), RtfImport.TempoMaximo, () =>
        {
            apartamento = Thread.CurrentThread.GetApartmentState();
            doPool = Thread.CurrentThread.IsThreadPoolThread;
            id = Environment.CurrentManagedThreadId;
        });
        Assert.Equal(ApartmentState.STA, apartamento);
        Assert.False(doPool);
        Assert.NotEqual(chamador, id);
    }

    [Fact] // leitura que trava: o chamador recebe a mensagem no tempo máximo, não espera a leitura acabar. Revisão M4:
           // (a) enquanto a leitura abandonada ainda roda, uma nova é recusada na hora (teto de threads STA presas);
           // (b) a mensagem não diz "interrompida" (a thread não pode ser abortada); (c) o cancelamento tardio do
           // percurso não vira UnobservedTaskException (que iria para o CrashLog).
    public void Leitura_PassaDoTempo_MensagemPtBr_RecusaNovaEnquantoAbandonadaRoda()
    {
        var naoObservadas = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> observador = (_, e) =>
        {
            lock (naoObservadas) naoObservadas.AddRange(e.Exception.InnerExceptions);
        };
        TaskScheduler.UnobservedTaskException += observador;
        using var libera = new ManualResetEventSlim();
        try
        {
            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<ArquivoDeTextoException>(() =>
                RtfImport.Ler(B(Doc("x\\par")), TimeSpan.FromSeconds(1), () => libera.Wait(TimeSpan.FromSeconds(30))).GetAwaiter().GetResult());
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"{sw.Elapsed}");
            Assert.Equal("a leitura do RTF passou de 1 segundos e a conversão foi abandonada (o documento é complexo demais).", ex.Message);
            Assert.Equal(1, RtfImport.LeiturasAbandonadasEmCurso);

            var recusa = Assert.Throws<ArquivoDeTextoException>(() => Ler(Doc("y\\par")));
            Assert.Equal("uma conversão de RTF anterior, que passou do tempo máximo, ainda está terminando. Tente de novo em alguns instantes.",
                recusa.Message);

            libera.Set();
            var espera = Stopwatch.StartNew();
            while (RtfImport.LeiturasAbandonadasEmCurso > 0 && espera.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(20);
            Assert.Equal(0, RtfImport.LeiturasAbandonadasEmCurso);

            Assert.Equal("y", TextoDe(Assert.Single(Ler(Doc("y\\par")).Paragrafos))); // voltou a aceitar
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (naoObservadas) Assert.DoesNotContain(naoObservadas, e => e is OperationCanceledException);
        }
        finally
        {
            libera.Set();
            TaskScheduler.UnobservedTaskException -= observador;
        }
    }

    // ================================================================================================================
    // formatação: modelo + PDF
    // ================================================================================================================

    private const string CorpoFormatado =
        @"\pard\sa200\sl276\slmult1\f0\fs22\lang22 Normal \b negrito\b0  \i it\'e1lico\i0  \ul sublinhado\ulnone  " +
        @"\strike tachado\strike0  {\fs40 grande} \cf1 vermelho\cf0  {\cf2 azul} \f1 serifa\f0  {\f2 mono}\par" + "\r\n" +
        @"\pard\qc centro\par" + "\r\n" +
        @"\pard\qr direita\par" + "\r\n" +
        @"\pard\qj justificado\par" + "\r\n" +
        @"\pard\li720\ri360\fi360\sb240\sa120 recuado\par" + "\r\n" +
        @"\pard sem alinhamento\par";

    [Fact]
    public void Formatacao_LidaParaOModelo()
    {
        var d = Ler(Doc(CorpoFormatado));
        var normal = TrechoCom(d, "Normal");
        Assert.False(normal.Negrito || normal.Italico || normal.Sublinhado || normal.Tachado);
        Assert.Equal(11f, normal.TamanhoPt, 0.01f);
        Assert.Equal("Calibri", normal.Familia);
        Assert.Equal(0xFF000000u, normal.CorArgb);
        Assert.True(TrechoCom(d, "negrito").Negrito);
        Assert.True(TrechoCom(d, "itálico").Italico);
        Assert.True(TrechoCom(d, "sublinhado").Sublinhado);
        Assert.False(TrechoCom(d, "sublinhado").Tachado);
        Assert.True(TrechoCom(d, "tachado").Tachado);
        Assert.Equal(20f, TrechoCom(d, "grande").TamanhoPt, 0.01f);
        Assert.Equal(0xFFFF0000u, TrechoCom(d, "vermelho").CorArgb);
        Assert.Equal(0xFF0000FFu, TrechoCom(d, "azul").CorArgb);
        Assert.Equal("Times New Roman", TrechoCom(d, "serifa").Familia);
        Assert.Equal("Courier New", TrechoCom(d, "mono").Familia);

        Assert.Equal(AlinhamentoDoParagrafo.Esquerda, ParagrafoCom(d, "Normal").Alinhamento);
        Assert.Equal(AlinhamentoDoParagrafo.Centro, ParagrafoCom(d, "centro").Alinhamento);
        Assert.Equal(AlinhamentoDoParagrafo.Direita, ParagrafoCom(d, "direita").Alinhamento);
        Assert.Equal(AlinhamentoDoParagrafo.Justificado, ParagrafoCom(d, "justificado").Alinhamento);
        Assert.Equal(AlinhamentoDoParagrafo.Esquerda, ParagrafoCom(d, "sem alinhamento").Alinhamento);

        var r = ParagrafoCom(d, "recuado"); // twips / 20 = pt
        Assert.Equal(36f, r.RecuoEsquerdoPt, 0.01f);
        Assert.Equal(18f, r.RecuoDireitoPt, 0.01f);
        Assert.Equal(18f, r.RecuoPrimeiraLinhaPt, 0.01f);
        Assert.Equal(12f, r.EspacoAntesPt, 0.01f);
        Assert.Equal(6f, r.EspacoDepoisPt, 0.01f);
        Assert.Equal(10f, ParagrafoCom(d, "Normal").EspacoDepoisPt, 0.01f);
    }

    [Fact]
    public void Formatacao_DesenhadaNoPdf()
    {
        var p = Arquivo("formatado.rtf", Doc(CorpoFormatado));
        var pdf = RtfImport.ConvertToPdf(p, PdfEditorFactory.Create());
        var c = Carac(pdf);
        Assert.All(Palavra(c, "Normal"), x => Assert.EndsWith("DejaVuSans", x.Fonte));
        Assert.All(Palavra(c, "negrito"), x => Assert.EndsWith("DejaVuSans-Bold", x.Fonte));
        Assert.All(Palavra(c, "itálico"), x => Assert.EndsWith("DejaVuSans-Oblique", x.Fonte));
        Assert.All(Palavra(c, "serifa"), x => Assert.EndsWith("DejaVuSerif", x.Fonte));
        Assert.All(Palavra(c, "mono"), x => Assert.EndsWith("DejaVuSansMono", x.Fonte));
        Assert.All(Palavra(c, "Normal"), x => Assert.Equal(11f, x.Tamanho, 0.01f));
        Assert.All(Palavra(c, "grande"), x => Assert.Equal(20f, x.Tamanho, 0.01f));
        Assert.Equal([1f, 0f, 0f], Palavra(c, "vermelho")[0].Cor);
        Assert.Equal([0f, 0f, 1f], Palavra(c, "azul")[0].Cor);

        float esquerda = Palavra(c, "Normal")[0].X0;
        float centro = Palavra(c, "centro")[0].X0;
        float direita = Palavra(c, "direita")[0].X0;
        Assert.Equal(70.87f, esquerda, 0.5f); // A4 com 2,5 cm (o WordPad não grava \paperw)
        Assert.True(centro > esquerda + 150f && direita > centro + 150f, $"{esquerda} {centro} {direita}");

        // render: o vermelho aparece
        using var r = new PdfDocumentRenderer(pdf);
        var pg = r.RenderPage(0, 1.0);
        int vermelhos = 0;
        for (int i = 0; i < pg.Bgra.Length; i += 4) if (pg.Bgra[i + 2] > 200 && pg.Bgra[i + 1] < 60 && pg.Bgra[i] < 60) vermelhos++;
        Assert.True(vermelhos > 20, "o vermelho não apareceu no render");
    }

    [Fact] // \'e7 (1252), \uN? com \uc1, \uN sem substituto (\uc0), € e aspas curvas do 1252
    public void Acentos_EscapesEUnicode()
    {
        var rtf = Doc(@"\pard a\'e7\'e3o \u231?\u245?es {\uc0\u233\u224 } \'80 \'93x\'94 \'96 \u8364?\par");
        var d = Ler(rtf);
        Assert.Equal("ação ções éà € “x” – €", TextoDe(d.Paragrafos[0]));
        var pdf = RtfImport.ConvertToPdf(Arquivo("acentos.rtf", rtf), PdfEditorFactory.Create());
        Assert.Contains("ação ções éà", TextoDoPdf(pdf));
        Assert.Contains("€ “x” – €", TextoDoPdf(pdf));
    }

    [Fact]
    public void TabEQuebraDeLinha()
    {
        var d = Ler(Doc(@"\pard a\tab b\line c\par"));
        Assert.Equal("a\tb\nc", TextoDe(d.Paragrafos[0]));
    }

    [Fact] // tamanho e margens da página que o RTF declara
    public void PaginaDoRtf()
    {
        var rtf = Doc(@"\paperw12240\paperh15840\margl1440\margr1440\margt1440\margb1440 \pard carta\par");
        var d = Ler(rtf);
        Assert.Equal(new PaginaFormatada(612f, 792f, 72f, 72f, 72f, 72f), d.Pagina);
        var pdf = RtfImport.ConvertToPdf(Arquivo("carta.rtf", rtf), PdfEditorFactory.Create());
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        Assert.Equal(612f, doc.GetPage(1).GetPageSize().GetWidth(), 0.5f);
        Assert.Equal(72f, Palavra(Carac(pdf), "carta")[0].X0, 0.5f);
    }

    [Fact]
    public void SemPaginaNoRtf_A4()
    {
        var d = Ler(Doc(@"\pard x\par"));
        Assert.Equal(PaginaFormatada.A4, d.Pagina);
    }

    // ================================================================================================================
    // listas, tabelas, imagens, quebra de página
    // ================================================================================================================

    [Fact] // listas do WordPad (\pn): números e marcadores como texto, com o recuo do item
    public void Listas_MarcadorComoTexto()
    {
        var d = Ler(Doc(
            @"\pard{\pntext\f0 1.\tab}{\*\pn\pnlvlbody\pnf0\pnindent0\pnstart1\pndec{\pntxta.}}\fi-360\li720 item um\par" + "\r\n" +
            @"{\pntext\f0 2.\tab}item dois\par" + "\r\n" +
            @"\pard{\pntext\f0\'b7\tab}{\*\pn\pnlvlblt\pnf0\pnindent0{\pntxtb\'b7}}\fi-360\li720 bala\par" + "\r\n" +
            @"\pard depois\par"));
        var um = ParagrafoCom(d, "item um");
        Assert.Equal("1.", um.Marcador);
        Assert.Equal("2.", ParagrafoCom(d, "item dois").Marcador);
        Assert.Equal("•", ParagrafoCom(d, "bala").Marcador);
        Assert.Null(ParagrafoCom(d, "depois").Marcador);
        Assert.Equal(36f, um.RecuoEsquerdoPt, 0.01f);

        var pdf = RtfImport.ConvertToPdf(Arquivo("lista.rtf", Doc(
            @"\pard{\pntext\f0 1.\tab}{\*\pn\pnlvlbody\pnf0\pnindent0\pnstart1\pndec{\pntxta.}}\fi-360\li720 item um\par" +
            @"\pard{\pntext\f0\'b7\tab}{\*\pn\pnlvlblt\pnf0\pnindent0{\pntxtb\'b7}}\fi-360\li720 bala\par")), PdfEditorFactory.Create());
        var texto = TextoDoPdf(pdf);
        Assert.Contains("1. item um", texto.Replace("\t", " ").Replace("  ", " "));
        Assert.Contains("• bala", texto.Replace("\t", " ").Replace("  ", " "));
    }

    [Theory]
    [InlineData(System.Windows.TextMarkerStyle.Decimal, 3, "3.")]
    [InlineData(System.Windows.TextMarkerStyle.LowerLatin, 2, "b.")]
    [InlineData(System.Windows.TextMarkerStyle.UpperLatin, 28, "AB.")]
    [InlineData(System.Windows.TextMarkerStyle.LowerRoman, 4, "iv.")]
    [InlineData(System.Windows.TextMarkerStyle.UpperRoman, 1999, "MCMXCIX.")]
    [InlineData(System.Windows.TextMarkerStyle.Disc, 1, "•")]
    [InlineData(System.Windows.TextMarkerStyle.Circle, 1, "◦")]
    [InlineData(System.Windows.TextMarkerStyle.Square, 1, "▪")]
    [InlineData(System.Windows.TextMarkerStyle.Box, 1, "□")]
    [InlineData(System.Windows.TextMarkerStyle.None, 1, null)]
    public void Marcadores(System.Windows.TextMarkerStyle estilo, int n, string? esperado) =>
        Assert.Equal(esperado, RtfImport.Marcador(estilo, n));

    [Fact] // tabela achatada: cada linha um parágrafo, células separadas por " | "
    public void Tabela_Achatada()
    {
        var rtf = Doc(
            @"\pard antes\par" + "\r\n" +
            @"\trowd\cellx2000\cellx4000\cellx6000\intbl Nome\cell {\b Pre\'e7o}\cell Qtd\cell\row" + "\r\n" +
            @"\trowd\cellx2000\cellx4000\cellx6000\intbl Caf\'e9\cell R$ 10,00\cell 2\cell\row" + "\r\n" +
            @"\pard depois\par");
        var d = Ler(rtf);
        Assert.Equal(1, d.TabelasAchatadas);
        var linhas = d.Paragrafos.Select(TextoDe).ToList();
        Assert.Contains("Nome | Preço | Qtd", linhas);
        Assert.Contains("Café | R$ 10,00 | 2", linhas);
        Assert.True(TrechoCom(d, "Preço").Negrito);
        Assert.True(linhas.IndexOf("antes") < linhas.IndexOf("Nome | Preço | Qtd"));
        Assert.True(linhas.IndexOf("Café | R$ 10,00 | 2") < linhas.IndexOf("depois"));
        var pdf = RtfImport.ConvertToPdf(Arquivo("tabela.rtf", rtf), PdfEditorFactory.Create());
        Assert.Contains("Café | R$ 10,00 | 2", TextoDoPdf(pdf));
    }

    [Fact] // imagens (válida e malformada), cópia do Word e objeto OLE: fora, contados, o texto em volta fica
    public void Imagens_EObjetos_Descartados()
    {
        var png1x1 = Convert.ToHexString(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        var rtf = Doc(
            @"\pard antes {\pict\pngblip\picw1\pich1 " + png1x1 + @"} meio1\par" + "\r\n" +
            @"\pard {\pict\pngblip\picw10\pich10 89504e470d0a1a0a} meio2\par" + "\r\n" +
            @"\pard {\*\shppict{\pict\pngblip " + png1x1 + @"}}{\nonshppict{\pict\wmetafile8 0100}} meio3\par" + "\r\n" +
            @"\pard {\object\objemb{\*\objclass Package}{\*\objdata 0105000002000000}{\result texto do objeto}} depois\par");
        var d = Ler(rtf);
        Assert.Equal(4, d.ElementosDescartados);
        var texto = string.Join("\n", d.Paragrafos.Select(TextoDe));
        Assert.Contains("antes  meio1", texto);
        Assert.Contains("meio2", texto);
        Assert.Contains("meio3", texto);
        Assert.Contains("depois", texto);
        Assert.DoesNotContain("texto do objeto", texto);
        Assert.Contains("depois", TextoDoPdf(RtfImport.ConvertToPdf(Arquivo("imagens.rtf", rtf), PdfEditorFactory.Create())));
    }

    // ---- revisão final (2026-10-18): I1 / M11 / M3 pelo leitor REAL do WPF -----------------------------------------

    [Theory] // sondas da revisão: \pict fora da 1ª posição do grupo — antes chegava ao WPF/GDI+ (recusa do documento
             // inteiro, ExternalException crua do GDI+ no WMF, imagem decodificada/engolida em silêncio no PNG/EMF)
    [InlineData(@"\pngblip 0102030405")]
    [InlineData(@"\wmetafile8 0102030405")]
    [InlineData(@"\emfblip 0102030405")]
    [InlineData(@"\pngblip 89504e470d0a1a0a0000000d494844520000000100000001080600000000")]
    public void Imagem_ForaDaPrimeiraPosicao_NuncaChegaAoWpf(string imagem)
    {
        foreach (var grupo in new[] { @"{\b0\pict" + imagem + "}", @"{ \pict" + imagem + "}", @"{\pard\plain\pict" + imagem + "}" })
        {
            var d = Ler(Doc(@"\pard A" + grupo + @"B\par"));
            Assert.Equal("AB", TextoDe(Assert.Single(d.Paragrafos)));
            Assert.Equal(1, d.ElementosDescartados);
        }
    }

    [Fact] // M11: \uc2\u233 seguido de grupo removido — "BC" não vira o substituto de 2 caracteres do \u233
    public void UcN_SeguidoDeImagemRemovida_NaoComeTexto()
    {
        var d = Ler(Doc(@"\pard A\uc2\u233{\b0\pict\pngblip 01}BC\par"));
        Assert.Equal("AéBC", TextoDe(Assert.Single(d.Paragrafos)));
    }

    [Fact] // M3: um caractere de uso privado legítimo (U+E000, a marca antiga) fica como texto, não vira quebra
    public void CaracterePrivadoDoDocumento_NaoViraQuebra()
    {
        string u57344 = "\\" + "u57344?"; // a palavra u57344 (= U+E000) escrito no RTF
        var d = Ler(Doc(@"\pard A" + u57344 + @"B\page C\par"));
        Assert.Equal(["A" + (char)0xE000 + "B", "C"], d.Paragrafos.Select(TextoDe).ToArray());
        Assert.Equal([false, true], d.Paragrafos.Select(p => p.QuebraDePaginaAntes).ToArray());
    }

    [Theory]
    [InlineData(@"\pard antes\par\page depois\par")]          // \page num parágrafo próprio
    [InlineData(@"\pard antes\page depois\par")]              // \page no meio do parágrafo
    [InlineData(@"\pard antes\par\pard\pagebb depois\par")]   // quebra antes do parágrafo
    public void QuebraDePagina(string corpo)
    {
        var rtf = Doc(corpo + @"\pard fim\par");
        var d = Ler(rtf);
        Assert.Equal(["antes", "depois", "fim"], d.Paragrafos.Select(TextoDe).ToArray());
        Assert.Equal([false, true, false], d.Paragrafos.Select(p => p.QuebraDePaginaAntes).ToArray());
        var pdf = RtfImport.ConvertToPdf(Arquivo("quebra.rtf", rtf), PdfEditorFactory.Create());
        Assert.Equal(2, Paginas(pdf));
        Assert.Contains("antes", TextoDoPdf(pdf, 0));
        Assert.Contains("depois", TextoDoPdf(pdf, 1));
        Assert.DoesNotContain("depois", TextoDoPdf(pdf, 0));
    }

    [Fact] // HYPERLINK vira texto comum: sem o endereço, sem a cor/sublinhado do Hyperlink do WPF
    public void Hyperlink_ViraTexto()
    {
        var d = Ler(Doc(@"\pard veja {\field{\*\fldinst{HYPERLINK ""http://exemplo.invalid/x""}}{\fldrslt{o site}}} aqui\par"));
        Assert.Equal("veja o site aqui", TextoDe(d.Paragrafos[0]));
        Assert.DoesNotContain(Trechos(d), t => t.Sublinhado || t.CorArgb != 0xFF000000);
    }

    // ================================================================================================================
    // segurança
    // ================================================================================================================

    [Fact] // INCLUDEPICTURE/INCLUDETEXT/IMPORT/LINK/HYPERLINK apontando para um pipe e um servidor HTTP locais (sentinelas):
           // nada é aberto. Controle positivo no fim: as sentinelas DETECTAM uma abertura de verdade.
    public async Task CamposExternos_NaoBuscamNada()
    {
        string nomePipe = "mpdf-rtf-sentinela-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(nomePipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var conexaoPipe = pipe.WaitForConnectionAsync();
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        try
        {
            int porta = ((IPEndPoint)tcp.LocalEndpoint).Port;
            var conexaoTcp = tcp.AcceptTcpClientAsync();
            var arquivo = Path.Combine(_dir, "segredo.txt");
            File.WriteAllText(arquivo, "CONTEUDO_SECRETO_DA_SENTINELA");

            string F(string s) => s.Replace(@"\", @"\\");            // escape do RTF
            string FF(string s) => s.Replace(@"\", @"\\\\");         // escape do campo + do RTF
            string pipePath = $@"\\.\pipe\{nomePipe}";
            string http = $"http://127.0.0.1:{porta}";
            string Campo(string instrucao, string resultado) =>
                @"{\field{\*\fldinst " + instrucao + @"}{\fldrslt " + resultado + "}}";
            var rtf = Doc(
                @"\pard " + Campo($@"INCLUDEPICTURE ""{FF(pipePath)}"" \\d", "r1") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDEPICTURE ""{F(pipePath)}""", "r2") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDEPICTURE ""//./pipe/{nomePipe}""", "r3") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDETEXT ""{FF(pipePath)}""", "r4") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDETEXT ""{FF(arquivo)}""", "r5") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDEPICTURE ""{http}/a.png"" \\d", "r6") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"INCLUDETEXT ""{http}/b.txt""", "r7") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"IMPORT ""{http}/c.wmf""", "r8") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"LINK Package ""{FF(pipePath)}"" """" \\a", "r9") + @"\par" + "\r\n" +
                @"\pard " + Campo($@"HYPERLINK ""{http}/d""", "r10") + @"\par");

            var p = Arquivo("campos.rtf", rtf);
            var pdf = RtfImport.ConvertToPdf(p, PdfEditorFactory.Create());
            await Task.Delay(1500); // tempo para qualquer busca assíncrona acontecer

            var texto = TextoDoPdf(pdf);
            Assert.DoesNotContain("CONTEUDO_SECRETO", texto);
            for (int i = 1; i <= 10; i++) Assert.Contains($"r{i}", texto); // o resultado guardado de cada campo virou texto
            Assert.False(conexaoPipe.IsCompleted, "o pipe sentinela foi aberto");
            Assert.False(conexaoTcp.IsCompleted, "o servidor HTTP sentinela recebeu conexão");

            // controle positivo: as sentinelas detectam uma abertura real
            using (var cliente = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut))
            {
                cliente.Connect(2000);
                await conexaoPipe.WaitAsync(TimeSpan.FromSeconds(2));
            }
            using (var c = new TcpClient())
            {
                await c.ConnectAsync(IPAddress.Loopback, porta);
                (await conexaoTcp.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
            }
        }
        finally { tcp.Stop(); }
    }

    [Fact] // bomba de aninhamento: recusada na hora (o saneador conta os grupos sem recursão)
    public void BombaDeAninhamento_RecusadaRapido()
    {
        int n = 1_000_000;
        var p = Arquivo("bomba.rtf", @"{\rtf1\ansi " + new string('{', n) + "x" + new string('}', n) + "}");
        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<PdfEditingException>(() => RtfImport.ConvertToPdf(p, PdfEditorFactory.Create()));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"{sw.Elapsed}");
        Assert.Equal("Não foi possível converter 'bomba.rtf': o RTF tem grupos aninhados demais (o limite é 512 níveis).", ex.Message);
    }

    [Fact] // aninhamento alto mas dentro do limite: lido normalmente (sem estourar a pilha)
    public void AninhamentoAlto_DentroDoLimite_Lido()
    {
        int n = SaneadorRtf.MaxProfundidade - 2;
        var rtf = @"{\rtf1\ansi " + string.Concat(Enumerable.Repeat(@"{\b0 ", n)) + "fundo" + new string('}', n) + @"\par}";
        var d = Ler(rtf);
        Assert.Contains("fundo", string.Join("", d.Paragrafos.Select(TextoDe)));
    }

    [Fact] // limites do modelo conferidos durante o percurso (parâmetros internos pequenos para o teste)
    public void Limites_DoPercurso()
    {
        var rtf = B(Doc(string.Concat(Enumerable.Range(0, 20).Select(i => $@"\pard p{i}\par"))));
        var ex = Assert.Throws<ArquivoDeTextoException>(() =>
            RtfImport.Ler(rtf, RtfImport.TempoMaximo, maxParagrafos: 10).GetAwaiter().GetResult());
        Assert.Equal("o documento tem parágrafos demais (o limite é 10).", ex.Message);
        ex = Assert.Throws<ArquivoDeTextoException>(() =>
            RtfImport.Ler(rtf, RtfImport.TempoMaximo, maxCaracteres: 30).GetAwaiter().GetResult());
        Assert.Equal("o documento tem texto demais (o limite é 30 caracteres).", ex.Message);
    }

    // ================================================================================================================
    // desempenho
    // ================================================================================================================

    [Fact] // RTF de ~300 páginas (cabeçalho WordPad, parágrafos com negrito/itálico/cor/serif): leitura + PDF
    public void Desempenho_300Paginas()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 4_500; i++)
            sb.Append($@"\pard\qj\sa120\f0\fs24 {{\b Se\'e7\'e3o {i}.}} Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do " +
                      @"eiusmod tempor incididunt ut labore et dolore magna aliqua. {\i\f1 A\'e7\'e3o e cora\'e7\'e3o em it\'e1lico.} " +
                      @"{\cf1\ul Destaque vermelho.}\par" + "\r\n");
        var p = Arquivo("grande.rtf", Doc(sb.ToString()));
        var sw = Stopwatch.StartNew();
        var d = RtfImport.LerArquivo(p);
        var leitura = sw.Elapsed;
        var pdf = PdfEditorFactory.Create().DocumentoFormatadoParaPdf(d);
        sw.Stop();
        int paginas = Paginas(pdf);
        saida.WriteLine($"{new FileInfo(p).Length / 1024} KB de RTF, {d.Paragrafos.Count} parágrafos -> {paginas} páginas; " +
                        $"leitura {leitura.TotalSeconds:F1} s, total {sw.Elapsed.TotalSeconds:F1} s, PDF {pdf.Length / 1024} KB");
        Assert.InRange(paginas, 250, 450);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(45), $"{sw.Elapsed}");
    }
}
