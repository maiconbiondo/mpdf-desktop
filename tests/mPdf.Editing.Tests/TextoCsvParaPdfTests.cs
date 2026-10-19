using System.Diagnostics;
using System.Text;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using mPdf.Rendering;
using Xunit.Abstractions;

namespace mPdf.Editing.Tests;

/// Abrir textos, Task 3 (2026-10-17): `IPdfEditor.TextoParaPdf` e `CsvParaPdf`. Oráculos independentes do conversor:
/// extração de texto (iText), posições/fonte/tamanho de cada trecho desenhado (escuta do processador de conteúdo),
/// tamanho/orientação das páginas lido de volta e render PDFium (o texto aparece). Fixtures sintéticas.
public class TextoCsvParaPdfTests(ITestOutputHelper saida)
{
    private readonly PdfEditor _editor = new();

    // ---- oráculos ------------------------------------------------------------------------------------------------

    private sealed record Trecho(int Pagina, string Texto, float X0, float X1, float Y, string Fonte, float Tamanho);

    private sealed class Coletor(int pagina, List<Trecho> destino) : IEventListener
    {
        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is not TextRenderInfo info) return;
            var ini = info.GetBaseline().GetStartPoint();
            var fim = info.GetBaseline().GetEndPoint();
            float escala = info.GetTextMatrix().Get(0); // Tm escala (o iText Layout usa Tf direto, Tm = 1)
            destino.Add(new Trecho(pagina, info.GetText(), ini.Get(0), fim.Get(0), ini.Get(1),
                info.GetFont().GetFontProgram().GetFontNames().GetFontName() ?? "", info.GetFontSize() * escala));
        }

        public ICollection<EventType> GetSupportedEvents() => [EventType.RENDER_TEXT];
    }

    private static List<Trecho> Trechos(byte[] pdf)
    {
        var lista = new List<Trecho>();
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            new PdfCanvasProcessor(new Coletor(p, lista)).ProcessPageContent(doc.GetPage(p));
        return lista;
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

    private static string[] LinhasDaPagina(byte[] pdf, int pagina = 1) => Texto(pdf, pagina).Split('\n');

    /// Toda fonte do PDF é EMBUTIDA (FontFile2) — nada depende das fontes da máquina que abre o PDF.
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

    private static int PixelsEscuros(byte[] pdf, int pagina = 0)
    {
        using var r = new PdfDocumentRenderer(pdf);
        var p = r.RenderPage(pagina, 1.0);
        int n = 0;
        for (int i = 0; i < p.Bgra.Length; i += 4) if (p.Bgra[i] < 128 && p.Bgra[i + 1] < 128 && p.Bgra[i + 2] < 128) n++;
        return n;
    }

    // ================================================================================================================
    // TXT
    // ================================================================================================================

    [Fact]
    public void Texto_A4Retrato_FonteMonoEmbutida_10pt()
    {
        var pdf = _editor.TextoParaPdf("olá");
        var (w, h) = Tamanho(pdf);
        Assert.Equal(595.28f, w, 0.5f);
        Assert.Equal(841.89f, h, 0.5f);
        var t = Assert.Single(Trechos(pdf), x => x.Texto.Trim().Length > 0);
        Assert.Contains("DejaVuSansMono", t.Fonte);
        Assert.Equal(10f, t.Tamanho, 0.01f);
        Assert.Empty(FontesNaoEmbutidas(pdf));
        // margens de ~2 cm: o texto começa a 56,7 pt da esquerda e perto do topo
        Assert.Equal(56.69f, t.X0, 0.5f);
        Assert.InRange(h - t.Y, 56.69f, 56.69f + 14f);
    }

    [Fact]
    public void Texto_AcentosESimbolos_Extraiveis()
    {
        const string s = "Ação, coração, pão — “aspas” ‘simples’ – € 1.234,56 ç Ç ã õ â ê ô à ü ñ ° ª º § ¹ ½ …";
        var pdf = _editor.TextoParaPdf(s);
        var linhas = LinhasDaPagina(pdf); // > 80 colunas: quebra na 80ª
        Assert.Equal(80, linhas[0].Length);
        Assert.Equal(s, linhas[0] + linhas[1]);
        Assert.True(PixelsEscuros(pdf) > 200, "o texto não apareceu no render");
    }

    [Fact]
    public void Texto_ColunasAlinhadas_Monoespacada()
    {
        // mesmo nº de caracteres antes do '|' em cada linha -> o '|' cai no MESMO x (largura igual p/ todo caractere)
        var pdf = _editor.TextoParaPdf("iiii|\nWWWW|\nçãõé|\n1234|");
        var xs = new List<float>();
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var lista = new List<(string C, float X)>();
        new PdfCanvasProcessor(new PorCaractere(lista)).ProcessPageContent(doc.GetPage(1));
        var barras = lista.Where(c => c.C == "|").Select(c => c.X).ToList();
        Assert.Equal(4, barras.Count);
        Assert.All(barras, x => Assert.Equal(barras[0], x, 0.01f));
        Assert.Equal(56.69f + 4 * 6.02f, barras[0], 0.1f); // 4 colunas de 0,602 em a 10 pt
    }

    private sealed class PorCaractere(List<(string C, float X)> destino) : IEventListener
    {
        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is not TextRenderInfo info) return;
            foreach (var c in info.GetCharacterRenderInfos())
                destino.Add((c.GetText(), c.GetBaseline().GetStartPoint().Get(0)));
        }

        public ICollection<EventType> GetSupportedEvents() => [EventType.RENDER_TEXT];
    }

    [Fact]
    public void Texto_LinhaLonga_QuebraNa80aColuna_SemPerderNada()
    {
        var linha = string.Concat(Enumerable.Range(0, 200).Select(i => (char)('a' + i % 26)));
        var pdf = _editor.TextoParaPdf(linha + "\nfim");
        var linhas = LinhasDaPagina(pdf);
        Assert.Equal(TextoConversion.ColunasPorLinha, linhas[0].Length);
        Assert.Equal(80, linhas[0].Length);
        Assert.Equal(linha, linhas[0] + linhas[1] + linhas[2]);
        Assert.Equal(40, linhas[2].Length);
        Assert.Equal("fim", linhas[3]);
        // nada passa da margem direita (595,28 - 56,69)
        Assert.All(Trechos(pdf), t => Assert.True(t.X1 <= 595.28f - 56.69f + 0.5f, $"x1 {t.X1}"));
    }

    [Fact]
    public void Texto_LinhaLonga_ComAcentos_QuebraPorCaractere()
    {
        var linha = new string('ç', 85);
        var linhas = LinhasDaPagina(_editor.TextoParaPdf(linha));
        Assert.Equal(new string('ç', 80), linhas[0]);
        Assert.Equal(new string('ç', 5), linhas[1]);
    }

    [Fact]
    public void Texto_VariasPaginas_60LinhasPorPagina()
    {
        var texto = string.Join("\n", Enumerable.Range(1, 150).Select(i => $"linha {i}"));
        var pdf = _editor.TextoParaPdf(texto);
        Assert.Equal(TextoConversion.LinhasPorPagina, 60);
        Assert.Equal(3, Paginas(pdf));
        Assert.Equal("linha 1", LinhasDaPagina(pdf, 1)[0]);
        Assert.Equal("linha 60", LinhasDaPagina(pdf, 1)[^1]);
        Assert.Equal("linha 61", LinhasDaPagina(pdf, 2)[0]);
        Assert.Equal("linha 150", LinhasDaPagina(pdf, 3)[^1]);
        // a última linha da página fica acima da margem inferior
        Assert.All(Trechos(pdf), t => Assert.True(t.Y >= 56.69f, $"y {t.Y}"));
    }

    [Fact]
    public void Texto_FormFeed_NovaPagina()
    {
        var pdf = _editor.TextoParaPdf("página um\fpágina dois\n\fpágina três\f");
        Assert.Equal(3, Paginas(pdf)); // \f final não gera página em branco
        Assert.Equal("página um", Texto(pdf, 1).Trim());
        Assert.Equal("página dois", Texto(pdf, 2).Trim());
        Assert.Equal("página três", Texto(pdf, 3).Trim());
    }

    [Fact]
    public void Texto_FormFeedSeguidos_PaginaEmBrancoNoMeio()
    {
        var pdf = _editor.TextoParaPdf("a\f\fb");
        Assert.Equal(3, Paginas(pdf));
        Assert.Equal("", Texto(pdf, 2).Trim());
    }

    [Theory]
    [InlineData("a\tb", "a       b")]
    [InlineData("abcdefg\tb", "abcdefg b")]
    [InlineData("abcdefgh\tb", "abcdefgh        b")]
    [InlineData("\tx", "        x")]
    [InlineData("ção\tz", "ção     z")]
    public void Texto_Tab_Expandida8Colunas(string entrada, string esperado) =>
        Assert.Equal(esperado, LinhasDaPagina(_editor.TextoParaPdf(entrada))[0]);

    [Fact]
    public void Texto_CrLf_Aceito() =>
        Assert.Equal(["a", "b", "c"], LinhasDaPagina(_editor.TextoParaPdf("a\r\nb\rc")));

    [Fact]
    public void Texto_ForaDaFonte_ViraSubstituto_SemExcecao()
    {
        var pdf = _editor.TextoParaPdf("a中b😀c");
        Assert.Equal("a�b�c", LinhasDaPagina(pdf)[0]);
        // e o glifo desenhado é o U+FFFD DA FONTE, nunca o .notdef (gid 0, uma caixa vazia) — a extração sozinha não
        // distingue os dois (o iText também extrai o .notdef como U+FFFD)
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var gids = new List<int>();
        new PdfCanvasProcessor(new Gids(gids)).ProcessPageContent(doc.GetPage(1));
        Assert.Equal(5, gids.Count);
        Assert.DoesNotContain(0, gids);
    }

    private sealed class Gids(List<int> destino) : IEventListener
    {
        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is not TextRenderInfo info) return;
            var b = info.GetPdfString().GetValueBytes(); // Identity-H: 2 bytes por glifo
            for (int i = 0; i + 1 < b.Length; i += 2) destino.Add(b[i] << 8 | b[i + 1]);
        }

        public ICollection<EventType> GetSupportedEvents() => [EventType.RENDER_TEXT];
    }

    [Fact] // o substituto ocupa 1 coluna: 79 'a' + 1 fora da fonte = linha cheia; o 'b' vai para a linha seguinte
    public void Texto_ForaDaFonte_SubstitutoOcupaUmaColuna()
    {
        var linhas = LinhasDaPagina(_editor.TextoParaPdf(new string('a', 79) + "中b"));
        Assert.Equal(new string('a', 79) + "�", linhas[0]);
        Assert.Equal("b", linhas[1]);
    }

    [Fact]
    public void Texto_ControlesInvisiveis_Descartados() =>
        Assert.Equal("abcd", LinhasDaPagina(_editor.TextoParaPdf("a\0b\u001Ac​d\u001A"))[0]);

    [Fact]
    public void Texto_DecompostoNfd_ViraComposto() =>
        Assert.Equal("ação", LinhasDaPagina(_editor.TextoParaPdf("ação"))[0]);

    [Fact]
    public void Texto_SurrogateIsolado_SemExcecao() =>
        Assert.Equal("a�b", LinhasDaPagina(_editor.TextoParaPdf("a\uD800b"))[0]);

    [Fact]
    public void Texto_EspacosIniciais_Preservados() =>
        Assert.Equal("    recuo", LinhasDaPagina(_editor.TextoParaPdf("    recuo"))[0]);

    [Fact]
    public void Texto_Vazio_UmaPaginaEmBranco()
    {
        var pdf = _editor.TextoParaPdf("");
        Assert.Equal(1, Paginas(pdf));
        Assert.Equal("", Texto(pdf).Trim());
    }

    [Fact]
    public void Texto_Nulo_ArgumentNull() => Assert.Throws<ArgumentNullException>(() => _editor.TextoParaPdf(null!));

    [Fact]
    public void Texto_PaginasDemais_RecusaRapido()
    {
        var sw = Stopwatch.StartNew();
        var texto = new string('\n', LimitesDeTexto.MaxPaginasTexto * TextoConversion.LinhasPorPagina);
        var ex = Assert.Throws<PdfEditingException>(() => _editor.TextoParaPdf(texto + "x"));
        Assert.Contains("5.000 páginas", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"levou {sw.Elapsed}");
    }

    [Fact]
    public void Texto_FormFeedsDemais_Recusa() =>
        Assert.Throws<PdfEditingException>(() => _editor.TextoParaPdf(new string('\f', LimitesDeTexto.MaxPaginasTexto) + "x"));

    [Fact]
    public void Texto_LinhaGiganteSemQuebra_Recusa() =>
        Assert.Throws<PdfEditingException>(() =>
            _editor.TextoParaPdf(new string('x', LimitesDeTexto.MaxPaginasTexto * 60 * 80 + 1)));

    [Fact]
    public void Texto_NoLimiteDePaginas_Aceita()
    {
        var pdf = _editor.TextoParaPdf(string.Concat(Enumerable.Repeat("x\f", LimitesDeTexto.MaxPaginasTexto)));
        Assert.Equal(LimitesDeTexto.MaxPaginasTexto, Paginas(pdf));
    }

    // ================================================================================================================
    // CSV
    // ================================================================================================================

    private static IReadOnlyList<IReadOnlyList<string>> Csv(params string[][] linhas) => linhas;

    private static string[][] Tabela(int linhas, int colunas, Func<int, int, string> celula)
    {
        var t = new string[linhas][];
        for (int i = 0; i < linhas; i++)
        {
            t[i] = new string[colunas];
            for (int j = 0; j < colunas; j++) t[i][j] = celula(i, j);
        }
        return t;
    }

    [Fact]
    public void Csv_Simples_Retrato_CabecalhoNegrito_9pt()
    {
        var pdf = _editor.CsvParaPdf(Csv(["Nome", "Município"], ["João", "São Paulo"], ["Conceição", "Ponta Grossa"]), true);
        var (w, h) = Tamanho(pdf);
        Assert.True(h > w, "retrato");
        var tr = Trechos(pdf);
        var nome = tr.Single(t => t.Texto == "Nome");
        Assert.Contains("Bold", nome.Fonte);
        Assert.DoesNotContain("Bold", tr.Single(t => t.Texto == "João").Fonte);
        Assert.Equal(9f, nome.Tamanho, 0.01f);
        Assert.Contains("São Paulo", Texto(pdf));
        Assert.Contains("Conceição", Texto(pdf));
        Assert.Empty(FontesNaoEmbutidas(pdf));
        Assert.True(PixelsEscuros(pdf) > 200);
    }

    [Fact]
    public void Csv_ColunasAlinhadas_TextoAEsquerda()
    {
        var pdf = _editor.CsvParaPdf(Csv(["a", "b"], ["x", "texto"], ["xxxxxxxx", "t"]), true);
        var tr = Trechos(pdf);
        // 2ª coluna: todos começam no mesmo x
        var xs = tr.Where(t => t.Texto is "b" or "texto" or "t").Select(t => t.X0).ToList();
        Assert.Equal(3, xs.Count);
        Assert.All(xs, x => Assert.Equal(xs[0], x, 0.01f));
        // e a 2ª coluna começa depois do texto mais longo da 1ª
        Assert.True(xs[0] > tr.Single(t => t.Texto == "xxxxxxxx").X1);
    }

    [Fact]
    public void Csv_NumerosPtBr_AlinhadosADireita()
    {
        var pdf = _editor.CsvParaPdf(Csv(
            ["Item", "Valor"],
            ["a", "1,00"],
            ["b", "1.234,56"],
            ["c", "-5,00"],
            ["d", "(10,50)"],
            ["e", "R$ 10,00"],
            ["f", "12,5%"]), true);
        var tr = Trechos(pdf);
        var direita = new[] { "1,00", "1.234,56", "-5,00", "(10,50)", "R$ 10,00", "12,5%", "Valor" }
            .Select(s => tr.Single(t => t.Texto == s).X1).ToList();
        Assert.All(direita, x => Assert.Equal(direita[0], x, 0.05f));
        // a coluna de texto continua à esquerda
        var esquerda = new[] { "Item", "a", "b" }.Select(s => tr.Single(t => t.Texto == s).X0).ToList();
        Assert.All(esquerda, x => Assert.Equal(esquerda[0], x, 0.05f));
    }

    [Theory]
    [InlineData("1.234,56", true)]
    [InlineData("-1.234.567,8", true)]
    [InlineData("42", true)]
    [InlineData("0,5", true)]
    [InlineData("−3,2", true)]
    [InlineData("-R$ 5,00", true)]
    [InlineData("R$1.000", true)]
    [InlineData("1.5", false)]
    [InlineData("01/02/2026", false)]
    [InlineData("84000-000", false)]
    [InlineData("abc", false)]
    [InlineData("", false)]
    [InlineData("1,2,3", false)]
    public void Csv_DeteccaoDeNumero(string s, bool numero) => Assert.Equal(numero, TextoConversion.EhNumero(s));

    [Theory] // quebra da célula: no último espaço; sem espaço, no caractere; espaço na quebra nunca começa a linha seguinte
    [InlineData("abcd efgh", 4, new[] { "abcd", "efgh" })]
    [InlineData("valor 10-10 abc", 5, new[] { "valor", "10-10", "abc" })]
    [InlineData("ab cdefg hij", 4, new[] { "ab", "cdef", "g", "hij" })]
    [InlineData("abcdefghij", 4, new[] { "abcd", "efgh", "ij" })]
    [InlineData("a b c d e f", 3, new[] { "a b", "c d", "e f" })]
    [InlineData("  recuo", 10, new[] { "  recuo" })]
    [InlineData("l1\nl2 longa", 5, new[] { "l1", "l2", "longa" })]
    [InlineData("", 5, new[] { "" })]
    public void Csv_QuebraDaCelula(string texto, int capacidade, string[] esperado)
    {
        var linhas = TextoConversion.Quebrar(texto, capacidade, _ => 1);
        Assert.Equal(esperado, linhas.Select(l => l.Texto).ToArray());
        Assert.All(linhas, l => Assert.Equal(l.Texto.Length, l.Colunas));
        Assert.All(linhas, l => Assert.True(l.Colunas <= capacidade));
    }

    [Fact]
    public void Csv_ColunaMista_CabecalhoAEsquerda()
    {
        var pdf = _editor.CsvParaPdf(Csv(["Cód", "x"], ["12", "a"], ["ABC", "b"]), true);
        var tr = Trechos(pdf);
        Assert.Equal(tr.Single(t => t.Texto == "Cód").X0, tr.Single(t => t.Texto == "ABC").X0, 0.05f);
        Assert.True(tr.Single(t => t.Texto == "12").X1 >= tr.Single(t => t.Texto == "ABC").X1 - 0.05f);
    }

    [Fact]
    public void Csv_VariasPaginas_CabecalhoRepetido()
    {
        var linhas = Tabela(201, 3, (i, j) => i == 0 ? $"Coluna{j}" : $"v{i}-{j}");
        var pdf = _editor.CsvParaPdf(linhas, true);
        int n = Paginas(pdf);
        Assert.True(n >= 3, $"{n} páginas");
        var tr = Trechos(pdf);
        for (int p = 1; p <= n; p++)
        {
            var daPagina = tr.Where(t => t.Pagina == p).ToList();
            var cab = daPagina.Single(t => t.Texto == "Coluna0");
            Assert.Contains("Bold", cab.Fonte);
            Assert.True(daPagina.Where(t => t.Texto != "Coluna0").All(t => t.Y <= cab.Y + 0.01f), $"cabeçalho não está no topo da página {p}");
        }
        // nenhuma linha some e nenhuma se repete
        for (int i = 1; i <= 200; i++) Assert.Single(tr, t => t.Texto == $"v{i}-0");
    }

    [Fact]
    public void Csv_SemCabecalho_NaoRepete()
    {
        var linhas = Tabela(200, 2, (i, j) => $"v{i}-{j}");
        var pdf = _editor.CsvParaPdf(linhas, false);
        var tr = Trechos(pdf);
        Assert.Single(tr, t => t.Texto == "v0-0");
        Assert.DoesNotContain(tr, t => t.Fonte.Contains("Bold"));
        Assert.True(Paginas(pdf) >= 2);
    }

    [Fact]
    public void Csv_MuitasColunas_Paisagem()
    {
        var pdf = _editor.CsvParaPdf(Tabela(5, 10, (i, j) => $"coluna{j:00}xy"), true); // 10 x 10 caracteres: não cabe em retrato a 9 pt, cabe em paisagem
        var (w, h) = Tamanho(pdf);
        Assert.True(w > h, "paisagem");
        Assert.Equal(9f, Trechos(pdf).First().Tamanho, 0.01f);
    }

    [Fact]
    public void Csv_MuitoLarga_ReduzFonteAteOMinimo()
    {
        var pdf = _editor.CsvParaPdf(Tabela(5, 18, (i, j) => $"c{j:00}-abcd"), true); // 18 x 8: não cabe em paisagem a 9 pt, cabe a ~7,5 pt
        var (w, h) = Tamanho(pdf);
        Assert.True(w > h);
        var tam = Trechos(pdf).Select(t => t.Tamanho).Distinct().ToList();
        var f = Assert.Single(tam);
        Assert.InRange(f, TextoConversion.FonteCsvMinima, TextoConversion.FonteCsvPadrao - 0.5f);
        // não quebrou: cada célula numa linha só (um trecho por célula)
        Assert.Single(Trechos(pdf), t => t.Texto == "c00-abcd" && t.Pagina == 1 && t.Fonte.Contains("Bold"));
        Assert.All(Trechos(pdf), t => Assert.True(t.X1 <= w - 40f, $"passou da margem: {t.X1}"));
    }

    [Fact]
    public void Csv_LargaDemais_FonteMinima_QuebraNaCelula_SemPerderTexto()
    {
        // 40 colunas x 30 caracteres a 6 pt não cabem na paisagem -> faixas de colunas (revisão M6) e, em cada faixa,
        // colunas proporcionais com quebra dentro da célula
        var linhas = Tabela(4, 40, (i, j) => $"{(char)('A' + j % 26)}{i}" + new string((char)('a' + j % 26), 28));
        var pdf = _editor.CsvParaPdf(linhas, false);
        var (w, h) = Tamanho(pdf);
        Assert.True(w > h);
        var todos = Trechos(pdf);
        var tr = todos.Where(t => !t.Texto.StartsWith("Colunas ")).ToList(); // sem os rótulos das faixas
        int faixas = int.Parse(System.Text.RegularExpressions.Regex.Match(
            todos.First(t => t.Texto.StartsWith("Colunas ")).Texto, @"faixa 1 de (\d+)\)").Groups[1].Value);
        Assert.All(tr, t => Assert.Equal(TextoConversion.FonteCsvMinima, t.Tamanho, 0.01f));
        Assert.All(todos, t => Assert.True(t.X1 <= w - 40f, $"passou da margem: {t.X1}"));
        // todo caractere de toda célula aparece (contagem exata; a 1ª coluna se repete em cada faixa, sem cabeçalho)
        int esperado = linhas.Sum(l => l.Sum(c => c.Length)) + (faixas - 1) * linhas.Sum(l => l[0].Length);
        Assert.Equal(esperado, tr.Sum(t => t.Texto.Count(ch => !char.IsWhiteSpace(ch))));
        Assert.True(tr.Count > 4 * 40, "o texto deveria ter quebrado em várias linhas por célula");
    }

    [Fact]
    public void Csv_LinhasIrregulares_Completadas()
    {
        var pdf = _editor.CsvParaPdf(Csv(["a", "b", "c"], ["1"], ["x", "y", "z", "extra"]), true);
        Assert.Contains("extra", Texto(pdf));
    }

    [Fact]
    public void Csv_QuebraDeLinhaNaCelula_Respeitada()
    {
        var pdf = _editor.CsvParaPdf(Csv(["a", "b"], ["linha 1\nlinha 2", "z"]), true);
        var tr = Trechos(pdf);
        var l1 = tr.Single(t => t.Texto == "linha 1");
        var l2 = tr.Single(t => t.Texto == "linha 2");
        Assert.True(l2.Y < l1.Y);
        Assert.Equal(l1.X0, l2.X0, 0.05f);
    }

    [Fact]
    public void Csv_ForaDaFonte_Substituto() =>
        Assert.Contains("a�b", Texto(_editor.CsvParaPdf(Csv(["x"], ["a😀b"]), true)));

    [Fact]
    public void Csv_CelulaMaiorQueAPagina_DivideEntrePaginas()
    {
        // célula de 5.000 caracteres numa coluna estreita (50 colunas) -> mais alta que uma página
        var linhas = Tabela(2, 50, (i, j) => i == 1 && j == 0 ? new string('k', LimitesDeTexto.MaxCaracteresPorCelulaCsv) : $"{j}");
        var sw = Stopwatch.StartNew();
        var pdf = _editor.CsvParaPdf(linhas, true);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), $"levou {sw.Elapsed}");
        Assert.True(Paginas(pdf) >= 2);
        Assert.Equal(LimitesDeTexto.MaxCaracteresPorCelulaCsv, Trechos(pdf).Sum(t => t.Texto.Count(c => c == 'k')));
    }

    [Fact]
    public void Csv_Vazio_PdfEditingException()
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf([], true));
        Assert.Contains("vazio", ex.Message);
        Assert.Contains("vazio", Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Csv([""], [""]), true)).Message);
        Assert.Contains("vazio", Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Csv([]), true)).Message);
    }

    [Fact]
    public void Csv_SoCabecalho_Aceito() => Assert.Contains("Título", Texto(_editor.CsvParaPdf(Csv(["Título", "x"]), true)));

    [Fact]
    public void Csv_Nulo_ArgumentNull()
    {
        Assert.Throws<ArgumentNullException>(() => _editor.CsvParaPdf(null!, true));
        Assert.Throws<ArgumentNullException>(() => _editor.CsvParaPdf(Csv(["a"], null!), true));
    }

    [Fact]
    public void Csv_LinhasDemais_Recusa()
    {
        var linha = new[] { "1", "2" };
        var linhas = Enumerable.Repeat<IReadOnlyList<string>>(linha, LimitesDeTexto.MaxLinhasCsv + 1).ToList();
        var ex = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(linhas, true));
        Assert.Contains("100.000 linhas", ex.Message);
    }

    [Fact]
    public void Csv_ColunasDemais_Recusa()
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Tabela(2, LimitesDeTexto.MaxColunasCsv + 1, (_, j) => $"{j}"), true));
        Assert.Contains("200 colunas", ex.Message);
    }

    // ---- revisão final I3: preâmbulo (título do extrato) acima da tabela ---------------------------------------------

    [Fact]
    public void Csv_Preambulo_AcimaDaTabela_SoNaPrimeiraPagina()
    {
        var linhas = Tabela(201, 3, (i, j) => i == 0 ? $"Coluna{j}" : $"v{i}-{j}");
        var pdf = _editor.CsvParaPdf(linhas, true, ["Extrato, conta 1234-5", "Período: fevereiro"]);
        Assert.True(Paginas(pdf) >= 2);
        var tr = Trechos(pdf);
        var titulo = tr.Single(t => t.Texto == "Extrato, conta 1234-5");
        var periodo = tr.Single(t => t.Texto == "Período: fevereiro");
        Assert.Equal(1, titulo.Pagina);
        Assert.True(titulo.Y > periodo.Y);
        var cab1 = tr.Single(t => t.Pagina == 1 && t.Texto == "Coluna0");
        Assert.True(periodo.Y > cab1.Y, "o preâmbulo fica acima do cabeçalho");
        Assert.DoesNotContain(tr, t => t.Pagina > 1 && t.Texto.Contains("Extrato"));
        Assert.Single(tr, t => t.Texto == "v200-0"); // nenhuma linha perdida por causa do espaço do título
    }

    // ---- revisão M5: colunas vazias finais ---------------------------------------------------------------------------

    [Fact] // coluna vazia no fim de TODAS as linhas não é desenhada (mesmo conteúdo de página que sem ela)
    public void Csv_ColunasVaziasFinais_NaoDesenhadas()
    {
        var com = _editor.CsvParaPdf(Csv(["a", "b", "", ""], ["1", "2", ""], ["3", "4", "", ""]), true);
        var sem = _editor.CsvParaPdf(Csv(["a", "b"], ["1", "2"], ["3", "4"]), true);
        Assert.Equal(Conteudo(sem), Conteudo(com));
    }

    [Fact] // MaxColunasCsv colunas + uma vazia no fim (ERP que termina a linha com ';'): aceito
    public void Csv_NoLimite_MaisColunaVaziaFinal_Aceito()
    {
        var linhas = Tabela(3, LimitesDeTexto.MaxColunasCsv + 1, (_, j) => j == LimitesDeTexto.MaxColunasCsv ? "" : $"{j}");
        Assert.True(Paginas(_editor.CsvParaPdf(linhas, true)) >= 1);
    }

    private static byte[] Conteudo(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return doc.GetPage(1).GetContentBytes();
    }

    // ---- revisão M6: faixas de colunas em vez de recusar acima de 50 -------------------------------------------------

    [Fact]
    public void Csv_TetoDeColunas_200() => Assert.Equal(200, LimitesDeTexto.MaxColunasCsv);

    [Fact] // 40 colunas que não cabem nem a 6 pt com 8 caracteres legíveis: faixas de colunas, 1ª coluna repetida,
           // cabeçalho em toda página, faixa numerada no topo, nenhuma célula perdida
    public void Csv_MuitasColunas_FaixasDeColunas()
    {
        var linhas = Tabela(6, 40, (i, j) => i == 0 ? $"Coluna{j + 1:00}" : $"v{i}-{j + 1:00}xyzw");
        var pdf = _editor.CsvParaPdf(linhas, true);
        int n = Paginas(pdf);
        Assert.True(n >= 2, $"{n} páginas");
        var tr = Trechos(pdf);
        var rotulos = tr.Where(t => t.Texto.StartsWith("Colunas ")).ToList();
        Assert.Equal(n, rotulos.Count); // um rótulo por página
        int faixas = int.Parse(System.Text.RegularExpressions.Regex.Match(rotulos[0].Texto, @"faixa 1 de (\d+)\)").Groups[1].Value);
        Assert.True(faixas >= 2);
        Assert.StartsWith("Colunas 1–", rotulos[0].Texto);
        Assert.EndsWith($"de 40 (faixa 1 de {faixas})", rotulos[0].Texto);
        Assert.Matches(@"^Colunas 1 e \d+–40 de 40 \(faixa " + faixas + " de " + faixas + @"\)$", rotulos[^1].Texto);
        for (int p = 1; p <= n; p++)
        {
            var daPagina = tr.Where(t => t.Pagina == p).ToList();
            var cab = daPagina.Single(t => t.Texto == "Coluna01"); // a 1ª coluna (chave) em toda faixa
            Assert.Contains("Bold", cab.Fonte);
            var rotulo = daPagina.Single(t => t.Texto.StartsWith("Colunas "));
            Assert.True(rotulo.Y > cab.Y, "o rótulo da faixa fica acima do cabeçalho");
        }
        var (w, _) = Tamanho(pdf);
        Assert.All(tr, t => Assert.True(t.X1 <= w - 40f, $"passou da margem: {t.X1} '{t.Texto}'"));
        Assert.All(tr, t => Assert.True(t.Tamanho >= TextoConversion.FonteCsvMinima - 0.01f));
        for (int i = 1; i <= 5; i++)
        {
            Assert.Equal(faixas, tr.Count(t => t.Texto == $"v{i}-01xyzw")); // chave repetida em cada faixa
            for (int j = 2; j <= 40; j++) Assert.Single(tr, t => t.Texto == $"v{i}-{j:00}xyzw"); // as outras uma vez só
        }
    }

    [Fact] // 200 colunas (o teto novo) convertem; 201 são recusadas com a mensagem pt-BR
    public void Csv_200Colunas_Aceito_201Recusado()
    {
        var pdf = _editor.CsvParaPdf(Tabela(3, 200, (i, j) => $"c{j}"), true);
        Assert.Contains("de 200 (faixa 1 de", Texto(pdf));
        var ex = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Tabela(2, 201, (_, j) => $"{j}"), true));
        Assert.Contains("200 colunas", ex.Message);
    }

    // ---- revisão M7: teto de páginas do CSV ----------------------------------------------------------------------------

    [Fact]
    public void Csv_TetoDePaginas_5000() => Assert.Equal(5_000, LimitesDeTexto.MaxPaginasCsv);

    [Fact] // passa do teto (parâmetro interno pequeno para o teste) -> recusa pt-BR, não um PDF gigante
    public void Csv_AcimaDoTetoDePaginas_Recusa()
    {
        var linhas = Tabela(500, 2, (i, j) => $"v{i}-{j}");
        Assert.True(Paginas(TextoConversion.CsvParaPdf(linhas, true, null, maxPaginas: 50)) > 3);
        var ex = Assert.Throws<PdfEditingException>(() => TextoConversion.CsvParaPdf(linhas, true, null, maxPaginas: 3));
        Assert.Equal("Não foi possível converter o CSV: ele daria mais de 3 páginas.", ex.Message);
    }

    // ---- revisão final M10: mesma rede de exceções não-iText do DocumentoFormatadoConversion ------------------------

    public static TheoryData<Exception> FalhasNaoIText() =>
    [
        new NullReferenceException("Object reference not set to an instance of an object."),
        new InvalidOperationException("Operation is not valid."),
        new IndexOutOfRangeException("Index was outside the bounds of the array."),
        new InvalidCastException("Unable to cast object."),
        new ArgumentException("Value does not fall within the expected range."),
    ];

    [Theory]
    [MemberData(nameof(FalhasNaoIText))]
    public void TextoECsv_FalhaNaoIText_ViraPdfEditingExceptionPtBr(Exception falha)
    {
        TextoConversion.FalhaInjetadaParaTeste = () => throw falha;
        try
        {
            var txt = Assert.Throws<PdfEditingException>(() => _editor.TextoParaPdf("x"));
            Assert.Equal("Não foi possível converter o texto: erro ao gerar o PDF.", txt.Message);
            Assert.Same(falha, txt.InnerException);
            var csv = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Csv(["a"], ["1"]), true));
            Assert.Equal("Não foi possível converter o CSV: erro ao gerar o PDF.", csv.Message);
            Assert.Same(falha, csv.InnerException);
        }
        finally { TextoConversion.FalhaInjetadaParaTeste = null; }
    }

    [Fact]
    public void Csv_CelulaGrandeDemais_Recusa()
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.CsvParaPdf(Csv(["a"], [new string('x', LimitesDeTexto.MaxCaracteresPorCelulaCsv + 1)]), true));
        Assert.Contains("5.000 caracteres", ex.Message);
    }

    [Fact]
    public void Csv_50MilLinhas_TempoEMemoriaRazoaveis()
    {
        var linhas = Tabela(50_001, 6, (i, j) => i == 0 ? $"Coluna {j}" : j switch
        {
            0 => i.ToString(),
            1 => $"Cliente número {i}",
            2 => "São José dos Pinhais",
            3 => (i * 1.5).ToString("N2", new System.Globalization.CultureInfo("pt-BR")),
            4 => "2026-10-17",
            _ => i % 7 == 0 ? "-12,30" : "ok",
        });
        GC.Collect();
        long antes = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var pdf = _editor.CsvParaPdf(linhas, true);
        sw.Stop();
        long alocado = GC.GetTotalAllocatedBytes(true) - antes;
        int paginas = Paginas(pdf);
        saida.WriteLine($"50.000 linhas x 6: {sw.Elapsed.TotalSeconds:F1} s, {paginas} páginas, PDF {pdf.Length / 1024.0 / 1024:F1} MB, " +
                        $"alocado {alocado / 1024.0 / 1024:F0} MB, working set {Process.GetCurrentProcess().PeakWorkingSet64 / 1024.0 / 1024:F0} MB");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(120), $"levou {sw.Elapsed}");
        Assert.True(paginas > 500);
    }
}
