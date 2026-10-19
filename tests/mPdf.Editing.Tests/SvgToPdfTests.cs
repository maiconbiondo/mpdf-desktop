using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using mPdf.Rendering;

namespace mPdf.Editing.Tests;

/// Abrir imagens, Task 2 (2026-10-17): `IPdfEditor.SvgToPdf` — SVG -> PDF VETORIAL (módulo SVG do iText 9.7, que já
/// vem no pacote `itext`). Oráculos independentes do conversor: render PDFium (cores em pontos amostrados), extração
/// de texto e varredura dos recursos do PDF (nenhuma imagem raster), tamanho da página lido de volta.
/// Segurança: recursos externos (arquivo local, rede) e entidades/DTD externos NUNCA são lidos — cada recusa tem o
/// controle positivo que prova que o recurso existia e seria lido pelo iText com a configuração padrão.
public partial class SvgToPdfTests : IDisposable
{
    private readonly PdfEditor _editor = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-svg-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private const string Ns = "xmlns='http://www.w3.org/2000/svg' xmlns:xlink='http://www.w3.org/1999/xlink'";
    // PNG 8x8 vermelho opaco (fixture sintética).
    private static readonly byte[] PngVermelho = TestPng.Rgb(8, 8, (_, _) => (255, 0, 0));

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    private string Uri(string arquivo) => new System.Uri(Path.Combine(_dir, arquivo)).AbsoluteUri;

    private static (float W, float H) Tamanho(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        Assert.Equal(1, doc.GetNumberOfPages());
        var r = doc.GetPage(1).GetPageSize();
        return (r.GetWidth(), r.GetHeight());
    }

    private static string Texto(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return PdfTextExtractor.GetTextFromPage(doc.GetPage(1));
    }

    /// Conta imagens raster (/Subtype /Image) em TODO o PDF — inclusive dentro de Form XObjects aninhados.
    private static int Imagens(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        int n = 0;
        for (int i = 1; i < doc.GetNumberOfPdfObjects(); i++)
            if (doc.GetPdfObject(i) is PdfStream s && PdfName.Image.Equals(s.GetAsName(PdfName.Subtype))) n++;
        return n;
    }

    /// Cor (R,G,B) no ponto (x,y) em pt a partir do canto SUPERIOR esquerdo (escala 2 = 144 dpi).
    private static (int R, int G, int B) Cor(byte[] pdf, double xPt, double yPt)
    {
        using var r = new PdfDocumentRenderer(pdf);
        var p = r.RenderPage(0, 2.0);
        int x = (int)(xPt * 2), y = (int)(yPt * 2);
        int i = (y * p.WidthPx + x) * 4;
        return (p.Bgra[i + 2], p.Bgra[i + 1], p.Bgra[i]);
    }

    private static void AssertCor((int R, int G, int B) esperada, (int R, int G, int B) real)
    {
        Assert.InRange(real.R, esperada.R - 30, esperada.R + 30);
        Assert.InRange(real.G, esperada.G - 30, esperada.G + 30);
        Assert.InRange(real.B, esperada.B - 30, esperada.B + 30);
    }

    // ---- Vetor: formas + texto -------------------------------------------------------------------------

    private const string Desenho =
        "<svg " + Ns + " width='200' height='100'>" +
        "<rect x='0' y='0' width='100' height='100' fill='#ff0000'/>" +
        "<rect x='100' y='0' width='100' height='100' fill='#0000ff'/>" +
        "<circle cx='150' cy='80' r='10' fill='#00ff00'/>" +
        "<text x='5' y='20' font-family='Arial' font-size='14' fill='#000000'>Ação é Ç</text>" +
        "</svg>";

    [Fact]
    public void TextoEFormas_PdfVetorial_TextoExtraivel_SemImagemRaster()
    {
        var pdf = _editor.SvgToPdf(Utf8(Desenho));

        Assert.Equal((150f, 75f), Tamanho(pdf));               // 200x100 px * 0,75
        Assert.Contains("Ação é Ç", Texto(pdf));              // acentos pt-BR extraíveis
        Assert.Equal(0, Imagens(pdf));                         // vetorial: nenhuma imagem raster
    }

