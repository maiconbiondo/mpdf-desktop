using System.Globalization;
using System.Text;
using iText.Commons.Exceptions;
using iText.IO.Font;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Event;
using iText.Layout;
using iText.Layout.Element;
using iText.Layout.Properties;

namespace mPdf.Editing;

/// Abrir textos, Task 4 (plano 2026-10-17): `DocumentoFormatado` (modelo neutro montado pelo App a partir do RTF) ->
/// PDF pelo iText Layout — parágrafo que flui pelas páginas, quebra de linha, justificação e recuos são exatamente o que
/// o Layout faz bem (no CSV da Task 3 o Layout foi descartado pelo custo POR CÉLULA; aqui são parágrafos, e o tempo
/// medido de 300 páginas está no relatório abrir-task-4-report.md).
///
/// Decisões:
/// - Fontes: nenhuma fonte do sistema (não dá para embutir com segurança/licença qualquer fonte da máquina, e o PDF
///   tem de abrir igual em qualquer lugar). A família do RTF é só uma DICA, mapeada para 3 famílias EMBUTIDAS no
///   assembly — DejaVu Sans (padrão), DejaVu Serif (Times, Georgia, Cambria, Garamond...) e DejaVu Sans Mono (Courier,
///   Consolas...) — cada uma com as 4 variantes REAIS (regular, negrito, itálico/oblíqua, negrito-itálico; mesma origem
///   e licença da Task 3, docs/licencas/LICENCA-DejaVu-Fonts.txt). Negrito/itálico sintéticos do iText foram
///   descartados: o itálico sintético é só uma inclinação e o negrito sintético é contorno engrossado — pior de ler
///   e de copiar. Custo: ~4,4 MB a mais no assembly (as fontes vão como subconjunto no PDF).
/// - Caractere ausente na fonte escolhida: DejaVu Sans do mesmo estilo (a de maior cobertura); ausente nela também:
///   o U+FFFD da fonte (nunca o .notdef). Controles e formatação invisível (Cc/Cf: NUL, ZWSP, hífen opcional) somem;
///   `\t` vira tabulação do Layout; `\n` quebra a linha dentro do parágrafo. Texto em NFC.
/// - Valores absurdos do modelo (NaN, negativos, gigantes) viram o padrão ou o limite — nunca exceção.
/// - Limites: parágrafos e caracteres conferidos ANTES de desenhar; páginas DURANTE a paginação (evento de página
///   nova), para não depender de estimativa.
internal static class DocumentoFormatadoConversion
{
    private const float Entrelinha = 1.2f;
    private const float RecuoDoMarcadorMinimo = 18f;
    private const float TamanhoMinimo = 1f, TamanhoMaximo = 400f;
    private const float PaginaMinima = 72f, PaginaMaxima = 14_400f;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    internal enum Familia { Sans, Serif, Mono }

    /// [familia * 4 + (negrito ? 1 : 0) + (italico ? 2 : 0)]
    private static readonly string[] Arquivos =
    [
        "DejaVuSans.ttf", "DejaVuSans-Bold.ttf", "DejaVuSans-Oblique.ttf", "DejaVuSans-BoldOblique.ttf",
        "DejaVuSerif.ttf", "DejaVuSerif-Bold.ttf", "DejaVuSerif-Italic.ttf", "DejaVuSerif-BoldItalic.ttf",
        "DejaVuSansMono.ttf", "DejaVuSansMono-Bold.ttf", "DejaVuSansMono-Oblique.ttf", "DejaVuSansMono-BoldOblique.ttf",
    ];

    private static readonly Lazy<byte[]>[] Programas =
        Arquivos.Select(a => new Lazy<byte[]>(() => TextoConversion.Recurso(a))).ToArray();

    private static readonly string[] PistasMono =
    [
        "mono", "courier", "consolas", "console", "typewriter", "fixedsys", "terminal", "menlo", "monaco", "inconsolata",
        "source code", "fira code", "cascadia", "ocr a", "ocr-a",
    ];

    private static readonly string[] PistasSerif =
    [
        "times", "georgia", "garamond", "cambria", "palatino", "book antiqua", "bookman", "century", "baskerville",
        "didot", "bodoni", "constantia", "minion", "roman", "caslon", "perpetua", "rockwell", "serif",
    ];

