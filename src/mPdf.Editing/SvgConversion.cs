using System.Globalization;
using System.IO.Compression;
using System.Text;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.StyledXmlParser.Jsoup.Nodes;
using iText.StyledXmlParser.Node;
using iText.StyledXmlParser.Resolver.Font;
using iText.Svg.Converter;
using iText.Svg.Processors.Impl;
using iText.Svg.Renderers;

namespace mPdf.Editing;

/// Abrir imagens, Task 2 (plano 2026-10-17): SVG -> PDF VETORIAL pelo módulo SVG do iText (`itext.svg.dll`, que já
/// vem no pacote `itext` 9.7.0 — mesma licença AGPL, mesmo DLL já publicado pelo instalador; nenhum pacote novo).
///
/// Caminho: Parse (Jsoup XML) -> se algum `<style>` tem `@import`, o SVG é reescrito sem as regras e conferido de novo
/// (fail-closed) -> Process (tamanho da página calculado aqui) -> desenho POR STREAM num Form XObject posto na página.
///
/// Decisões (relatório abrir-task-2-report.md):
/// - Tamanho da página calculado AQUI, não pelo padrão do iText (que, sem altura, usa 150 px em vez da proporção do
///   viewBox, e sem nada usa 300x150 px): width+height absolutos -> eles; um deles + viewBox -> o outro pela proporção;
///   só viewBox -> viewBox em px (0,75 pt/px); nada (ou %) -> A4 retrato. Fora de 1..14.400 pt (limite de página do
///   PDF, 200 pol.) -> recusa pt-BR ANTES de desenhar; negativo -> SVG inválido.
/// - Recursos externos: NENHUM é lido. Duas portas, medidas por sonda (servidor local que conta conexões):
///   (1) imagens, `@font-face`, `<?xml-stylesheet?>`, `<link>` passam pelo retriever -> `SemRecursosExternos`
///       devolve null para toda URL (o iText segue sem o recurso); `data:` não passa por ele e continua funcionando;
///   (2) `@import` dentro de `<style>` NÃO passa pelo retriever (o parser de CSS do iText 9.7 cria um resolvedor
///       padrão próprio e baixa a URL — inclusive file://) -> `TemImport`/`SemImports` tiram as regras ANTES do
///       Process (as árvores do iText são somente-leitura: a reescrita é no XML). `<use>`/`fill:url()` externos
///       não são lidos pelo iText (medido).
///   (3) o desenho é feito pelo overload POR STREAM de `ConvertToXObject`: o overload por renderer cria um
///       resolvedor padrão e baixaria as imagens mesmo com o retriever configurado (medido).
///   Decidido "só data:" (nem a pasta do próprio SVG): o motor recebe bytes, sem caminho, e um SVG vindo de e-mail
///   não pode puxar arquivos do disco nem fazer o computador acessar a rede.
/// - XML: o parser do iText (Jsoup em modo XML) não processa DTD nem expande entidades (nem externas, nem internas)
///   — fixado por testes (XXE, DTD externo, billion laughs) para pegar mudança numa atualização do iText.
/// - Fontes: só as 14 fontes-base do PDF (sem fontes do sistema — o resultado não depende da máquina e nada é lido
///   de C:\Windows\Fonts); acentos pt-BR saem pelo WinAnsi. Caracteres fora do WinAnsi (CJK etc.) não aparecem.
internal static class SvgConversion
{
    internal const float MinPaginaPt = 1f;
    internal const float MaxPaginaPt = 14400f;
    private const float PtPorPx = 0.75f; // CSS: 96 px por polegada

    internal const string MensagemImport =
        "Não foi possível converter o SVG: ele importa folhas de estilo externas (@import) que não puderam ser removidas.";

    internal const string MensagemInvalido =
        "Não foi possível converter o SVG: o arquivo está corrompido ou não é um SVG válido.";