    [Fact]
    public void TextoEFormas_RenderBateComOSvg()
    {
        var pdf = _editor.SvgToPdf(Utf8(Desenho));

        AssertCor((255, 0, 0), Cor(pdf, 37.5, 60));     // metade esquerda, longe do texto
        AssertCor((0, 0, 255), Cor(pdf, 90, 20));       // metade direita
        AssertCor((0, 255, 0), Cor(pdf, 112.5, 60));    // centro do círculo (150,80 px)
    }

    [Fact] // a fonte do texto é uma das 14 fontes-base (nunca uma fonte do sistema lida do disco)
    public void Texto_UsaFonteBaseDoPdf()
    {
        var pdf = _editor.SvgToPdf(Utf8(Desenho));
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var fontes = new List<string>();
        for (int i = 1; i < doc.GetNumberOfPdfObjects(); i++)
            if (doc.GetPdfObject(i) is PdfDictionary d && PdfName.Font.Equals(d.GetAsName(PdfName.Type)))
                fontes.Add(d.GetAsName(PdfName.BaseFont)!.GetValue());
        Assert.NotEmpty(fontes);
        Assert.All(fontes, f => Assert.True(iText.IO.Font.Constants.StandardFonts.IsStandardFont(f), f));
    }

    [Fact] // SVG declarado em ISO-8859-1 com bytes Latin-1 — os acentos continuam certos
    public void DeclaracaoLatin1_AcentosCorretos()
    {
        var svg = "<?xml version='1.0' encoding='ISO-8859-1'?><svg " + Ns + " width='200' height='100'>" +
                  "<text x='5' y='20'>Ação</text></svg>";
        var pdf = _editor.SvgToPdf(Encoding.Latin1.GetBytes(svg));
        Assert.Contains("Ação", Texto(pdf));
    }