    /// Família embutida para o nome da fonte do documento: mono > serif > sans. "Sans Serif"/"Sans-Serif" é sans.
    internal static Familia ClassificarFamilia(string? nome)
    {
        if (string.IsNullOrWhiteSpace(nome)) return Familia.Sans;
        var n = nome.ToLowerInvariant();
        if (PistasMono.Any(n.Contains)) return Familia.Mono;
        if (n.Contains("sans")) return Familia.Sans;
        if (PistasSerif.Any(n.Contains)) return Familia.Serif;
        return Familia.Sans;
    }

    public static byte[] ParaPdf(DocumentoFormatado documento, int maxPaginas = LimitesDeDocumentoFormatado.MaxPaginas)
    {
        ArgumentNullException.ThrowIfNull(documento);
        var paragrafos = documento.Paragrafos ?? [];
        if (paragrafos.Count > LimitesDeDocumentoFormatado.MaxParagrafos)
            throw Falha($"ele tem parágrafos demais (o limite é {LimitesDeDocumentoFormatado.MaxParagrafos.ToString("N0", PtBr)}).");
        long caracteres = 0;
        foreach (var p in paragrafos)
            foreach (var t in p?.Trechos ?? [])
                caracteres += t?.Texto?.Length ?? 0;
        if (caracteres > LimitesDeDocumentoFormatado.MaxCaracteres)
            throw Falha($"ele tem texto demais (o limite é {LimitesDeDocumentoFormatado.MaxCaracteres.ToString("N0", PtBr)} caracteres).");

        try
        {
            using var output = new MemoryStream();
            var pdf = new PdfDocument(new PdfWriter(output));
            pdf.AddEventHandler(PdfDocumentEvent.START_PAGE, new ContadorDePaginas(maxPaginas));
            var pagina = Normalizar(documento.Pagina ?? PaginaFormatada.A4);
            var tamanho = new PageSize(pagina.LarguraPt, pagina.AlturaPt);
            var doc = new Document(pdf, tamanho);
            doc.SetMargins(pagina.MargemSuperiorPt, pagina.MargemDireitaPt, pagina.MargemInferiorPt, pagina.MargemEsquerdaPt);
            float larguraUtil = pagina.LarguraPt - pagina.MargemEsquerdaPt - pagina.MargemDireitaPt;
            float alturaUtil = pagina.AlturaPt - pagina.MargemSuperiorPt - pagina.MargemInferiorPt;
            var fontes = new Fontes();

            bool algum = false;
            foreach (var p in paragrafos)
            {
                if (p is null) continue;
                if (p.QuebraDePaginaAntes && algum) doc.Add(new AreaBreak(AreaBreakType.NEXT_PAGE));
                doc.Add(Montar(p, fontes, larguraUtil, alturaUtil));
                algum = true;
            }
            if (!algum) pdf.AddNewPage(tamanho);
            doc.Close();
            return output.ToArray();
        }
        catch (PaginasDemaisException) { throw Falha($"ele daria mais de {maxPaginas.ToString("N0", PtBr)} páginas."); }
        catch (OutOfMemoryException ex) { throw Falha("o arquivo é grande demais para converter.", ex); }
        catch (ITextException ex) { throw Falha("erro ao gerar o PDF.", ex); }
        // mesmo cuidado do PdfEditor (revisão F1/E2): o Layout pode falhar com exceções que não são ITextException em
        // casos-limite de geometria — nunca vazam cruas.
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or IndexOutOfRangeException
            or InvalidCastException or ArgumentException and not ArgumentNullException)
        { throw Falha("erro ao gerar o PDF.", ex); }
    }

    private static PdfEditingException Falha(string motivo, Exception? ex = null) =>
        new($"Não foi possível converter o documento: {motivo}", ex);

    private sealed class PaginasDemaisException : Exception;

    private sealed class ContadorDePaginas(int max) : AbstractPdfDocumentEventHandler
    {
        private int _paginas;

        protected override void OnAcceptedEvent(AbstractPdfDocumentEvent evento)
        {
            if (++_paginas > max) throw new PaginasDemaisException();
        }
    }

    // ---- página ------------------------------------------------------------------------------------------------

    private static float Finito(float v, float padrao) => float.IsFinite(v) ? v : padrao;

    private static PaginaFormatada Normalizar(PaginaFormatada p)
    {
        var a4 = PaginaFormatada.A4;
        float w = Math.Clamp(Finito(p.LarguraPt, a4.LarguraPt), PaginaMinima, PaginaMaxima);
        float h = Math.Clamp(Finito(p.AlturaPt, a4.AlturaPt), PaginaMinima, PaginaMaxima);
        // cada margem até 40% da dimensão: sobra sempre >= 20% para o texto
        float M(float v, float dim) => Math.Clamp(Finito(v, a4.MargemEsquerdaPt), 0f, dim * 0.4f);
        return new PaginaFormatada(w, h, M(p.MargemEsquerdaPt, w), M(p.MargemDireitaPt, w), M(p.MargemSuperiorPt, h), M(p.MargemInferiorPt, h));
    }

    // ---- parágrafo ---------------------------------------------------------------------------------------------

    private static Paragraph Montar(ParagrafoFormatado p, Fontes fontes, float larguraUtil, float alturaUtil)
    {
        float Recuo(float v) => Math.Clamp(Finito(v, 0f), 0f, larguraUtil * 0.45f);
        float Espaco(float v) => Math.Clamp(Finito(v, 0f), 0f, alturaUtil * 0.5f);

        float esquerdo = Recuo(p.RecuoEsquerdoPt), direito = Recuo(p.RecuoDireitoPt);
        float primeira = Math.Clamp(Finito(p.RecuoPrimeiraLinhaPt, 0f), -esquerdo, larguraUtil * 0.45f);
        float tamanhoPadrao = Tamanho(p.TamanhoPadraoPt);

        var par = new Paragraph()
            .SetMultipliedLeading(Entrelinha)
            .SetMarginTop(Espaco(p.EspacoAntesPt))
            .SetMarginBottom(Espaco(p.EspacoDepoisPt))
            .SetMarginRight(direito)
            .SetTextAlignment(p.Alinhamento switch
            {
                AlinhamentoDoParagrafo.Centro => TextAlignment.CENTER,
                AlinhamentoDoParagrafo.Direita => TextAlignment.RIGHT,
                AlinhamentoDoParagrafo.Justificado => TextAlignment.JUSTIFIED,
                _ => TextAlignment.LEFT,
            });

        var trechos = (p.Trechos ?? []).Where(t => t is not null).ToList();
        bool temTexto = false;

        if (!string.IsNullOrEmpty(p.Marcador))
        {
            // recuo pendente: o marcador fica à esquerda e todas as linhas do texto começam no mesmo x
            var estilo = trechos.FirstOrDefault() ?? new TrechoFormatado("") { TamanhoPt = tamanhoPadrao };
            string marcador = p.Marcador + " ";
            var segmentos = fontes.Segmentar(marcador, estilo);
            float largura = segmentos.Sum(s => s.Fonte.GetWidth(s.Texto, Tamanho(estilo.TamanhoPt)));
            float pendente = Math.Max(largura, RecuoDoMarcadorMinimo);
            esquerdo = Math.Max(esquerdo, Math.Min(pendente, larguraUtil * 0.45f));
            primeira = -Math.Min(pendente, esquerdo);
            foreach (var s in segmentos) par.Add(Estilizar(new Text(s.Texto).SetFont(s.Fonte), estilo));
            if (largura < pendente) { par.AddTabStops(new TabStop(pendente, TabAlignment.LEFT)); par.Add(new Tab()); }
            temTexto = true;
        }

        par.SetMarginLeft(esquerdo).SetFirstLineIndent(primeira);

        foreach (var t in trechos)
        {
            foreach (var s in fontes.Segmentar(t.Texto ?? "", t))
            {
                if (s.Tab) { par.Add(new Tab()); temTexto = true; continue; }
                par.Add(Estilizar(new Text(s.Texto).SetFont(s.Fonte), t));
                temTexto = true;
            }
        }

        // parágrafo vazio ocupa uma linha, como no editor de origem
        if (!temTexto) par.SetMinHeight(tamanhoPadrao * Entrelinha);
        return par;
    }

    private static float Tamanho(float v) => float.IsFinite(v) && v > 0 ? Math.Clamp(v, TamanhoMinimo, TamanhoMaximo) : 12f;

    private static Text Estilizar(Text texto, TrechoFormatado t)
    {
        float tamanho = Tamanho(t.TamanhoPt);
        uint c = t.CorArgb;
        texto.SetFontSize(tamanho).SetFontColor(new DeviceRgb((int)(c >> 16 & 0xFF), (int)(c >> 8 & 0xFF), (int)(c & 0xFF)));
        // espessura/posição proporcionais ao tamanho (o padrão do iText é fixo em pontos)
        if (t.Sublinhado) texto.SetUnderline(null, 0f, 0.06f, 0f, -0.12f, PdfCanvasConstants.LineCapStyle.BUTT);
        if (t.Tachado) texto.SetUnderline(null, 0f, 0.06f, 0f, 0.3f, PdfCanvasConstants.LineCapStyle.BUTT);
        return texto;
    }

    // ---- fontes e glifos ---------------------------------------------------------------------------------------

    private readonly record struct Segmento(string Texto, PdfFont Fonte, bool Tab);

    /// Fontes de UMA conversão (uma `PdfFont` não é reaproveitada entre documentos), criadas sob demanda, com cache por código de
    /// "a fonte tem o glifo?".
    private sealed class Fontes
    {
        private readonly PdfFont?[] _fontes = new PdfFont?[12];
        private readonly sbyte[]?[] _tem = new sbyte[]?[12]; // 0 = não visto, 1 = tem, -1 = não tem (só BMP)

        private PdfFont Fonte(int i) =>
            _fontes[i] ??= PdfFontFactory.CreateFont(Programas[i].Value, PdfEncodings.IDENTITY_H,
                PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED);

        private bool Tem(int i, int cp)
        {
            if (cp >= 65536) return Fonte(i).ContainsGlyph(cp);
            var cache = _tem[i] ??= new sbyte[65536];
            if (cache[cp] == 0) cache[cp] = Fonte(i).ContainsGlyph(cp) ? (sbyte)1 : (sbyte)-1;
            return cache[cp] == 1;
        }

        /// Divide o texto em pedaços de uma fonte só (a escolhida ou a DejaVu Sans de reserva) e tabulações.
        public List<Segmento> Segmentar(string texto, TrechoFormatado estilo)
        {
            int estiloIdx = (estilo.Negrito ? 1 : 0) + (estilo.Italico ? 2 : 0);
            int principal = (int)ClassificarFamilia(estilo.Familia) * 4 + estiloIdx;
            int reserva = (int)Familia.Sans * 4 + estiloIdx;

            texto = Preparar(texto);
            var lista = new List<Segmento>();
            var sb = new StringBuilder();
            int atual = -1;

            void Fechar()
            {
                if (sb.Length > 0) lista.Add(new Segmento(sb.ToString(), Fonte(atual), false));
                sb.Clear();
            }

            foreach (var r in texto.EnumerateRunes())
            {
                int cp = r.Value;
                if (cp == '\t') { Fechar(); lista.Add(new Segmento("", Fonte(principal), true)); continue; }
                string repr;
                int fonte;
                if (cp == '\n') { repr = "\n"; fonte = atual >= 0 ? atual : principal; }
                else
                {
                    var cat = Rune.GetUnicodeCategory(r);
                    if (cat is UnicodeCategory.Control or UnicodeCategory.Format) continue;
                    bool valido = cat is not (UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
                                  && r != Rune.ReplacementChar;
                    if (valido && Tem(principal, cp)) { repr = r.ToString(); fonte = principal; }
                    else if (valido && Tem(reserva, cp)) { repr = r.ToString(); fonte = reserva; }
                    else if (Tem(principal, 0xFFFD)) { repr = "�"; fonte = principal; }
                    else if (Tem(reserva, 0xFFFD)) { repr = "�"; fonte = reserva; }
                    else { repr = "?"; fonte = principal; }
                }
                if (fonte != atual) { Fechar(); atual = fonte; }
                sb.Append(repr);
            }
            Fechar();
            return lista;
        }
    }

    /// CRLF/CR -> LF e NFC. Surrogate isolado faz o `Normalize` lançar: fica como está (vira U+FFFD na segmentação).
    private static string Preparar(string texto)
    {
        if (texto.Contains('\r')) texto = texto.Replace("\r\n", "\n").Replace('\r', '\n');
        try { return texto.IsNormalized(NormalizationForm.FormC) ? texto : texto.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return texto; }
    }
}