    // Limites de recursos (revisão I2) — conferidos ANTES de o iText montar a árvore (o empacotamento da árvore e o
    // desenho do iText são recursivos: aninhamento profundo estouraria a pilha, o que não dá para capturar).
    internal const int MaxBytes = 20 * 1024 * 1024;
    internal const int MaxProfundidade = 256;
    internal const int MaxElementos = 200_000;
    internal const long MaxCopiasUse = 100_000;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static byte[] ToPdf(byte[] svg)
    {
        ArgumentNullException.ThrowIfNull(svg);
        try
        {
            if (svg.Length > MaxBytes) throw new PdfEditingException(MensagemTamanho(svg.Length));
            if (svg.Length >= 2 && svg[0] == 0x1F && svg[1] == 0x8B) svg = Descompactar(svg); // .svgz

            string texto = Decodificar(svg);
            VerificarEstrutura(texto);
            byte[] fonte = Encoding.UTF8.GetBytes(texto);
            var arvore = SvgConverter.Parse(new MemoryStream(fonte, writable: false), Propriedades());
            VerificarRaiz(arvore);
            VerificarUses(arvore);
            if (TemImport(arvore))
            {
                // Raro (SVG da web com Google Fonts etc.): reescreve só os <style> afetados e confere de novo NA ÁRVORE
                // QUE O iText VAI USAR — se ainda houver @import, recusa (nunca segue com ele).
                fonte = SemImports(texto);
                arvore = SvgConverter.Parse(new MemoryStream(fonte, writable: false), Propriedades());
                if (TemImport(arvore)) throw new PdfEditingException(MensagemImport);
            }
            var root = SvgConverter.Process(arvore, Propriedades()).GetRootRenderer()
                ?? throw new PdfEditingException(MensagemInvalido);
            var (w, h) = TamanhoDaPagina(root);
            Validar(w, h);

            using var output = new MemoryStream();
            using (var doc = new PdfDocument(new PdfWriter(output)))
            {
                var page = doc.AddNewPage(new PageSize(w, h));
                // Caminho por STREAM de propósito: é o único público que desenha com o retriever das propriedades —
                // o overload por renderer cria um resolvedor padrão e baixaria as imagens (medido: 4 conexões).
                // O viewport = página supre width/height ausentes (o iText só o usa para dimensão que falta).
                var props = Propriedades();
                props.SetCustomViewport(new Rectangle(w, h));
                var desenho = SvgConverter.ConvertToXObject(new MemoryStream(fonte, writable: false), doc, props);
                // Escala uniforme, ancorado no canto superior esquerdo (normalmente 1:1 — o iText chega ao mesmo
                // tamanho; difere só em percentuais, que aqui contam como ausentes).
                var bbox = desenho.GetBBox().ToRectangle();
                float bw = bbox.GetWidth(), bh = bbox.GetHeight();
                float esc = bw > 0 && bh > 0 ? Math.Min(w / bw, h / bh) : 1f;
                new PdfCanvas(page).AddXObjectWithTransformationMatrix(desenho, esc, 0, 0, esc, 0, h - bh * esc);
            }
            byte[] pdf = output.ToArray();
            ConferirConteudo(pdf, TamanhoDeclarado(root), texto);
            return pdf;
        }
        catch (PdfEditingException) { throw; }
        catch (OutOfMemoryException ex)
        {
            throw new PdfEditingException("Não foi possível converter o SVG: o desenho é grande demais para converter.", ex);
        }
        catch (Exception ex)
        {
            // Qualquer outra falha do parser/conversor (SvgProcessingException "No root found", viewBox inválido ->
            // ArgumentException, gzip quebrado -> InvalidDataException, atributos malformados...) é SVG ruim:
            // mensagem pt-BR, causa em InnerException — nunca exceção crua ao usuário.
            throw new PdfEditingException(MensagemInvalido, ex);
        }
    }

    /// Sempre UTF-8: o texto já foi decodificado aqui (`Decodificar`), e o iText recebe os bytes reescritos em UTF-8.
    private static SvgConverterProperties Propriedades()
    {
#pragma warning disable CS0618 // SetResourceRetriever ainda só aceita a interface antiga (StyledXmlParser) no iText 9.7
        return new SvgConverterProperties()
            .SetCharset("UTF-8")
            .SetResourceRetriever(new SemRecursosExternos())
#pragma warning restore CS0618
            .SetFontProvider(new BasicFontProvider(registerStandardPdfFonts: true, registerShippedFonts: false,
                registerSystemFonts: false));
    }

    private static string MensagemTamanho(long bytes) =>
        string.Format(PtBr, "Não foi possível converter o SVG: o arquivo tem {0:N1} MB; o limite é 20 MB.", bytes / (1024.0 * 1024));