    [Fact]
    public void Utf8ComBom_Converte()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Utf8("<svg " + Ns + " width='20' height='10'><text y='9'>Ação</text></svg>")).ToArray();
        Assert.Contains("Ação", Texto(_editor.SvgToPdf(bytes)));
    }

    // ---- Tamanho da página -------------------------------------------------------------------------------

    [Theory]
    [InlineData("width='200' height='100'", 150, 75)]                               // px (96 dpi) -> pt
    [InlineData("width='200px' height='100px'", 150, 75)]
    [InlineData("width='72pt' height='1in'", 72, 72)]
    [InlineData("width='210mm' height='297mm'", 595.28, 841.89)]
    [InlineData("width='10cm' height='5cm'", 283.46, 141.73)]
    [InlineData("width='10em' height='5em'", 120, 60)]                              // em = 16 px = 12 pt
    [InlineData("viewBox='0 0 400 300'", 300, 225)]                                 // só viewBox -> viewBox em px
    [InlineData("width='100%' height='100%' viewBox='0 0 400 300'", 300, 225)]      // percentual = ausente
    [InlineData("width='400' viewBox='0 0 200 100'", 300, 150)]                     // altura pela proporção
    [InlineData("height='100' viewBox='0 0 200 100'", 150, 75)]                     // largura pela proporção
    [InlineData("width='200' height='100' viewBox='0 0 20 10'", 150, 75)]           // width/height mandam
    [InlineData("", 595, 842)]                                                      // nada -> A4 retrato
    [InlineData("width='100%' height='100%'", 595, 842)]
    public void TamanhoDaPagina(string atributos, double w, double h)
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} {atributos}><rect width='10' height='10'/></svg>"));
        var (pw, ph) = Tamanho(pdf);
        Assert.Equal(w, pw, 0.1);
        Assert.Equal(h, ph, 0.1);
    }

    [Fact] // viewBox menor que width/height: o conteúdo é ESCALADO para a página inteira (não recortado num canto)
    public void ViewBox_ConteudoEscaladoParaAPagina()
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} width='200' height='100' viewBox='0 0 20 10'>" +
            "<rect width='10' height='10' fill='#ff0000'/><rect x='10' width='10' height='10' fill='#0000ff'/></svg>"));
        AssertCor((255, 0, 0), Cor(pdf, 10, 65));
        AssertCor((0, 0, 255), Cor(pdf, 140, 10));
    }

    [Fact] // só viewBox: a página é o viewBox e o conteúdo ocupa a página toda (também o canto inferior direito)
    public void SoViewBox_ConteudoOcupaAPagina()
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} viewBox='0 0 400 300'>" +
            "<rect width='400' height='300' fill='#0000ff'/></svg>"));
        AssertCor((0, 0, 255), Cor(pdf, 5, 5));
        AssertCor((0, 0, 255), Cor(pdf, 295, 220));
    }

    [Fact] // só width + viewBox: altura pela proporção e o desenho preenche a página (sem faixa vazia)
    public void SoLargura_ConteudoPreencheAPagina()
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} width='400' viewBox='0 0 200 100'>" +
            "<rect width='200' height='100' fill='#00ff00'/></svg>"));
        AssertCor((0, 255, 0), Cor(pdf, 3, 3));
        AssertCor((0, 255, 0), Cor(pdf, 296, 146));
    }

    [Theory]
    [InlineData("width='10000000' height='100'")]       // 7.500.000 pt
    [InlineData("width='100' height='20000'")]          // 15.000 pt > 14.400
    [InlineData("viewBox='0 0 1e9 10'")]
    public void TamanhoAbsurdo_RecusadoPtBr(string atributos)
    {
        var ex = Assert.Throws<PdfEditingException>(() =>
            _editor.SvgToPdf(Utf8($"<svg {Ns} {atributos}><rect width='10' height='10'/></svg>")));
        Assert.Contains("grande demais", ex.Message);
        Assert.Contains("200 polegadas", ex.Message);
    }

    [Theory]
    [InlineData("width='0' height='100'")]
    [InlineData("width='0.5' height='0.5'")]
    public void TamanhoNuloOuMinusculo_RecusadoPtBr(string atributos)
    {
        var ex = Assert.Throws<PdfEditingException>(() =>
            _editor.SvgToPdf(Utf8($"<svg {Ns} {atributos}><rect width='10' height='10'/></svg>")));
        Assert.Contains("SVG", ex.Message);
        Assert.Contains("pequen", ex.Message);
    }

    [Fact] // limite exato: 14.400 pt (19.200 px) ainda passa
    public void TamanhoNoLimite_Aceito()
    {
        var (w, h) = Tamanho(_editor.SvgToPdf(Utf8($"<svg {Ns} width='19200' height='100'><rect width='10' height='10'/></svg>")));
        Assert.Equal(14400, w, 0.1);
        Assert.Equal(75, h, 0.1);
    }

    // ---- SVG inválido ----------------------------------------------------------------------------------

    private const string MensagemInvalido = "Não foi possível converter o SVG: o arquivo está corrompido ou não é um SVG válido.";

    [Theory]
    [InlineData("isto não é svg <<<")]
    [InlineData("")]
    [InlineData("<html><body>x</body></html>")]
    [InlineData("<foo><bar/></foo>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='-50' height='100'><rect width='1' height='1'/></svg>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 -5 x'><rect width='1' height='1'/></svg>")]
    public void SvgInvalido_PdfEditingExceptionPtBr(string svg)
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.SvgToPdf(Utf8(svg)));
        Assert.Equal(MensagemInvalido, ex.Message);
    }

    [Fact]
    public void BytesAleatorios_PdfEditingExceptionPtBr()
    {
        var lixo = new byte[512];
        new Random(42).NextBytes(lixo);
        var ex = Assert.Throws<PdfEditingException>(() => _editor.SvgToPdf(lixo));
        Assert.Equal(MensagemInvalido, ex.Message);
    }

    [Fact]
    public void Nulo_ArgumentNullException() => Assert.Throws<ArgumentNullException>(() => _editor.SvgToPdf(null!));

    // ---- Segurança: recursos externos ------------------------------------------------------------------

    /// Mesma SVG convertida pelo iText com a configuração PADRÃO (controle positivo: prova que a referência é
    /// válida e SERIA lida). Só nos testes — o produto nunca usa o padrão.
    private static byte[] ConverterComPadraoDoIText(string svg)
    {
        using var ms = new MemoryStream();
        iText.Svg.Converter.SvgConverter.CreatePdf(new MemoryStream(Utf8(svg)), ms);
        return ms.ToArray();
    }

    private string SvgComImagem(string href) =>
        $"<svg {Ns} width='100' height='100'><image x='0' y='0' width='100' height='100' xlink:href='{href}'/></svg>";

    [Fact]
    public void ImagemDeArquivoLocal_NaoELida()
    {
        File.WriteAllBytes(Path.Combine(_dir, "foto.png"), PngVermelho);
        var svg = SvgComImagem(Uri("foto.png"));

        Assert.Equal(1, Imagens(ConverterComPadraoDoIText(svg)));   // controle positivo: o padrão do iText LÊ o arquivo
        var pdf = _editor.SvgToPdf(Utf8(svg));
        Assert.Equal(0, Imagens(pdf));
        AssertCor((255, 255, 255), Cor(pdf, 50, 50));
    }

    [Fact] // caminho relativo: resolvido contra a pasta atual do processo pelo iText — também recusado
    public void ImagemComCaminhoRelativo_NaoELida()
    {
        string nome = $"mpdf-svg-rel-{Guid.NewGuid():N}.png";
        string cheio = Path.Combine(Environment.CurrentDirectory, nome);
        File.WriteAllBytes(cheio, PngVermelho);
        try
        {
            var svg = SvgComImagem(nome);
            Assert.Equal(1, Imagens(ConverterComPadraoDoIText(svg)));
            Assert.Equal(0, Imagens(_editor.SvgToPdf(Utf8(svg))));
        }
        finally { File.Delete(cheio); }
    }

    [Fact] // data: URI embutida no próprio SVG continua funcionando (o único tipo de recurso aceito)
    public void ImagemDataUri_Embutida()
    {
        var pdf = _editor.SvgToPdf(Utf8(SvgComImagem("data:image/png;base64," + Convert.ToBase64String(PngVermelho))));
        Assert.Equal(1, Imagens(pdf));
        AssertCor((255, 0, 0), Cor(pdf, 37.5, 37.5));
    }

    /// O servidor falso é descartado logo depois de criado — sob carga (suíte completa) o laço de aceite podia começar
    /// DEPOIS do `Stop()` e lançar "Not listening" no `Dispose` (flaky do `Rede_NenhumaConexao`). Nenhuma ordem pode lançar.
    [Fact]
    public void ServidorQueConta_DescartadoAntesDoLacoComecar_NaoLanca()
    {
        for (int i = 0; i < 300; i++)
        {
            var srv = new ServidorQueConta();
            srv.Dispose();
        }
    }

    /// Servidor HTTP falso em 127.0.0.1: aceita, lê o pedido e fecha sem responder (cada leitura do cliente falha na
    /// hora em vez de esperar o tempo-limite). Conta as conexões — 0 é a prova de "nenhum acesso à rede".
    private sealed class ServidorQueConta : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _parar = new();
        private readonly Task _laco;
        private int _conexoes;
        public string Base { get; }
        public int Conexoes { get { Thread.Sleep(300); return Volatile.Read(ref _conexoes); } }

        public ServidorQueConta()
        {
            _l.Start();
            Base = $"http://127.0.0.1:{((IPEndPoint)_l.LocalEndpoint).Port}";
            // O 1º aceite é pedido AQUI, antes do construtor voltar (não num Task.Run que pode começar depois do Stop);
            // InvalidOperationException ("Not listening") fica coberta mesmo assim.
            _laco = Laco();
        }

        private async Task Laco()
        {
            try
            {
                while (true)
                {
                    using var c = await _l.AcceptTcpClientAsync(_parar.Token);
                    Interlocked.Increment(ref _conexoes);
                    c.ReceiveTimeout = 500;
                    await Task.Run(() => { try { _ = c.GetStream().Read(new byte[512]); } catch { } });
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public void Dispose() { _parar.Cancel(); _l.Stop(); _laco.Wait(TimeSpan.FromSeconds(5)); }
    }

    /// Matriz de portas de rede: cada linha é uma grafia/porta por onde o SVG pode pedir uma URL. `padraoBaixa` =
    /// medido que o iText com a configuração padrão CONECTA (controle positivo por linha); as linhas `false` são
    /// grafias que o iText 9.7 hoje não baixa — cobertas mesmo assim (folga a favor da recusa), sem controle positivo.
    [Theory]
    [InlineData("imagem", true)]
    [InlineData("font-face", true)]
    [InlineData("xml-stylesheet", true)]
    [InlineData("link", true)]
    [InlineData("import-url", true)]
    [InlineData("import-aspas", true)]
    [InlineData("import-comentario-antes", true)]
    [InlineData("import-entidade-xml", true)]
    [InlineData("import-entidade-xml-meio", true)]
    [InlineData("import-cdata", true)]
    [InlineData("import-em-defs", true)]
    [InlineData("import-svg-interno", true)]
    [InlineData("import-style-xhtml", true)]
    [InlineData("import-em-media", true)]
    [InlineData("import-texto-mais-cdata", false)]
    [InlineData("import-dois", true)]
    [InlineData("import-maiusculo", false)]
    [InlineData("import-comentario-meio", false)]
    [InlineData("import-escape-css", false)]
    [InlineData("import-STYLE-maiusculo", false)]
    [InlineData("use-externo", false)]
    [InlineData("fill-url-externo", false)]
    [InlineData("import-maiusculo-misto", false)]
    [InlineData("import-escape-0000069", false)]
    [InlineData("import-escape-arroba", false)]
    [InlineData("import-comentarios-ao-redor", false)]
    [InlineData("import-comentario-colado", false)]
    [InlineData("import-entidade-hex", true)]
    [InlineData("import-entidade-nome", true)]
    [InlineData("import-varios-style", true)]
    [InlineData("import-em-supports", false)]
    [InlineData("import-url-sem-aspas", true)]
    [InlineData("import-string-com-midia", false)]
    [InlineData("import-charset-com-comentario-em-string", true)]
    [InlineData("import-nbsp", true)]
    [InlineData("import-quebra-de-linha", true)]
    [InlineData("import-dois-pontos", false)]
    [InlineData("import-depois-de-comentario-html", true)]
    [InlineData("import-cdata-com-comentario-html", true)]
    [InlineData("font-face-em-media", true)]
    [InlineData("filter-url-externo", false)]
    [InlineData("mask-url-externo", false)]
    [InlineData("marker-url-externo", false)]
    [InlineData("style-attr-url-externo", false)]
    public void Rede_NenhumaConexao(string porta, bool padraoBaixa)
    {
        using var srv = new ServidorQueConta();
        string u = srv.Base;
        string St(string css) => $"<svg {Ns} width='100' height='100'><style>{css}</style><rect width='10' height='10'/>" +
                                 "<text x='5' y='90'>oi</text></svg>";
        string svg = porta switch
        {
            "imagem" => $"<svg {Ns} width='100' height='100'><image width='50' height='50' xlink:href='{u}/a.png'/><text x='5' y='90'>oi</text></svg>",
            "font-face" => $"<svg {Ns} width='100' height='100'><style>@font-face {{ font-family: R; src: url('{u}/f.ttf'); }}</style><text x='5' y='90' font-family='R'>oi</text></svg>",
            "xml-stylesheet" => $"<?xml-stylesheet href='{u}/x.css' type='text/css'?><svg {Ns} width='100' height='100'><text x='5' y='90'>oi</text></svg>",
            "link" => $"<svg {Ns} width='100' height='100'><link xmlns='http://www.w3.org/1999/xhtml' rel='stylesheet' href='{u}/l.css'/><text x='5' y='90'>oi</text></svg>",
            "import-url" => St($"@import url('{u}/1.css');"),
            "import-aspas" => St($"@import \"{u}/2.css\";"),
            "import-comentario-antes" => St($"/*x*/@import url('{u}/3.css');"),
            "import-entidade-xml" => St($"&#64;import url('{u}/4.css');"),
            "import-entidade-xml-meio" => St($"@&#105;mport url('{u}/5.css');"),
            "import-cdata" => St($"<![CDATA[@import url('{u}/6.css');]]>"),
            "import-em-defs" => $"<svg {Ns} width='100' height='100'><defs><style>@import url('{u}/7.css');</style></defs><text x='5' y='90'>oi</text></svg>",
            "import-svg-interno" => $"<svg {Ns} width='100' height='100'><svg><style>@import url('{u}/8.css');</style></svg><text x='5' y='90'>oi</text></svg>",
            "import-style-xhtml" => $"<svg {Ns} width='100' height='100'><style xmlns='http://www.w3.org/1999/xhtml'>@import url('{u}/9.css');</style><text x='5' y='90'>oi</text></svg>",
            "import-em-media" => St($"@media all {{ @import url('{u}/10.css'); }}"),
            "import-texto-mais-cdata" => St($"@imp<![CDATA[ort url('{u}/11.css');]]>"),
            "import-dois" => St($"@import url('{u}/12.css'); @import url('{u}/13.css'); rect{{fill:red}}"),
            "import-maiusculo" => St($"@IMPORT url('{u}/14.css');"),
            "import-comentario-meio" => St($"@im/**/port url('{u}/15.css');"),
            "import-escape-css" => St($"@\\69mport url('{u}/16.css');"),
            "import-STYLE-maiusculo" => $"<svg {Ns} width='100' height='100'><STYLE>@import url('{u}/17.css');</STYLE><text x='5' y='90'>oi</text></svg>",
            "use-externo" => $"<svg {Ns} width='100' height='100'><use xlink:href='{u}/o.svg#a'/><text x='5' y='90'>oi</text></svg>",
            "fill-url-externo" => $"<svg {Ns} width='100' height='100'><rect width='10' height='10' fill='url({u}/p.svg#g)'/><text x='5' y='90'>oi</text></svg>",
            "import-maiusculo-misto" => St($"@ImPoRt url('{u}/20.css');"),
            "import-escape-0000069" => St($"@\\000069 mport url('{u}/21.css');"),
            "import-escape-arroba" => St($"\\@import url('{u}/22.css');"),
            "import-comentarios-ao-redor" => St($"/*a*/ @import url('{u}/23.css') /*c*/; /*d*/"),
            "import-comentario-colado" => St($"/*a*/@import/*b*/ url('{u}/24.css')/*c*/;"),
            "import-entidade-hex" => St($"&#x40;import url('{u}/25.css');"),
            "import-entidade-nome" => St($"@imp&#x6F;rt url('{u}/26.css');"),
            "import-varios-style" => $"<svg {Ns} width='100' height='100'><style>rect{{fill:red}}</style><style>@import url('{u}/27.css');</style><text x='5' y='90'>oi</text></svg>",
            "import-em-supports" => St($"@supports (display:grid) {{ @import url('{u}/28.css'); }}"),
            "import-url-sem-aspas" => St($"@import url({u}/29.css);"),
            "import-string-com-midia" => St($"@import '{u}/30.css' screen;"),
            "import-charset-com-comentario-em-string" => St($"@charset \"/*\"; @import url('{u}/31.css'); @charset \"*/\";"),
            "import-nbsp" => St($"@\u00A0import url('{u}/32.css');"),
            "import-quebra-de-linha" => St($"@\nimport url('{u}/33.css');"),
            "import-dois-pontos" => St($"@import:url('{u}/34.css');"),
            "import-depois-de-comentario-html" => St($"&lt;!-- @import url('{u}/35.css'); --&gt;"),
            "import-cdata-com-comentario-html" => St($"<![CDATA[<!-- @import url('{u}/36.css'); -->]]>"),
            "font-face-em-media" => $"<svg {Ns} width='100' height='100'><style>@media all {{ @font-face {{ font-family: R; src: url('{u}/f2.ttf'); }} }}</style><text x='5' y='90' font-family='R'>oi</text></svg>",
            "filter-url-externo" => $"<svg {Ns} width='100' height='100'><rect width='10' height='10' filter='url({u}/f.svg#f)'/><text x='5' y='90'>oi</text></svg>",
            "mask-url-externo" => $"<svg {Ns} width='100' height='100'><rect width='10' height='10' mask='url({u}/m.svg#m)' clip-path='url({u}/c.svg#c)'/><text x='5' y='90'>oi</text></svg>",
            "marker-url-externo" => $"<svg {Ns} width='100' height='100'><path d='M0 0 L10 10' marker-end='url({u}/k.svg#k)' stroke='black'/><text x='5' y='90'>oi</text></svg>",
            "style-attr-url-externo" => $"<svg {Ns} width='100' height='100'><rect width='10' height='10' style='fill:url({u}/s.svg#g); filter:url({u}/s2.svg#f)'/><text x='5' y='90'>oi</text></svg>",
            _ => throw new ArgumentOutOfRangeException(nameof(porta)),
        };

        var pdf = _editor.SvgToPdf(Utf8(svg));

        Assert.Equal(0, srv.Conexoes);
        Assert.Contains("oi", Texto(pdf));           // o resto do desenho continua lá
        if (padraoBaixa)
        {
            try { ConverterComPadraoDoIText(svg); } catch { /* a falha da leitura não importa aqui */ }
            Assert.True(srv.Conexoes > 0, "controle positivo: o iText padrão deveria conectar");
        }
    }

    [Fact] // @import de arquivo local: o CSS do disco não é aplicado (controle: o padrão do iText o aplica)
    public void ImportDeArquivoLocal_NaoELido()
    {
        File.WriteAllText(Path.Combine(_dir, "verde.css"), "rect { fill: #00ff00; }");
        var svg = $"<svg {Ns} width='100' height='100'><style>@import url('{Uri("verde.css")}');</style>" +
                  "<rect width='100' height='100' fill='#0000ff'/></svg>";

        AssertCor((0, 255, 0), Cor(ConverterComPadraoDoIText(svg), 50, 50));
        AssertCor((0, 0, 255), Cor(_editor.SvgToPdf(Utf8(svg)), 50, 50));
    }

    [Fact] // o resto do CSS de <style> (classe com maiúscula — seletor diferencia) continua aplicado após tirar o @import
    public void ImportRemovido_RestoDoCssContinua()
    {
        var svg = $"<svg {Ns} width='100' height='100'><style>/* c */ @import url('file:///nada.css'); .Ab {{ fill: #00ff00; }}</style>" +
                  "<rect class='Ab' width='100' height='100' fill='#0000ff'/></svg>";
        AssertCor((0, 255, 0), Cor(_editor.SvgToPdf(Utf8(svg)), 50, 50));
    }

    [Fact] // SVG comum (exportado por editor): <style> com CDATA e classe é aplicado
    public void StyleSemImport_Aplicado()
    {
        var svg = $"<svg {Ns} width='100' height='100'><style><![CDATA[.st0{{fill:#FF0000;}}]]></style>" +
                  "<rect class='st0' width='100' height='100'/></svg>";
        AssertCor((255, 0, 0), Cor(_editor.SvgToPdf(Utf8(svg)), 50, 50));
    }

    [Fact] // <use> apontando para outro arquivo SVG local: nada é desenhado
    public void UseDeArquivoExterno_NaoELido()
    {
        File.WriteAllText(Path.Combine(_dir, "outro.svg"),
            $"<svg {Ns}><rect id='a' width='100' height='100' fill='#ff0000'/></svg>");
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} width='100' height='100'><use xlink:href='{Uri("outro.svg")}#a'/></svg>"));
        AssertCor((255, 255, 255), Cor(pdf, 50, 50));
    }

    // ---- Segurança: XXE / DTD ----------------------------------------------------------------------------

    private const string Segredo = "SEGREDO_XXE_4242";

    [Fact]
    public void EntidadeExterna_ConteudoDoArquivoNaoEmbutido()
    {
        string arquivo = Path.Combine(_dir, "segredo.txt");
        File.WriteAllText(arquivo, Segredo);
        Assert.Contains(Segredo, File.ReadAllText(arquivo)); // controle: o arquivo existe e é legível
        var svg = $"<?xml version='1.0'?><!DOCTYPE svg [<!ENTITY xxe SYSTEM '{Uri("segredo.txt")}'>]>" +
                  $"<svg {Ns} width='300' height='100'><text x='5' y='50'>A&xxe;B</text></svg>";

        var pdf = TentarConverter(svg);

        if (pdf is not null)
        {
            Assert.DoesNotContain(Segredo, Texto(pdf));
            Assert.DoesNotContain(Segredo, Encoding.Latin1.GetString(pdf));
        }
    }

    [Fact]
    public void DtdExterno_NaoELido()
    {
        File.WriteAllText(Path.Combine(_dir, "ext.dtd"), $"<!ENTITY foo '{Segredo}'>");
        var svg = $"<?xml version='1.0'?><!DOCTYPE svg SYSTEM '{Uri("ext.dtd")}'>" +
                  $"<svg {Ns} width='300' height='100'><text x='5' y='50'>A&foo;B</text></svg>";

        var pdf = TentarConverter(svg);

        if (pdf is not null)
        {
            Assert.DoesNotContain(Segredo, Texto(pdf));
            Assert.DoesNotContain(Segredo, Encoding.Latin1.GetString(pdf));
        }
    }

    [Fact] // "billion laughs": entidades internas encadeadas não são expandidas -> termina rápido, sem estourar memória
    public void BillionLaughs_TerminaRapido()
    {
        var sb = new StringBuilder("<?xml version='1.0'?><!DOCTYPE svg [<!ENTITY l0 'lol'>");
        for (int i = 1; i <= 9; i++)
            sb.Append($"<!ENTITY l{i} '{string.Concat(Enumerable.Repeat($"&l{i - 1};", 10))}'>");
        sb.Append($"]><svg {Ns} width='100' height='100'><text x='5' y='50'>&l9;</text></svg>");

        var sw = Stopwatch.StartNew();
        var pdf = TentarConverter(sb.ToString());
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"levou {sw.Elapsed}");
        if (pdf is not null) Assert.True(Texto(pdf).Length < 10_000);
    }

    /// Recusar o SVG inteiro também é aceitável para DTD/entidades (o que NUNCA pode é embutir o conteúdo
    /// externo) — mas recusa tem que ser a mensagem pt-BR, nunca exceção crua.
    private byte[]? TentarConverter(string svg)
    {
        try { return _editor.SvgToPdf(Utf8(svg)); }
        catch (PdfEditingException ex) { Assert.Equal(MensagemInvalido, ex.Message); return null; }
    }
}
