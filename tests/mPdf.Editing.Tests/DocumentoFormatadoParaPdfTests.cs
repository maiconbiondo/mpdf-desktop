using System.Diagnostics;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using mPdf.Rendering;
using Xunit.Abstractions;

namespace mPdf.Editing.Tests;

/// Abrir textos, Task 4 (2026-10-17): `IPdfEditor.DocumentoFormatadoParaPdf` (o modelo neutro que o App monta a partir
/// do RTF). Oráculos independentes do conversor: escuta do processador de conteúdo (texto, x/y, fonte, tamanho, cor
/// de preenchimento, gid de cada caractere; traços desenhados), tamanho da página, extração de texto e render PDFium.
public class DocumentoFormatadoParaPdfTests(ITestOutputHelper saida)
{
    private readonly PdfEditor _editor = new();

    // ---- montagem do modelo ----------------------------------------------------------------------------------------

    private static TrechoFormatado T(string texto, bool b = false, bool i = false, bool u = false, bool s = false,
        float tam = 12f, uint cor = 0xFF000000, string? fam = "Calibri") =>
        new(texto) { Negrito = b, Italico = i, Sublinhado = u, Tachado = s, TamanhoPt = tam, CorArgb = cor, Familia = fam };

    private static ParagrafoFormatado P(params TrechoFormatado[] trechos) => new(trechos);

    private static DocumentoFormatado D(params ParagrafoFormatado[] ps) => new(ps);

    private byte[] Pdf(params ParagrafoFormatado[] ps) => _editor.DocumentoFormatadoParaPdf(D(ps));

    // ---- oráculos --------------------------------------------------------------------------------------------------

    private sealed record Car(int Pagina, string C, float X0, float X1, float Y, string Fonte, float Tamanho, float[] Cor, int Gid);