    /// .svgz: descompacta com teto (bomba de descompressão para no 1º byte além de 20 MB, sem ler o resto).
    private static byte[] Descompactar(byte[] gz)
    {
        using var entrada = new GZipStream(new MemoryStream(gz, writable: false), CompressionMode.Decompress);
        using var saida = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = entrada.Read(buf, 0, buf.Length)) > 0)
        {
            if (saida.Length + n > MaxBytes)
                throw new PdfEditingException("Não foi possível converter o SVG: o arquivo descompactado passa de 20 MB, o limite.");
            saida.Write(buf, 0, n);
        }
        return saida.ToArray();
    }

    /// O parser do iText não lê a declaração `<?xml ... encoding="..."?>` (sempre UTF-8 — medido: "Ação" em ISO-8859-1
    /// saía "Ao"). Decodificamos aqui e entregamos UTF-8: BOM (UTF-8/UTF-16) -> `encoding` da declaração (as do .NET e as
    /// páginas de código do Windows, como windows-1252, pelo `CodePagesEncodingProvider` — consultado direto, SEM
    /// registrar provedor no processo) -> UTF-8.
    internal static string Decodificar(byte[] svg)
    {
        Encoding enc;
        int pular = 0;
        if (svg.Length >= 3 && svg[0] == 0xEF && svg[1] == 0xBB && svg[2] == 0xBF) { enc = Encoding.UTF8; pular = 3; }
        else if (svg.Length >= 2 && svg[0] == 0xFF && svg[1] == 0xFE) { enc = Encoding.Unicode; pular = 2; }
        else if (svg.Length >= 2 && svg[0] == 0xFE && svg[1] == 0xFF) { enc = Encoding.BigEndianUnicode; pular = 2; }
        else enc = DaDeclaracao(svg) ?? Encoding.UTF8;
        return enc.GetString(svg, pular, svg.Length - pular);
    }

    private static Encoding? DaDeclaracao(byte[] svg)
    {
        var inicio = Encoding.ASCII.GetString(svg, 0, Math.Min(svg.Length, 256));
        var m = System.Text.RegularExpressions.Regex.Match(inicio,
            @"^\s*<\?xml[^>]*?\bencoding\s*=\s*[""']([A-Za-z0-9._:-]+)[""']");
        if (!m.Success) return null;
        string nome = m.Groups[1].Value;
        try { return CodePagesEncodingProvider.Instance.GetEncoding(nome) ?? Encoding.GetEncoding(nome); }
        catch (ArgumentException) { return null; }
    }

    // ---- Raiz e conteúdo (validação 6b: `<svg><rect></svg` abria como A4 em branco) ---------------------------

    /// A 1ª tag do documento (depois de declaração XML, comentários e DOCTYPE) tem de ser `<svg>` (com ou sem prefixo
    /// de namespace). O iText procura um `<svg>` aninhado em qualquer raiz (`<html><svg>` desenhava) — aqui não: um
    /// arquivo cuja raiz é outra coisa não é um SVG.
    internal static void VerificarRaiz(INode documento)
    {
        foreach (var f in documento.ChildNodes())
        {
            if (f is not IElementNode el || f is IDocumentNode) continue;
            string nome = el.Name();
            int dois = nome.LastIndexOf(':');
            if (dois >= 0) nome = nome[(dois + 1)..];
            if (!nome.Equals("svg", StringComparison.OrdinalIgnoreCase)) throw new PdfEditingException(MensagemInvalido);
            return;
        }
        throw new PdfEditingException(MensagemInvalido);
    }

    /// Regra (relatório abrir-6b-fixes-report.md): a página precisa ter DESENHO — traço ou preenchimento, texto ou
    /// imagem (medido no PDF gerado, pelo processador de conteúdo do iText; `<use>`/grupos/Form XObjects aninhados
    /// contam). Página sem desenho só é aceita quando o SVG é XML BEM FORMADO e declara o próprio tamanho (width+height
    /// absolutos ou viewBox): é um desenho vazio legítimo (`<svg width='100' height='100'></svg>` -> página em branco
    /// desse tamanho). Sem tamanho (cairia no A4) ou malformado (o Jsoup "recuperou" algo, como `<svg><rect></svg`)
    /// e sem desenho -> "não é um SVG válido". Malformado COM desenho (ex.: falta o `</svg>` do fim) continua aceito.
    internal static void ConferirConteudo(byte[] pdf, bool tamanhoDeclarado, string texto)
    {
        if (TemDesenho(pdf)) return;
        if (tamanhoDeclarado && BemFormado(texto)) return;
        throw new PdfEditingException(MensagemInvalido);
    }

    private static bool TamanhoDeclarado(ISvgNodeRenderer root) =>
        (Absoluto(root.GetAttribute("width")) && Absoluto(root.GetAttribute("height")))
        || ViewBox(root.GetAttribute("viewBox")) is not null;

    internal static bool TemDesenho(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf, writable: false)));
        var ouvinte = new OuvinteDeDesenho();
        try
        {
            new iText.Kernel.Pdf.Canvas.Parser.PdfCanvasProcessor(ouvinte).ProcessPageContent(doc.GetPage(1));
        }
        catch (Exception ex) when (Achou(ex)) { return true; }
        return false;
    }

    private static bool Achou(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is DesenhoEncontrado) return true;
        return false;
    }

    /// Para no 1º desenho (um SVG grande não é percorrido inteiro).
    private sealed class DesenhoEncontrado : Exception;

    private sealed class OuvinteDeDesenho : iText.Kernel.Pdf.Canvas.Parser.Listener.IEventListener
    {
        public void EventOccurred(iText.Kernel.Pdf.Canvas.Parser.Data.IEventData data,
            iText.Kernel.Pdf.Canvas.Parser.EventType type)
        {
            if (type == iText.Kernel.Pdf.Canvas.Parser.EventType.RENDER_PATH
                && data is iText.Kernel.Pdf.Canvas.Parser.Data.PathRenderInfo p
                && p.GetOperation() == iText.Kernel.Pdf.Canvas.Parser.Data.PathRenderInfo.NO_OP)
                return; // só recorte (`W n`) ou caminho descartado — não desenha
            if (data is iText.Kernel.Pdf.Canvas.Parser.Data.PathRenderInfo q && Degenerado(q.GetPath()))
                return; // `<rect>` sem medidas sai como `0 0 0 0 re f`: todos os pontos no mesmo lugar, nada visível
            throw new DesenhoEncontrado();
        }

        /// Todos os pontos do caminho coincidem (sem extensão nenhuma). Uma linha reta (altura zero, largura não) NÃO
        /// é degenerada: traçada, aparece.
        private static bool Degenerado(iText.Kernel.Geom.Path caminho)
        {
            iText.Kernel.Geom.Point? primeiro = null;
            foreach (var sub in caminho.GetSubpaths())
            {
                var pontos = new List<iText.Kernel.Geom.Point>();
                if (sub.GetStartPoint() is { } ini) pontos.Add(ini);
                foreach (var seg in sub.GetSegments()) pontos.AddRange(seg.GetBasePoints());
                foreach (var pt in pontos)
                {
                    if (primeiro is null) primeiro = pt;
                    else if (pt.GetX() != primeiro.GetX() || pt.GetY() != primeiro.GetY()) return false;
                }
            }
            return true;
        }

        public ICollection<iText.Kernel.Pdf.Canvas.Parser.EventType> GetSupportedEvents() =>
        [
            iText.Kernel.Pdf.Canvas.Parser.EventType.RENDER_PATH,
            iText.Kernel.Pdf.Canvas.Parser.EventType.RENDER_TEXT,
            iText.Kernel.Pdf.Canvas.Parser.EventType.RENDER_IMAGE,
        ];
    }

    /// XML bem formado (leitor estrito do .NET), sem processar DTD nem resolver nada externo. Só é consultado quando a
    /// página saiu sem desenho.
    internal static bool BemFormado(string texto)
    {
        var cfg = new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Ignore,
            XmlResolver = null,
        };
        try
        {
            using var r = System.Xml.XmlReader.Create(new StringReader(texto), cfg);
            while (r.Read()) { }
            return true;
        }
        catch (System.Xml.XmlException) { return false; }
    }

    // ---- Limites de estrutura -----------------------------------------------------------------------------------

    /// Pré-passagem linear e tolerante sobre o texto (o Jsoup aceita XML malformado, então um XmlReader estrito
    /// recusaria SVGs que o iText aceita — ex.: DOCTYPE com entidades do Illustrator). Conta elementos e a profundidade
    /// como o construtor de árvore do Jsoup em modo XML: fechamento só desempilha até uma abertura de MESMO nome;
    /// fechamento solto é ignorado (como no Jsoup) — nunca "baixa" a profundidade. Pula comentários, CDATA,
    /// instruções de processamento, DOCTYPE (com subconjunto interno) e valores de atributo entre aspas.
    /// Erra só para o lado da recusa (ex.: nome que difere só em maiúsculas não desempilha aqui).
    internal static void VerificarEstrutura(string s)
    {
        var pilha = new List<string>();
        int elementos = 0, i = 0, n = s.Length;
        while (i < n)
        {
            int lt = s.IndexOf('<', i);
            if (lt < 0 || lt + 1 >= n) break;
            char c = s[lt + 1];
            if (string.CompareOrdinal(s, lt, "<!--", 0, 4) == 0) { i = Depois(s, "-->", lt + 4); continue; }
            if (string.CompareOrdinal(s, lt, "<![CDATA[", 0, 9) == 0) { i = Depois(s, "]]>", lt + 9); continue; }
            if (c == '?') { i = Depois(s, "?>", lt + 2); continue; }
            if (c == '!') { i = FimDoDoctype(s, lt + 2); continue; }
            if (c == '/')
            {
                int fim = s.IndexOf('>', lt);
                string nome = Nome(s, lt + 2);
                int k = pilha.LastIndexOf(nome);
                if (k >= 0) pilha.RemoveRange(k, pilha.Count - k);
                i = fim < 0 ? n : fim + 1;
                continue;
            }
            if (!(char.IsLetter(c) || c == '_' || c == ':')) { i = lt + 1; continue; }

            string tag = Nome(s, lt + 1);
            int j = lt + 1 + tag.Length;
            char aspas = '\0';
            for (; j < n; j++)
            {
                char d = s[j];
                if (aspas != '\0') { if (d == aspas) aspas = '\0'; }
                else if (d == '"' || d == '\'') aspas = d;
                else if (d == '>') break;
            }
            bool fechada = j < n && s[j - 1] == '/';
            if (++elementos > MaxElementos)
                throw new PdfEditingException(
                    string.Format(PtBr, "Não foi possível converter o SVG: o desenho tem elementos demais (mais de {0:N0}).", MaxElementos));
            // profundidade = elementos no caminho, contando a folha (mesma conta de `VerificarUses`)
            if (pilha.Count + 1 > MaxProfundidade) throw new PdfEditingException(MensagemProfundidade);
            if (!fechada) pilha.Add(tag);
            i = j + 1;
        }
    }

    private static readonly string MensagemProfundidade =
        $"Não foi possível converter o SVG: o desenho tem elementos aninhados demais (mais de {MaxProfundidade} níveis).";

    private static int Depois(string s, string marca, int de)
    {
        int k = s.IndexOf(marca, de, StringComparison.Ordinal);
        return k < 0 ? s.Length : k + marca.Length;
    }

    private static int FimDoDoctype(string s, int de)
    {
        int colchetes = 0;
        char aspas = '\0';
        for (int j = de; j < s.Length; j++)
        {
            char d = s[j];
            if (aspas != '\0') { if (d == aspas) aspas = '\0'; }
            else if (d == '"' || d == '\'') aspas = d;
            else if (d == '[') colchetes++;
            else if (d == ']') colchetes--;
            else if (d == '>' && colchetes <= 0) return j + 1;
        }
        return s.Length;
    }

    private static string Nome(string s, int de)
    {
        int j = de;
        while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] != '>' && s[j] != '/') j++;
        return s[de..j];
    }

    /// `<use>`: cópias criadas e profundidade EFETIVA (aninhamento + saltos de `<use>`), sobre a árvore que o iText vai
    /// desenhar, por busca iterativa com memória (sem recursão: uma cadeia longa não estoura a pilha AQUI). Referência
    /// circular -> recusa. As contagens saturam no teto (sem estouro aritmético numa "use bomb").
    internal static void VerificarUses(INode raiz)
    {
        var porId = new Dictionary<string, IElementNode>(StringComparer.Ordinal);
        var todos = new List<IElementNode>();
        var fila = new Stack<INode>();
        fila.Push(raiz);
        while (fila.Count > 0)
        {
            var no = fila.Pop();
            if (no is IElementNode el and not IDocumentNode) // o nó-documento do Jsoup também é IElementNode
            {
                todos.Add(el);
                if (el.GetAttribute("id") is { Length: > 0 } id) porId.TryAdd(id, el);
            }
            foreach (var f in no.ChildNodes()) fila.Push(f);
        }

        // peso = elementos desenhados a partir do nó (inclui o que <use> copia); prof = níveis efetivos.
        var peso = new Dictionary<INode, long>(ReferenceEqualityComparer.Instance);
        var prof = new Dictionary<INode, int>(ReferenceEqualityComparer.Instance);
        var emCurso = new HashSet<INode>(ReferenceEqualityComparer.Instance);
        var pilha = new Stack<(INode No, bool Saindo)>();
        pilha.Push((raiz, false));
        while (pilha.Count > 0)
        {
            var (no, saindo) = pilha.Pop();
            var filhos = Sucessores(no, porId);
            if (!saindo)
            {
                if (peso.ContainsKey(no)) continue;
                if (!emCurso.Add(no))
                    throw new PdfEditingException("Não foi possível converter o SVG: o desenho tem referências <use> circulares.");
                pilha.Push((no, true));
                foreach (var f in filhos)
                {
                    if (emCurso.Contains(f))
                        throw new PdfEditingException("Não foi possível converter o SVG: o desenho tem referências <use> circulares.");
                    if (!peso.ContainsKey(f)) pilha.Push((f, false));
                }
                continue;
            }
            bool elemento = no is IElementNode and not IDocumentNode;
            long p = elemento ? 1 : 0;
            int d = 0;
            foreach (var f in filhos)
            {
                p = Math.Min(p + peso[f], long.MaxValue / 4);
                d = Math.Max(d, prof[f]);
            }
            int minha = d + (elemento ? 1 : 0);
            if (minha > MaxProfundidade) throw new PdfEditingException(MensagemProfundidade);
            peso[no] = p;
            prof[no] = minha;
            emCurso.Remove(no);
        }
        long copias = peso[raiz] - todos.Count;
        if (copias > MaxCopiasUse)
            throw new PdfEditingException(
                string.Format(PtBr, "Não foi possível converter o SVG: o desenho repete elementos com <use> demais (mais de {0:N0} cópias).", MaxCopiasUse));
    }

    private static List<INode> Sucessores(INode no, Dictionary<string, IElementNode> porId)
    {
        var lista = new List<INode>(no.ChildNodes());
        if (no is IElementNode el && el.Name().Equals("use", StringComparison.OrdinalIgnoreCase))
        {
            string? href = el.GetAttribute("href") ?? el.GetAttribute("xlink:href");
            if (href is not null && href.Trim().StartsWith('#') && porId.TryGetValue(href.Trim()[1..], out var alvo))
                lista.Add(alvo);
        }
        return lista;
    }

    // ---- @import ----------------------------------------------------------------------------------------------

    /// Decisão (revisão C1, código do iText 9.7 descompilado com ilspycmd + sondas):
    /// - Opção (a) — trocar o resolvedor do @import — NÃO existe: `CssParserStateController(baseUrl)` cria
    ///   `new ResourceResolver(baseUrl, new NoDuplicatesResourceRetriever())` (retriever padrão, interno); o
    ///   `SvgStyleResolver` passa `resourceResolver.GetBaseUri()`, que nunca é vazio (o `UriResolver` cai na pasta atual).
    ///   Não há gancho público nem estático.
    /// - Usado: (c) detecção com prova de COMPLETUDE contra o tokenizador real + (b) saneamento pelo PRÓPRIO parser do
    ///   iText. O iText só baixa quando `CssAtRuleFactory.CreateSemicolonAtRule` devolve `CssImportAtRule`: o texto
    ///   entre o `@` e o `;` é guardado CRU pelo `RuleState` (sem tratar comentários nem escapes), passa por `Trim()` e
    ///   o nome vai até o 1º espaço ou `:`; é "import" exato. Logo, todo @import que o iText executa tem no texto do
    ///   nó (o MESMO filho de `<style>` que o `SvgStyleResolver` lê) `@`, brancos (`char.IsWhiteSpace`) e `import`
    ///   — é o que `ParecemImport` procura (sem diferenciar maiúsculas, também no texto sem comentários e com escapes
    ///   decodificados: folga a favor da recusa). `<style>` com acerto é reescrito com `CssStyleSheetParser.Parse(css)`
    ///   SEM URL base -> o controlador nasce sem resolvedor e NÃO PODE baixar nada; o @import é descartado pelo próprio
    ///   iText e a folha re-serializada (`ToString`). Se a re-serialização ainda parecer import -> o `<style>` é
    ///   esvaziado. Depois a árvore reconstruída é conferida de novo (`TemImport`) — se ainda houver, recusa.
    ///   Custo aceito: só nesses SVGs raros, o CSS volta normalizado pelo iText (cores/nomes em minúsculas, blocos que
    ///   ele não entende — ex.: `@supports` — somem); o iText os ignoraria de qualquer forma ao desenhar.
    internal static bool TemImport(INode raiz)
    {
        var fila = new Stack<INode>();
        fila.Push(raiz);
        while (fila.Count > 0)
        {
            var no = fila.Pop();
            if (no is IElementNode el && el.Name().Equals("style", StringComparison.OrdinalIgnoreCase))
            {
                var todo = new StringBuilder();
                foreach (var t in TextosDescendentes(no))
                {
                    if (ParecemImport(t)) return true; // cada filho é uma folha separada para o iText
                    todo.Append(t);
                }
                if (ParecemImport(todo.ToString())) return true;
            }
            foreach (var f in no.ChildNodes()) fila.Push(f);
        }
        return false;
    }

    private static IEnumerable<string> TextosDescendentes(INode no)
    {
        var fila = new Stack<INode>();
        for (int i = no.ChildNodes().Count - 1; i >= 0; i--) fila.Push(no.ChildNodes()[i]);
        while (fila.Count > 0)
        {
            var f = fila.Pop();
            if (f is ITextNode t) yield return t.WholeText();
            else if (f is IDataNode d) yield return d.GetWholeData();
            else for (int i = f.ChildNodes().Count - 1; i >= 0; i--) fila.Push(f.ChildNodes()[i]);
        }
    }

    /// `@`, brancos, `import` — no texto cru e no texto sem comentários e com escapes CSS decodificados.
    internal static bool ParecemImport(string css) => ArrobaImport(css) || ArrobaImport(Normalizar(css));

    private static bool ArrobaImport(string css)
    {
        for (int i = css.IndexOf('@'); i >= 0; i = css.IndexOf('@', i + 1))
        {
            int j = i + 1;
            while (j < css.Length && char.IsWhiteSpace(css[j])) j++;
            if (string.Compare(css, j, "import", 0, 6, StringComparison.OrdinalIgnoreCase) == 0) return true;
        }
        return false;
    }

    /// Reescreve o SVG (Jsoup do próprio iText, modo XML, sem "pretty print"): cada `style` que `ParecemImport` vira um
    /// CDATA com a folha do iText sem os @import (ver acima). Devolve UTF-8.
    private static byte[] SemImports(string texto)
    {
        var doc = iText.StyledXmlParser.Jsoup.Jsoup.Parse(texto, "", iText.StyledXmlParser.Jsoup.Parser.Parser.XmlParser());
        doc.OutputSettings().PrettyPrint(false);
        foreach (var el in doc.GetAllElements())
        {
            if (!el.TagName().Equals("style", StringComparison.OrdinalIgnoreCase)) continue;
            var todo = new StringBuilder();
            TextoDescendente(el, todo);
            if (!ParecemImport(todo.ToString())) continue;
            var limpo = new StringBuilder();
            foreach (var f in el.ChildNodes())
            {
                string? css = f is TextNode t ? t.GetWholeText() : f is DataNode d ? d.GetWholeData() : null;
                if (css is not null)
                    limpo.Append(iText.StyledXmlParser.Css.Parse.CssStyleSheetParser.Parse(css).ToString()).Append('\n');
            }
            string novo = limpo.ToString();
            el.Empty(); // elementos dentro de <style> (inválido) também saem
            if (!ParecemImport(novo) && !novo.Contains("]]>", StringComparison.Ordinal))
                el.AppendChild(new CDataNode(novo));
        }
        return Encoding.UTF8.GetBytes(doc.OuterHtml());
    }

    private static void TextoDescendente(Node no, StringBuilder sb)
    {
        foreach (var f in no.ChildNodes())
            if (f is TextNode t) sb.Append(t.GetWholeText());
            else if (f is DataNode d) sb.Append(d.GetWholeData());
            else TextoDescendente(f, sb);
    }

    /// Sem comentários (`/* */`, o não terminado vai até o fim) e com escapes CSS decodificados (`\69` -> `i`).
    internal static string Normalizar(string css)
    {
        var sb = new StringBuilder(css.Length);
        for (int i = 0; i < css.Length; i++)
        {
            char c = css[i];
            if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                int fim = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (fim < 0) break;
                i = fim + 1;
                continue;
            }
            if (c == '\\' && i + 1 < css.Length)
            {
                int j = i + 1, n = 0;
                while (j < css.Length && n < 6 && Uri.IsHexDigit(css[j])) { j++; n++; }
                if (n > 0)
                {
                    int cp = int.Parse(css.AsSpan(i + 1, n), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    sb.Append(cp is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF) ? char.ConvertFromUtf32(cp) : "\uFFFD");
                    if (j < css.Length && char.IsWhiteSpace(css[j])) j++;
                    i = j - 1;
                }
                else { sb.Append(css[i + 1]); i++; }
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // ---- Tamanho da página --------------------------------------------------------------------------------------

    private static (float W, float H) TamanhoDaPagina(ISvgNodeRenderer root)
    {
        bool wAbs = Absoluto(root.GetAttribute("width")), hAbs = Absoluto(root.GetAttribute("height"));
        float w = 0, h = 0;
        if (wAbs || hAbs)
        {
            // em = 12 pt (16 px, o tamanho de fonte padrão do CSS — o mesmo que o overload antigo, obsoleto, usava:
            // "10em" -> 120 pt, fixado no teste de tamanho). Só o valor do atributo absoluto é usado.
            var dims = iText.Svg.Utils.SvgCssUtils.ExtractWidthAndHeight(root, 12f, new SvgDrawContext(null, null));
            w = dims.GetWidth();
            h = dims.GetHeight();
        }
        if (wAbs && hAbs) return (w, h);

        if (ViewBox(root.GetAttribute("viewBox")) is { } vb)
        {
            if (wAbs) return (w, w * vb.H / vb.W);
            if (hAbs) return (h * vb.W / vb.H, h);
            return (vb.W * PtPorPx, vb.H * PtPorPx);
        }
        return (wAbs ? w : PageSize.A4.GetWidth(), hAbs ? h : PageSize.A4.GetHeight());
    }

    /// Comprimento que não depende de um contêiner (percentual e "auto" contam como ausentes).
    private static bool Absoluto(string? valor) =>
        !string.IsNullOrWhiteSpace(valor) && !valor.TrimEnd().EndsWith('%')
        && !valor.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase);

    private static (float W, float H)? ViewBox(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        var partes = valor.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (partes.Length != 4) return null;
        if (!float.TryParse(partes[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            || !float.TryParse(partes[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            return null;
        return float.IsFinite(w) && float.IsFinite(h) && w > 0 && h > 0 ? (w, h) : null;
    }

    private static void Validar(float w, float h)
    {
        if (w < 0 || h < 0) throw new PdfEditingException(MensagemInvalido); // negativo é erro pela especificação SVG
        if (!float.IsFinite(w) || !float.IsFinite(h) || w > MaxPaginaPt || h > MaxPaginaPt)
            throw new PdfEditingException(
                $"Não foi possível converter o SVG: o desenho é grande demais ({Legivel(w)} x {Legivel(h)} pt). " +
                "O PDF aceita páginas de até 200 polegadas (14.400 pt) de lado.");
        if (w < MinPaginaPt || h < MinPaginaPt)
            throw new PdfEditingException(
                $"Não foi possível converter o SVG: o desenho é pequeno demais ({Legivel(w)} x {Legivel(h)} pt) — " +
                "largura ou altura zero ou quase zero.");
    }

    private static string Pt(float v) => v.ToString("0.###", CultureInfo.InvariantCulture) + "pt";

    private static string Legivel(float v) =>
        float.IsFinite(v) ? v.ToString("N0", PtBr) : "?";

#pragma warning disable CS0618 // interface antiga do StyledXmlParser — é a que o SvgConverterProperties do 9.7 aceita
    /// Recusa TODA leitura de URL (arquivo local, http/https, ftp...): null = "recurso não encontrado" para o iText,
    /// que segue sem a imagem/CSS/fonte. `data:` nunca chega aqui (o iText decodifica inline).
    internal sealed class SemRecursosExternos : iText.StyledXmlParser.Resolver.Resource.IResourceRetriever
    {
        public Stream? GetInputStreamByUrl(Uri url) => null;
        public byte[]? GetByteArrayByUrl(Uri url) => null;
    }
#pragma warning restore CS0618
}