    private sealed class Coletor(int pagina, List<Car> carac, List<Rectangle> tracos) : IEventListener
    {
        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is TextRenderInfo info)
            {
                foreach (var c in info.GetCharacterRenderInfos())
                {
                    var ini = c.GetBaseline().GetStartPoint();
                    var fim = c.GetBaseline().GetEndPoint();
                    var b = c.GetPdfString().GetValueBytes();
                    int gid = b.Length >= 2 ? b[0] << 8 | b[1] : -1;
                    carac.Add(new Car(pagina, c.GetText(), ini.Get(0), fim.Get(0), ini.Get(1),
                        c.GetFont().GetFontProgram().GetFontNames().GetFontName() ?? "",
                        c.GetFontSize() * c.GetTextMatrix().Get(0), c.GetFillColor().GetColorValue(), gid));
                }
            }
            else if (data is PathRenderInfo path && path.GetOperation() != PathRenderInfo.NO_OP)
            {
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                var ctm = path.GetCtm();
                foreach (var sub in path.GetPath().GetSubpaths())
                foreach (var seg in sub.GetSegments())
                foreach (var pt in seg.GetBasePoints())
                {
                    var v = new Vector((float)pt.GetX(), (float)pt.GetY(), 1).Cross(ctm);
                    x0 = Math.Min(x0, v.Get(0)); x1 = Math.Max(x1, v.Get(0));
                    y0 = Math.Min(y0, v.Get(1)); y1 = Math.Max(y1, v.Get(1));
                }
                if (x0 <= x1) tracos.Add(new Rectangle(x0, y0, x1 - x0, y1 - y0));
            }
        }

        public ICollection<EventType> GetSupportedEvents() => [EventType.RENDER_TEXT, EventType.RENDER_PATH];
    }

    private static (List<Car> Carac, List<Rectangle> Tracos) Ler(byte[] pdf)
    {
        var carac = new List<Car>();
        var tracos = new List<Rectangle>();
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            new PdfCanvasProcessor(new Coletor(p, carac, tracos)).ProcessPageContent(doc.GetPage(p));
        return (carac, tracos);
    }

    private static List<Car> Carac(byte[] pdf) => Ler(pdf).Carac;

    /// Caracteres da 1ª ocorrência da palavra (sequência contígua na ordem de desenho).
    private static List<Car> Palavra(List<Car> cs, string palavra)
    {
        for (int i = 0; i + palavra.Length <= cs.Count; i++)
            if (Enumerable.Range(0, palavra.Length).All(k => cs[i + k].C == palavra[k].ToString()))
                return cs.GetRange(i, palavra.Length);
        throw new Xunit.Sdk.XunitException($"'{palavra}' não foi desenhada: {string.Concat(cs.Select(c => c.C))}");
    }

    private static int Paginas(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return doc.GetNumberOfPages();
    }

    private static (float W, float H) Tamanho(byte[] pdf, int pagina = 1)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var r = doc.GetPage(pagina).GetPageSize();
        return (r.GetWidth(), r.GetHeight());
    }

    private static string Texto(byte[] pdf, int pagina = 1)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return PdfTextExtractor.GetTextFromPage(doc.GetPage(pagina), new LocationTextExtractionStrategy());
    }

    private static List<string> FontesNaoEmbutidas(byte[] pdf)
    {
        var faltando = new List<string>();
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        for (int i = 1; i < doc.GetNumberOfPdfObjects(); i++)
        {
            if (doc.GetPdfObject(i) is not PdfDictionary d || !PdfName.FontDescriptor.Equals(d.GetAsName(PdfName.Type))) continue;
            if (d.Get(PdfName.FontFile2) is null && d.Get(PdfName.FontFile3) is null && d.Get(PdfName.FontFile) is null)
                faltando.Add(d.GetAsName(PdfName.FontName)?.GetValue() ?? "?");
        }
        return faltando;
    }

    /// Pixels (render PDFium a 1x) cuja cor bate com o predicado, numa faixa da página (coordenadas PDF, origem embaixo).
    private static int Pixels(byte[] pdf, Func<byte, byte, byte, bool> cor, int pagina = 0)
    {
        using var r = new PdfDocumentRenderer(pdf);
        var p = r.RenderPage(pagina, 1.0);
        int n = 0;
        for (int i = 0; i < p.Bgra.Length; i += 4) if (cor(p.Bgra[i + 2], p.Bgra[i + 1], p.Bgra[i])) n++;
        return n;
    }

    private static bool Escuro(byte r, byte g, byte b) => r < 100 && g < 100 && b < 100;

    private const float A4W = 595.28f, A4H = 841.89f, Margem = 70.87f;

    // ================================================================================================================
    // página, fontes, texto
    // ================================================================================================================

    [Fact]
    public void PaginaPadrao_A4_Margens2_5cm()
    {
        var pdf = Pdf(P(T("olá")));
        var (w, h) = Tamanho(pdf);
        Assert.Equal(A4W, w, 0.5f);
        Assert.Equal(A4H, h, 0.5f);
        var c = Carac(pdf);
        Assert.Equal(Margem, c[0].X0, 0.5f);
        Assert.InRange(h - c[0].Y, Margem, Margem + 14f);
        Assert.Empty(FontesNaoEmbutidas(pdf));
    }

    [Fact]
    public void PaginaDoRtf_TamanhoEMargens()
    {
        var doc = D(P(T("carta"))) with { Pagina = new PaginaFormatada(612f, 792f, 72f, 36f, 54f, 108f) };
        var pdf = _editor.DocumentoFormatadoParaPdf(doc);
        var (w, h) = Tamanho(pdf);
        Assert.Equal(612f, w, 0.5f);
        Assert.Equal(792f, h, 0.5f);
        var c = Carac(pdf);
        Assert.Equal(72f, c[0].X0, 0.5f);
        Assert.InRange(h - c[0].Y, 54f, 54f + 14f);
    }

    [Theory] // valores absurdos não derrubam a conversão: viram o padrão/limite
    [InlineData(float.NaN, float.NaN, -10f, float.NaN)]
    [InlineData(10f, 10f, 5000f, 5000f)]
    [InlineData(1e9f, 1e9f, 0f, 0f)]
    public void PaginaAbsurda_Normalizada(float w, float h, float margemEsq, float margemSup)
    {
        var doc = D(P(T("x"))) with { Pagina = new PaginaFormatada(w, h, margemEsq, margemEsq, margemSup, margemSup) };
        var pdf = _editor.DocumentoFormatadoParaPdf(doc);
        var (pw, ph) = Tamanho(pdf);
        Assert.InRange(pw, 72f, 14400f);
        Assert.InRange(ph, 72f, 14400f);
        Assert.Contains("x", Texto(pdf));
    }

    [Fact]
    public void Acentos_SaoExtraiveis_ERenderizados()
    {
        const string s = "Ação, coração, pão — “aspas” – € 1.234,56 ç Ç ã õ â ê ô à ü ñ ° ª º §";
        var pdf = Pdf(P(T(s)));
        Assert.Equal(s, Texto(pdf));
        Assert.True(Pixels(pdf, Escuro) > 200, "o texto não apareceu no render");
    }

    [Fact] // NFD vira NFC (a fonte tem o caractere composto); fora da Serif mas na Sans (😀) usa a Sans; fora de
           // todas (中) vira o U+FFFD da fonte — gid != 0 (a extração do iText devolve U+FFFD também para o .notdef)
    public void Glifos_NormalizadosReservaESubstituto()
    {
        var pdf = Pdf(P(T("ação 中😀", fam: "Times New Roman")));
        var c = Carac(pdf);
        Assert.Equal("ação �😀", string.Concat(c.Select(x => x.C)));
        Assert.DoesNotContain(c, x => x.Gid == 0);
        Assert.All(c.Take(6), x => Assert.EndsWith("DejaVuSerif", x.Fonte));
        Assert.EndsWith("DejaVuSans", c[^1].Fonte);
    }

    [Fact] // controles e formatação invisível somem (sem caixa vazia)
    public void Controles_Descartados() =>
        Assert.Equal("ab", string.Concat(Carac(Pdf(P(T("a\u0001​­b")))).Select(x => x.C)));

    [Theory]
    [InlineData(false, false, "DejaVuSans")]
    [InlineData(true, false, "DejaVuSans-Bold")]
    [InlineData(false, true, "DejaVuSans-Oblique")]
    [InlineData(true, true, "DejaVuSans-BoldOblique")]
    public void NegritoItalico_UsamAsVariantesReaisDaFonte(bool negrito, bool italico, string fonte)
    {
        var c = Carac(Pdf(P(T("Teste", b: negrito, i: italico))));
        Assert.All(c, x => Assert.EndsWith(fonte, x.Fonte));
    }

    [Theory] // a família do RTF é só uma dica: vira uma das 3 embutidas
    [InlineData("Times New Roman", false, false, "DejaVuSerif")]
    [InlineData("Georgia", true, true, "DejaVuSerif-BoldItalic")]
    [InlineData("Cambria", false, true, "DejaVuSerif-Italic")]
    [InlineData("Courier New", false, false, "DejaVuSansMono")]
    [InlineData("Consolas", true, false, "DejaVuSansMono-Bold")]
    [InlineData("Lucida Console", false, true, "DejaVuSansMono-Oblique")]
    [InlineData("Arial", false, false, "DejaVuSans")]
    [InlineData("Microsoft Sans Serif", false, false, "DejaVuSans")]
    [InlineData("Segoe UI", true, false, "DejaVuSans-Bold")]
    [InlineData(null, false, false, "DejaVuSans")]
    public void Familia_MapeadaParaAsEmbutidas(string? familia, bool negrito, bool italico, string fonte)
    {
        var c = Carac(Pdf(P(T("Abc", b: negrito, i: italico, fam: familia))));
        Assert.All(c, x => Assert.EndsWith(fonte, x.Fonte));
    }

    [Fact]
    public void TodasAsFontes_Embutidas()
    {
        var trechos = new List<TrechoFormatado>();
        foreach (var fam in new[] { "Arial", "Times New Roman", "Courier New" })
        foreach (var b in new[] { false, true })
        foreach (var i in new[] { false, true })
            trechos.Add(T($"{fam} {b} {i} ação ", b, i, fam: fam));
        var pdf = Pdf(P(trechos.ToArray()));
        Assert.Empty(FontesNaoEmbutidas(pdf));
        Assert.Equal(12, Carac(pdf).Select(x => x.Fonte).Distinct().Count());
    }

    [Fact]
    public void Tamanho_EmPontos()
    {
        var c = Carac(Pdf(P(T("pequeno ", tam: 9f), T("grande", tam: 24f))));
        Assert.All(Palavra(c, "pequeno"), x => Assert.Equal(9f, x.Tamanho, 0.01f));
        Assert.All(Palavra(c, "grande"), x => Assert.Equal(24f, x.Tamanho, 0.01f));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(-3f)]
    [InlineData(0f)]
    [InlineData(1e7f)]
    public void Tamanho_Absurdo_Normalizado(float tamanho)
    {
        var c = Carac(Pdf(P(T("x", tam: tamanho))));
        Assert.InRange(c[0].Tamanho, 1f, 400f);
    }

    [Fact]
    public void Cor_DoTrecho()
    {
        var pdf = Pdf(P(T("preto "), T("vermelho", cor: 0xFFFF0000), T(" azul", cor: 0xFF0000FF)));
        var c = Carac(pdf);
        Assert.Equal([1f, 0f, 0f], Palavra(c, "vermelho")[0].Cor);
        Assert.Equal([0f, 0f, 1f], Palavra(c, "azul")[0].Cor);
        Assert.All(Palavra(c, "preto")[0].Cor, v => Assert.Equal(0f, v));
        Assert.True(Pixels(pdf, (r, g, b) => r > 200 && g < 60 && b < 60) > 20, "vermelho não apareceu no render");
    }

    [Fact] // sublinhado: traço logo ABAIXO da linha de base, na largura da palavra; tachado: traço no meio da altura-x
    public void SublinhadoETachado_Desenhados()
    {
        var (c, tracos) = Ler(Pdf(P(T("normal "), T("sublinhado", u: true), T(" "), T("tachado", s: true))));
        var sub = Palavra(c, "sublinhado");
        var tac = Palavra(c, "tachado");
        var nor = Palavra(c, "normal");
        bool Sob(Rectangle r, List<Car> p, float de, float ate) =>
            r.GetLeft() <= p[0].X0 + 0.5f && r.GetRight() >= p[^1].X1 - 0.5f &&
            r.GetBottom() >= p[0].Y + de && r.GetTop() <= p[0].Y + ate;
        Assert.Contains(tracos, r => Sob(r, sub, -4f, 0f));
        Assert.Contains(tracos, r => Sob(r, tac, 2f, 6f));
        Assert.DoesNotContain(tracos, r => r.GetLeft() < nor[^1].X1 && r.GetRight() > nor[0].X0);
    }

    // ================================================================================================================
    // parágrafo
    // ================================================================================================================

    [Fact]
    public void Alinhamentos()
    {
        var pdf = Pdf(
            P(T("esquerda")) with { Alinhamento = AlinhamentoDoParagrafo.Esquerda },
            P(T("centro")) with { Alinhamento = AlinhamentoDoParagrafo.Centro },
            P(T("direita")) with { Alinhamento = AlinhamentoDoParagrafo.Direita });
        var c = Carac(pdf);
        var e = Palavra(c, "esquerda");
        var m = Palavra(c, "centro");
        var d = Palavra(c, "direita");
        Assert.Equal(Margem, e[0].X0, 0.5f);
        Assert.Equal(A4W / 2, (m[0].X0 + m[^1].X1) / 2, 1f);
        Assert.Equal(A4W - Margem, d[^1].X1, 1f);
    }

    [Fact] // justificado: as linhas cheias terminam na margem direita; a última fica à esquerda
    public void Justificado()
    {
        var texto = string.Join(" ", Enumerable.Repeat("palavra comprida", 40)) + " fim";
        var c = Carac(Pdf(P(T(texto)) with { Alinhamento = AlinhamentoDoParagrafo.Justificado }));
        var linhas = c.Where(x => x.C != " ").GroupBy(x => MathF.Round(x.Y)).OrderByDescending(g => g.Key).ToList();
        Assert.True(linhas.Count >= 3);
        foreach (var l in linhas.Take(linhas.Count - 1)) Assert.Equal(A4W - Margem, l.Max(x => x.X1), 1f);
        Assert.True(linhas[^1].Max(x => x.X1) < A4W - Margem - 50f);
    }

    [Fact]
    public void Recuos_EEspacos()
    {
        var longo = string.Join(" ", Enumerable.Repeat("recuo", 60));
        var pdf = Pdf(
            P(T("primeiro")),
            P(T(longo)) with { RecuoEsquerdoPt = 36f, RecuoDireitoPt = 72f, RecuoPrimeiraLinhaPt = 18f, EspacoAntesPt = 30f });
        var c = Carac(pdf);
        var p1 = Palavra(c, "primeiro");
        var linhas = c.Where(x => x.C == "r" || x.C == "e" || x.C == "c" || x.C == "u" || x.C == "o")
            .Where(x => x.Y < p1[0].Y - 1).GroupBy(x => MathF.Round(x.Y)).OrderByDescending(g => g.Key).ToList();
        Assert.Equal(Margem + 36f + 18f, linhas[0].Min(x => x.X0), 0.5f);   // 1ª linha: recuo + recuo da 1ª linha
        Assert.Equal(Margem + 36f, linhas[1].Min(x => x.X0), 0.5f);         // demais: só o recuo
        Assert.True(linhas[0].Max(x => x.X1) <= A4W - Margem - 72f + 0.5f); // recuo direito respeitado
        float gap = p1[0].Y - linhas[0].Key;
        Assert.InRange(gap, 30f + 12f, 30f + 12f * 1.6f);                    // espaço antes + 1 entrelinha
    }

    [Fact] // recuos absurdos não derrubam a conversão
    public void Recuos_Absurdos_Normalizados()
    {
        var pdf = Pdf(P(T("abc def ghi")) with
        {
            RecuoEsquerdoPt = 1e6f, RecuoDireitoPt = float.NaN, RecuoPrimeiraLinhaPt = -1e6f,
            EspacoAntesPt = float.PositiveInfinity, EspacoDepoisPt = -5f,
        });
        Assert.Contains("abc", Texto(pdf));
    }

    [Fact] // marcador de lista: desenhado antes do texto; as linhas seguintes alinham com o texto (recuo pendente)
    public void Marcador_RecuoPendente()
    {
        var longo = string.Join(" ", Enumerable.Repeat("item", 50));
        var c = Carac(Pdf(P(T(longo)) with { Marcador = "•", RecuoEsquerdoPt = 36f }));
        Assert.Equal("•", c[0].C);
        var linhas = c.Where(x => x.C == "i").GroupBy(x => MathF.Round(x.Y)).OrderByDescending(g => g.Key).ToList();
        Assert.True(linhas.Count >= 2);
        Assert.Equal(linhas[0].Min(x => x.X0), linhas[1].Min(x => x.X0), 0.5f);
        Assert.True(c[0].X0 < linhas[0].Min(x => x.X0) - 3f);
        Assert.True(c[0].X0 >= Margem - 0.5f);
        Assert.StartsWith("• item", Texto(Pdf(P(T("item")) with { Marcador = "•", RecuoEsquerdoPt = 36f })));
        Assert.StartsWith("1. item", Texto(Pdf(P(T("item")) with { Marcador = "1.", RecuoEsquerdoPt = 36f })));
    }

    [Fact]
    public void Tab_EQuebraDeLinha()
    {
        var c = Carac(Pdf(P(T("a\tb\nc"))));
        var a = Palavra(c, "a")[0];
        var b = Palavra(c, "b")[0];
        var cc = Palavra(c, "c")[0];
        Assert.True(b.X0 - a.X1 > 20f, "a tabulação não abriu espaço");
        Assert.Equal(a.Y, b.Y, 0.1f);
        Assert.True(cc.Y < a.Y - 10f, "a quebra de linha não desceu");
        Assert.Equal(Margem, cc.X0, 0.5f);
    }

    [Fact] // parágrafo vazio ocupa uma linha (como no editor)
    public void ParagrafoVazio_OcupaUmaLinha()
    {
        float Distancia(byte[] pdf)
        {
            var c = Carac(pdf);
            return Palavra(c, "a")[0].Y - Palavra(c, "b")[0].Y;
        }
        float sem = Distancia(Pdf(P(T("a")), P(T("b"))));
        float com = Distancia(Pdf(P(T("a")), P() with { TamanhoPadraoPt = 12f }, P(T("b"))));
        Assert.InRange(com - sem, 12f, 12f * 1.6f);
    }

    [Fact]
    public void QuebraDePagina()
    {
        var pdf = Pdf(P(T("um")), P(T("dois")) with { QuebraDePaginaAntes = true }, P(T("tres")));
        Assert.Equal(2, Paginas(pdf));
        Assert.Equal("um", Texto(pdf, 1));
        Assert.Equal("dois\ntres", Texto(pdf, 2));
    }

    [Fact] // quebra antes do 1º parágrafo não gera página em branco
    public void QuebraDePagina_NoInicio_SemPaginaEmBranco()
    {
        var pdf = Pdf(P(T("um")) with { QuebraDePaginaAntes = true });
        Assert.Equal(1, Paginas(pdf));
    }

    [Fact]
    public void TextoLongo_VariasPaginas()
    {
        var ps = Enumerable.Range(1, 200).Select(i => P(T($"Parágrafo {i}"))).ToArray();
        var pdf = Pdf(ps);
        Assert.True(Paginas(pdf) >= 3);
        Assert.Contains("Parágrafo 200", Texto(pdf, Paginas(pdf)));
    }

    [Fact]
    public void DocumentoVazio_UmaPaginaEmBranco()
    {
        var pdf = _editor.DocumentoFormatadoParaPdf(D());
        Assert.Equal(1, Paginas(pdf));
        Assert.Empty(Carac(pdf));
    }

    // ================================================================================================================
    // limites e erros
    // ================================================================================================================

    [Fact]
    public void Nulo() => Assert.Throws<ArgumentNullException>(() => _editor.DocumentoFormatadoParaPdf(null!));

    [Fact]
    public void TrechoComTextoNulo_ViraVazio()
    {
        var pdf = Pdf(P(new TrechoFormatado(null!), T("x")));
        Assert.Equal("x", Texto(pdf));
    }

    [Fact]
    public void ParagrafosDemais_Recusado()
    {
        var ps = Enumerable.Repeat(P(), LimitesDeDocumentoFormatado.MaxParagrafos + 1).ToArray();
        var ex = Assert.Throws<PdfEditingException>(() => Pdf(ps));
        Assert.StartsWith("Não foi possível converter o documento: ", ex.Message);
        Assert.Contains("parágrafos demais", ex.Message);
    }

    [Fact]
    public void CaracteresDemais_Recusado()
    {
        var bloco = new string('a', 100_000);
        int n = LimitesDeDocumentoFormatado.MaxCaracteres / bloco.Length + 1;
        var ps = Enumerable.Range(0, n).Select(_ => P(T(bloco))).ToArray();
        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<PdfEditingException>(() => Pdf(ps));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), "recusa tem de vir antes de desenhar");
        Assert.Contains("texto demais", ex.Message);
    }

    [Fact] // o limite de páginas é conferido DURANTE a paginação (cada página nova) — parâmetro interno para o teste
    public void PaginasDemais_Recusado()
    {
        var ps = Enumerable.Range(0, 10).Select(i => P(T($"p{i}")) with { QuebraDePaginaAntes = true }).ToArray();
        Assert.Equal(10, Paginas(DocumentoFormatadoConversion.ParaPdf(D(ps), maxPaginas: 10)));
        var ex = Assert.Throws<PdfEditingException>(() => DocumentoFormatadoConversion.ParaPdf(D(ps), maxPaginas: 9));
        Assert.Equal("Não foi possível converter o documento: ele daria mais de 9 páginas.", ex.Message);
    }

    // ================================================================================================================
    // desempenho
    // ================================================================================================================

    [Fact] // documento de ~300 páginas: parágrafos com trechos mistos (negrito/itálico/cor/serif), justificados
    public void Desempenho_300Paginas()
    {
        var ps = new List<ParagrafoFormatado>();
        for (int i = 0; ps.Count < 4_500; i++)
        {
            ps.Add(P(
                T($"Seção {i}. ", b: true, tam: 12f),
                T("Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. "),
                T("Ação e coração em itálico. ", i: true, fam: "Times New Roman"),
                T("Destaque vermelho.", cor: 0xFFCC0000, u: true)) with
            {
                Alinhamento = AlinhamentoDoParagrafo.Justificado, EspacoDepoisPt = 6f,
            });
        }
        var sw = Stopwatch.StartNew();
        var pdf = Pdf(ps.ToArray());
        sw.Stop();
        int paginas = Paginas(pdf);
        saida.WriteLine($"{ps.Count} parágrafos -> {paginas} páginas em {sw.Elapsed.TotalSeconds:F1} s, {pdf.Length / 1024} KB");
        Assert.InRange(paginas, 250, 400);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"{sw.Elapsed}");
    }
}
