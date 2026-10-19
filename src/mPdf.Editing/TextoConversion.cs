using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using iText.Commons.Exceptions;
using iText.IO.Font;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;

namespace mPdf.Editing;

/// Abrir textos, Task 3 (plano 2026-10-17): TXT e CSV -> PDF. O texto/as linhas chegam já decodificados pelo App
/// (`mPdf.Documents.DecodificacaoDeTexto`/`LeitorCsv`); aqui só há desenho.
///
/// Decisões (relatório abrir-task-3-report.md):
/// - Fonte: DejaVu Sans Mono 2.35, regular e negrito, EMBUTIDAS no assembly (licença Bitstream Vera/DejaVu, em
///   docs/licencas) e gravadas no PDF como subconjunto Identity-H com ToUnicode (o texto copiado é o original).
///   Cobre acentos pt-BR, €, –, “”, … , caixas (┌─┐│) e boa parte do Latin/Grego/Cirílico; o resto (CJK, emoji)
///   vira U+FFFD. O Courier das 14 fontes-base (WinAnsi) foi descartado: fica restrito ao Windows-1252 (sem as
///   caixas de relatório de sistema, sem Ł/Ő, grego, cirílico, setas) e não é embutido.
/// - TXT: desenho DIRETO no conteúdo da página (PdfCanvas), linha a linha — a quebra é por caractere numa grade
///   fixa de 80 colunas x 60 linhas (A4, 2 cm, 10 pt, entrelinha 12 pt), o que a fonte monoespaçada permite sem
///   medir texto. Um 1º passe só CONTA as páginas (recusa acima de `LimitesDeTexto.MaxPaginasTexto` sem desenhar
///   nada); o 2º desenha e descarrega cada página (`Flush`) — memória não cresce com o nº de páginas.
/// - CSV: tabela desenhada DIRETO no conteúdo da página (`DesenhoDeTabela`), sem iText Layout: com a fonte
///   monoespaçada, largura de coluna, quebra e alinhamento à direita são aritméticos. O iText Layout em modo "tabela
///   grande" foi a 1ª implementação e foi MEDIDO: 50.000 linhas x 6 colunas levavam ~37 s e alocavam ~9,6 GB (o lote
///   de descarga não muda nada); o desenho direto faz o mesmo em ~2 s e ~0,7 GB alocados, memória estável.
/// - CSV vazio -> `PdfEditingException` (não uma página de aviso): abrir um CSV vazio "com sucesso" esconderia o
///   problema e daria um PDF inútil para salvar.
internal static class TextoConversion
{
    // ---- TXT -------------------------------------------------------------------------------------------------
    internal const int ColunasPorLinha = 80;
    internal const int LinhasPorPagina = 60;
    private const float MargemTexto = 56.69f;      // 2 cm
    private const float FonteTexto = 10f;
    private const float EntrelinhaTexto = 12f;

    // ---- CSV -------------------------------------------------------------------------------------------------
    internal const float FonteCsvPadrao = 9f;
    internal const float FonteCsvMinima = 6f;
    private const float MargemCsv = 42.52f;        // 1,5 cm (tabelas aproveitam mais a folha)
    private const int MaxCaracteresDaColuna = 40;  // acima disso o texto da célula quebra
    private const float Borda = 0.5f;

    /// Avanço da DejaVu Sans Mono (1233/2048 em) — o mesmo para todo glifo com largura, regular e negrito.
    private const float AvancoEm = 1233f / 2048f;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static readonly Lazy<byte[]> Regular = new(() => Recurso("DejaVuSansMono.ttf"));
    private static readonly Lazy<byte[]> Negrito = new(() => Recurso("DejaVuSansMono-Bold.ttf"));

    internal static byte[] Recurso(string nome)
    {
        using var s = typeof(TextoConversion).Assembly.GetManifestResourceStream($"mPdf.Editing.Assets.Fonts.{nome}")
                      ?? throw new InvalidOperationException($"Fonte embutida ausente: {nome}");
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    private static PdfFont Fonte(Lazy<byte[]> programa) =>
        PdfFontFactory.CreateFont(programa.Value, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED);

    // =========================================================================================================
    // TXT
    // =========================================================================================================

    /// Costura de teste (revisão M10): roda dentro do `try` do desenho, na thread que converte (por isso
    /// `[ThreadStatic]` — testes em paralelo não se veem). Produção: sempre null.
    [ThreadStatic] internal static Action? FalhaInjetadaParaTeste;

    /// Mesma rede de `DocumentoFormatadoConversion` (revisão F1/E2): o iText pode falhar com exceções que não são
    /// `ITextException` em casos-limite (fontes/subconjunto) — nunca vazam cruas.
    private static bool FalhaNaoIText(Exception ex) => ex is NullReferenceException or InvalidOperationException
        or IndexOutOfRangeException or InvalidCastException or ArgumentException and not ArgumentNullException;

    public static byte[] TextoParaPdf(string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        try
        {
            FalhaInjetadaParaTeste?.Invoke();
            texto = Preparar(texto);
            using var output = new MemoryStream();
            var pdf = new PdfDocument(new PdfWriter(output));
            var fonte = Fonte(Regular);
            var filtro = new FiltroDeGlifos(fonte);

            int paginas = 0;
            foreach (var _ in PaginasDoTexto(texto, filtro, construir: false))
                if (++paginas > LimitesDeTexto.MaxPaginasTexto)
                    throw new PdfEditingException(
                        $"Não foi possível converter o texto: ele daria mais de {LimitesDeTexto.MaxPaginasTexto.ToString("N0", PtBr)} páginas.");

            foreach (var linhas in PaginasDoTexto(texto, filtro, construir: true))
            {
                var page = pdf.AddNewPage(PageSize.A4);
                if (linhas!.Count > 0)
                {
                    var canvas = new PdfCanvas(page);
                    float y = PageSize.A4.GetHeight() - MargemTexto - FonteTexto * 0.8f;
                    canvas.BeginText().SetFontAndSize(fonte, FonteTexto).SetLeading(EntrelinhaTexto).MoveText(MargemTexto, y);
                    for (int i = 0; i < linhas.Count; i++)
                    {
                        if (i > 0) canvas.NewlineText();
                        if (linhas[i].Length > 0) canvas.ShowText(linhas[i]);
                    }
                    canvas.EndText();
                    canvas.Release();
                }
                page.Flush();
            }
            pdf.Close();
            return output.ToArray();
        }
        catch (OutOfMemoryException ex) { throw GrandeDemais("o texto", ex); }
        catch (ITextException ex) { throw new PdfEditingException("Não foi possível converter o texto: erro ao gerar o PDF.", ex); }
        catch (Exception ex) when (FalhaNaoIText(ex))
        { throw new PdfEditingException("Não foi possível converter o texto: erro ao gerar o PDF.", ex); }
    }

    /// CRLF/CR -> LF e NFC (acento decomposto vira o caractere composto que a fonte tem). Surrogate isolado faz o
    /// `Normalize` lançar: nesse caso fica como está (o filtro troca por U+FFFD).
    private static string Preparar(string texto)
    {
        if (texto.Contains('\r')) texto = texto.Replace("\r\n", "\n").Replace('\r', '\n');
        try { return texto.IsNormalized(NormalizationForm.FormC) ? texto : texto.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return texto; }
    }

    /// Páginas do texto: blocos separados por `\f` (um `\f` no fim não abre página nova), cada bloco em linhas
    /// lógicas (`\n`; a última vazia — texto terminado em `\n` — não conta), cada linha lógica em linhas de
    /// `ColunasPorLinha`, agrupadas de `LinhasPorPagina` em `LinhasPorPagina`. `construir: false` só conta (devolve
    /// null por página, sem montar strings). Texto vazio -> 1 página sem linhas.
    private static IEnumerable<List<string>?> PaginasDoTexto(string texto, FiltroDeGlifos filtro, bool construir)
    {
        var blocos = texto.Split('\f');
        int nBlocos = blocos.Length > 1 && blocos[^1].Length == 0 ? blocos.Length - 1 : blocos.Length;
        for (int b = 0; b < nBlocos; b++)
        {
            var pagina = construir ? new List<string>(LinhasPorPagina) : null;
            int naPagina = 0, noBloco = 0;
            foreach (var linha in LinhasDoBloco(blocos[b], filtro, construir))
            {
                pagina?.Add(linha!);
                noBloco++;
                if (++naPagina == LinhasPorPagina)
                {
                    yield return pagina;
                    pagina = construir ? new List<string>(LinhasPorPagina) : null;
                    naPagina = 0;
                }
            }
            if (naPagina > 0 || noBloco == 0) yield return pagina;
        }
    }

    /// Linhas VISUAIS de um bloco: tab até a próxima coluna múltipla de 8 (contada na linha lógica), quebra quando a
    /// linha já tem `ColunasPorLinha` colunas e chega mais um caractere com largura (uma linha de exatamente 80 não
    /// gera linha vazia depois). `construir: false` devolve null por linha.
    private static IEnumerable<string?> LinhasDoBloco(string bloco, FiltroDeGlifos filtro, bool construir)
    {
        if (bloco.EndsWith('\n')) bloco = bloco[..^1];
        if (bloco.Length == 0) yield break;
        var linha = new StringBuilder(ColunasPorLinha * 2);
        foreach (var logica in bloco.Split('\n'))
        {
            int coluna = 0, colunaLogica = 0;
            linha.Clear();
            foreach (var rune in logica.EnumerateRunes())
            {
                string? repr;
                int largura, repeticoes = 1;
                if (rune.Value == '\t') { repr = " "; largura = 1; repeticoes = 8 - colunaLogica % 8; }
                else
                {
                    (repr, largura) = filtro.Glifo(rune);
                    if (repr is null) continue;
                }
                for (int k = 0; k < repeticoes; k++)
                {
                    if (largura > 0 && coluna == ColunasPorLinha)
                    {
                        yield return construir ? linha.ToString() : null;
                        linha.Clear();
                        coluna = 0;
                    }
                    if (construir) linha.Append(repr);
                    coluna += largura;
                    colunaLogica += largura;
                }
            }
            yield return construir ? linha.ToString() : null;
        }
    }

    // =========================================================================================================
    // CSV
    // =========================================================================================================

    public static byte[] CsvParaPdf(IReadOnlyList<IReadOnlyList<string>> linhas, bool temCabecalho,
        IReadOnlyList<string>? preambulo = null) =>
        CsvParaPdf(linhas, temCabecalho, preambulo, LimitesDeTexto.MaxPaginasCsv);

    /// `maxPaginas`: costura de teste (produção = `LimitesDeTexto.MaxPaginasCsv`).
    internal static byte[] CsvParaPdf(IReadOnlyList<IReadOnlyList<string>> linhas, bool temCabecalho,
        IReadOnlyList<string>? preambulo, int maxPaginas)
    {
        ArgumentNullException.ThrowIfNull(linhas);
        if (linhas.Count > LimitesDeTexto.MaxLinhasCsv)
            throw new PdfEditingException(
                $"Não foi possível converter o CSV: ele tem linhas demais (o limite é {LimitesDeTexto.MaxLinhasCsv.ToString("N0", PtBr)} linhas).");

        // revisão M5: colunas vazias no FIM de todas as linhas não existem (nem contam no limite, nem são desenhadas)
        int colunas = 0;
        bool temConteudo = false;
        foreach (var l in linhas)
        {
            ArgumentNullException.ThrowIfNull(l, nameof(linhas));
            for (int j = l.Count - 1; j >= colunas; j--)
                if (!string.IsNullOrEmpty(l[j])) { colunas = j + 1; break; }
            foreach (var c in l)
            {
                if (c is null) continue;
                if (c.Length > LimitesDeTexto.MaxCaracteresPorCelulaCsv)
                    throw new PdfEditingException(
                        $"Não foi possível converter o CSV: ele tem uma célula grande demais (o limite é {LimitesDeTexto.MaxCaracteresPorCelulaCsv.ToString("N0", PtBr)} caracteres por célula).");
                if (!temConteudo && !string.IsNullOrWhiteSpace(c)) temConteudo = true;
            }
        }
        if (colunas > LimitesDeTexto.MaxColunasCsv)
            throw new PdfEditingException(
                $"Não foi possível converter o CSV: ele tem colunas demais para caber no PDF (o limite é {LimitesDeTexto.MaxColunasCsv} colunas).");
        if (!temConteudo) throw new PdfEditingException("Não foi possível converter o CSV: o arquivo está vazio.");

        try
        {
            FalhaInjetadaParaTeste?.Invoke();
            using var output = new MemoryStream();
            var pdf = new PdfDocument(new PdfWriter(output));
            var regular = Fonte(Regular);
            var negrito = Fonte(Negrito);
            var filtro = new FiltroDeGlifos(regular);

            int inicioDados = temCabecalho ? 1 : 0;
            var chars = Caracteres(linhas, colunas);
            var numerica = ColunasNumericas(linhas, colunas, inicioDados);
            var faixas = Faixas(chars);
            var titulo = preambulo?.Where(t => !string.IsNullOrWhiteSpace(t)).Take(LimiteDoPreambulo).ToList();

            for (int f = 0; f < faixas.Count; f++)
            {
                var cols = faixas[f];
                var (larguras, fonte, paisagem, padding) = Geometria(cols.Select(j => chars[j]).ToArray(), forcarPaisagem: faixas.Count > 1);
                var tamanho = paisagem ? PageSize.A4.Rotate() : PageSize.A4;
                string? rotulo = faixas.Count > 1 ? RotuloDaFaixa(f, faixas, colunas) : null;
                var desenho = new DesenhoDeTabela(pdf, tamanho, regular, negrito, filtro, larguras, fonte, padding, maxPaginas,
                    rotulo, f == 0 ? titulo : null);
                var cabecalho = temCabecalho ? desenho.Preparar(new Projecao(linhas[0], cols), j => numerica[cols[j]]) : null;
                for (int i = inicioDados; i < linhas.Count; i++)
                {
                    var linha = new Projecao(linhas[i], cols);
                    desenho.DesenharLinha(desenho.Preparar(linha, j => EhNumero((linha[j] ?? "").Trim())), cabecalho);
                }
                if (inicioDados >= linhas.Count) desenho.SoCabecalho(cabecalho!);
                desenho.Concluir();
            }
            pdf.Close();
            return output.ToArray();
        }
        catch (OutOfMemoryException ex) { throw GrandeDemais("o CSV", ex); }
        catch (ITextException ex) { throw new PdfEditingException("Não foi possível converter o CSV: erro ao gerar o PDF.", ex); }
        catch (Exception ex) when (FalhaNaoIText(ex))
        { throw new PdfEditingException("Não foi possível converter o CSV: erro ao gerar o PDF.", ex); }
    }

    /// Linhas de título do CSV (preâmbulo) desenhadas no máximo (o leitor já limita à amostra).
    private const int LimiteDoPreambulo = 20;

    /// Revisão M6: largura MÍNIMA legível de uma coluna (em caracteres a 6 pt) para decidir SE há faixas — coluna com
    /// texto mais curto pede só o que tem.
    internal const int MinCaracteresLegiveis = 8;

    /// Revisão M6: largura (em caracteres a 6 pt) que cada coluna reserva ao MONTAR as faixas — texto até aqui não
    /// quebra dentro da faixa; acima disso a coluna quebra o texto (enchimento por nível, como sempre).
    internal const int CaracteresNaFaixa = 16;

    /// "Colunas 1–12 de 40 (faixa 1 de 4)"; nas seguintes, a 1ª coluna (repetida) aparece: "Colunas 1 e 13–24 de 40
    /// (faixa 2 de 4)".
    private static string RotuloDaFaixa(int f, List<int[]> faixas, int total)
    {
        var cols = faixas[f];
        int a = (f == 0 ? cols[0] : cols[1]) + 1, b = cols[^1] + 1;
        string intervalo = a == b ? $"{a}" : $"{a}–{b}";
        string colunas = f == 0 ? intervalo : $"1 e {intervalo}";
        return $"Colunas {colunas} de {total} (faixa {f + 1} de {faixas.Count})";
    }

    /// Visão de uma linha restrita às colunas de uma faixa (sem copiar as células).
    private sealed class Projecao(IReadOnlyList<string> linha, int[] cols) : IReadOnlyList<string>
    {
        public int Count => cols.Length;
        public string this[int j] => cols[j] < linha.Count ? linha[cols[j]] ?? "" : "";
        public IEnumerator<string> GetEnumerator() { for (int j = 0; j < cols.Length; j++) yield return this[j]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// Uma célula já quebrada em linhas (cada uma com sua largura em colunas) e o alinhamento.
    private sealed record CelulaPronta(List<(string Texto, int Colunas)> Linhas, bool Direita);

    /// Desenho DIRETO da tabela no conteúdo da página (sem iText Layout): com a fonte monoespaçada a largura de cada
    /// linha de célula é nº de colunas x avanço, então a quebra e o alinhamento são aritméticos. Medido com 50.000
    /// linhas x 6 colunas: o iText Layout (tabela grande, descarregada a cada 20/100/1000 linhas) levava ~37 s e
    /// alocava ~9,6 GB; o desenho direto faz o mesmo em poucos segundos (relatório abrir-task-3-report.md).
    /// Regras: rótulo da faixa de colunas (se houver) e cabeçalho (negrito, fundo cinza-claro) no topo de TODA página;
    /// preâmbulo (título do CSV) só no topo da 1ª página; uma linha que não cabe no resto da página vai inteira para a
    /// próxima; uma linha mais alta que uma página inteira é dividida entre páginas (as linhas de texto de cada célula
    /// continuam na página seguinte, abaixo do cabeçalho). Cada página é descarregada (`Flush`) ao terminar — a
    /// memória não cresce com o nº de páginas. Passar de `maxPaginas` páginas no DOCUMENTO -> recusa (revisão M7).
    private sealed class DesenhoDeTabela
    {
        private readonly PdfDocument _pdf;
        private readonly PageSize _tamanho;
        private readonly PdfFont _regular, _negrito;
        private readonly FiltroDeGlifos _filtro;
        private readonly float[] _larguras;
        private readonly int[] _capacidade;
        private readonly float _fonte, _padding, _entrelinha, _avanco, _larguraTotal;
        private readonly int _maxPaginas;
        private readonly string? _rotulo;
        private List<string>? _preambulo;
        private PdfPage? _pagina;
        private PdfCanvas? _canvas;
        private float _y;
        private bool _temDados;

        public DesenhoDeTabela(PdfDocument pdf, PageSize tamanho, PdfFont regular, PdfFont negrito, FiltroDeGlifos filtro,
            float[] larguras, float fonte, float padding, int maxPaginas, string? rotulo, List<string>? preambulo)
        {
            _pdf = pdf; _tamanho = tamanho; _regular = regular; _negrito = negrito; _filtro = filtro;
            _larguras = larguras; _fonte = fonte; _padding = padding;
            _maxPaginas = maxPaginas; _rotulo = rotulo; _preambulo = preambulo is { Count: > 0 } ? preambulo : null;
            _entrelinha = fonte * 1.2f;
            _avanco = AvancoEm * fonte;
            _larguraTotal = larguras.Sum();
            _capacidade = larguras.Select(w => Math.Max(1, (int)MathF.Floor((w - Extra(padding)) / _avanco + 1e-3f))).ToArray();
        }

        private float Topo => _tamanho.GetHeight() - MargemCsv;
        private static float Base => MargemCsv;

        public CelulaPronta[] Preparar(IReadOnlyList<string> linha, Func<int, bool> direita)
        {
            var r = new CelulaPronta[_larguras.Length];
            for (int j = 0; j < r.Length; j++)
                r[j] = new CelulaPronta(Quebrar(_filtro.LimparCelula(j < linha.Count ? linha[j] ?? "" : ""), _capacidade[j], _filtro.Largura), direita(j));
            return r;
        }

        private float Altura(int nLinhas) => nLinhas * _entrelinha + 2 * _padding;

        private static int MaxLinhas(CelulaPronta[] celulas)
        {
            int m = 1;
            foreach (var c in celulas) m = Math.Max(m, c.Linhas.Count);
            return m;
        }

        public void DesenharLinha(CelulaPronta[] celulas, CelulaPronta[]? cabecalho)
        {
            int total = MaxLinhas(celulas);
            if (_pagina is null) NovaPagina(cabecalho);
            if (_y - Altura(total) < Base && _temDados) NovaPagina(cabecalho);

            int feito = 0;
            while (feito < total)
            {
                int cabem = (int)MathF.Floor((_y - Base - 2 * _padding) / _entrelinha + 1e-3f);
                int n = Math.Min(Math.Max(1, cabem), total - feito); // página nova sempre tem lugar para 1 linha
                Desenhar(celulas, feito, n, _regular, fundo: false);
                feito += n;
                _temDados = true;
                if (feito < total) NovaPagina(cabecalho);
            }
        }

        public void SoCabecalho(CelulaPronta[] cabecalho) { if (_pagina is null) NovaPagina(cabecalho); }

        private void NovaPagina(CelulaPronta[]? cabecalho)
        {
            FecharPagina();
            if (_pdf.GetNumberOfPages() >= _maxPaginas)
                throw new PdfEditingException(
                    $"Não foi possível converter o CSV: ele daria mais de {_maxPaginas.ToString("N0", PtBr)} páginas.");
            _pagina = _pdf.AddNewPage(_tamanho);
            _canvas = new PdfCanvas(_pagina);
            _canvas.SetLineWidth(Borda).SetStrokeColor(ColorConstants.GRAY);
            _y = Topo;
            _temDados = false;
            if (_rotulo is not null) TextoLivre([_rotulo], _negrito);
            if (_preambulo is not null) { TextoLivre(_preambulo, _regular); _preambulo = null; } // só na 1ª página
            if (cabecalho is not null)
            {
                // cabeçalho absurdo (células de milhares de caracteres) ocupa no máximo metade da página
                int metade = Math.Max(1, (int)MathF.Floor((_y - Base - 2 * _padding) / _entrelinha) / 2);
                Desenhar(cabecalho, 0, Math.Min(MaxLinhas(cabecalho), metade), _negrito, fundo: true);
            }
        }

        /// Linhas de texto fora da tabela (rótulo da faixa, preâmbulo), quebradas na largura útil da página, a partir
        /// de `_y`; deixa meia entrelinha de folga antes do que vem embaixo. No máximo um terço da página.
        private void TextoLivre(IEnumerable<string> linhas, PdfFont fonte)
        {
            var c = _canvas!;
            int capacidade = Math.Max(1, (int)MathF.Floor((_tamanho.GetWidth() - 2 * MargemCsv) / _avanco));
            int maximo = Math.Max(1, (int)MathF.Floor((Topo - Base) / _entrelinha / 3));
            int feitas = 0;
            c.BeginText().SetFontAndSize(fonte, _fonte);
            foreach (var linha in linhas)
            foreach (var (texto, _) in Quebrar(_filtro.LimparCelula(linha), capacidade, _filtro.Largura))
            {
                if (feitas++ >= maximo) break;
                if (texto.Length > 0)
                {
                    c.SetTextMatrix(MargemCsv, _y - _fonte * 0.95f);
                    c.ShowText(texto);
                }
                _y -= _entrelinha;
            }
            c.EndText();
            _y -= _entrelinha / 2;
        }

        /// Desenha as linhas de texto [de, de+n) de cada célula numa faixa de altura `Altura(n)` a partir de `_y`.
        private void Desenhar(CelulaPronta[] celulas, int de, int n, PdfFont fonte, bool fundo)
        {
            var c = _canvas!;
            float h = Altura(n), x0 = MargemCsv;
            if (fundo)
                c.SaveState().SetFillColor(new DeviceGray(0.92f)).Rectangle(x0, _y - h, _larguraTotal, h).Fill().RestoreState();
            float x = x0;
            for (int j = 0; j < celulas.Length; j++) { c.Rectangle(x, _y - h, _larguras[j], h); x += _larguras[j]; }
            c.Stroke();

            c.BeginText().SetFontAndSize(fonte, _fonte);
            x = x0;
            for (int j = 0; j < celulas.Length; j++)
            {
                var cel = celulas[j];
                for (int k = 0; k < n && de + k < cel.Linhas.Count; k++)
                {
                    var (texto, cols) = cel.Linhas[de + k];
                    if (texto.Length == 0) continue;
                    float tx = cel.Direita ? x + _larguras[j] - _padding - Borda - cols * _avanco : x + _padding + Borda;
                    float ty = _y - _padding - k * _entrelinha - _fonte * 0.95f;
                    c.SetTextMatrix(tx, ty);
                    c.ShowText(texto);
                }
                x += _larguras[j];
            }
            c.EndText();
            _y -= h;
        }

        private void FecharPagina()
        {
            if (_pagina is null) return;
            _canvas!.Release();
            _pagina.Flush();
            _pagina = null;
        }

        public void Concluir() => FecharPagina();
    }

    /// Caracteres pedidos por coluna: a linha de texto mais longa (cabeçalho incluso), teto de 40, mínimo 1.
    private static int[] Caracteres(IReadOnlyList<IReadOnlyList<string>> linhas, int colunas)
    {
        var chars = new int[colunas];
        foreach (var l in linhas)
            for (int j = 0; j < l.Count && j < colunas; j++)
                chars[j] = Math.Max(chars[j], Math.Min(MaxCaracteresDaColuna, LinhaMaisLonga(l[j])));
        for (int j = 0; j < colunas; j++) chars[j] = Math.Max(1, chars[j]);
        return chars;
    }

    /// Revisão M6 — FAIXAS de colunas ("páginas lado a lado", desenho registrado no relatório
    /// abrir-final-fixes-report.md): se a tabela não cabe na paisagem nem com cada coluna no mínimo legível
    /// (`MinCaracteresLegiveis` caracteres a 6 pt, ou menos se o texto dela é mais curto), as colunas são divididas em
    /// faixas consecutivas que caibam; a 1ª coluna (a "chave" da linha) se repete em TODA faixa. A tabela inteira de
    /// uma faixa (todas as linhas) é desenhada antes da faixa seguinte, cada página com o rótulo "Colunas a–b de N
    /// (faixa k de F)". Cabe numa faixa só -> uma lista com todas as colunas (comportamento de antes).
    private static List<int[]> Faixas(int[] chars)
    {
        const float padPequeno = 1f;
        float disponivel = PageSize.A4.GetHeight() - 2 * MargemCsv;
        float porChar = AvancoEm * FonteCsvMinima;
        float Largura(int j, int teto) => Math.Min(chars[j], teto) * porChar + Extra(padPequeno);

        float soma = 0;
        for (int j = 0; j < chars.Length; j++) soma += Largura(j, MinCaracteresLegiveis);
        if (soma <= disponivel) return [Enumerable.Range(0, chars.Length).ToArray()];

        var gulosas = Agrupar(int.MaxValue);
        // equilíbrio: o MESMO nº de faixas, com o mesmo nº de colunas em cada (a última não fica com 1 coluna só)
        int porFaixa = (int)Math.Ceiling((chars.Length - 1) / (double)gulosas.Count);
        var equilibradas = Agrupar(porFaixa);
        return equilibradas.Count == gulosas.Count ? equilibradas : gulosas;

        List<int[]> Agrupar(int maxPorFaixa)
        {
            var faixas = new List<int[]>();
            var atual = new List<int> { 0 };
            float usado = Largura(0, CaracteresNaFaixa);
            for (int j = 1; j < chars.Length; j++)
            {
                float w = Largura(j, CaracteresNaFaixa);
                if ((usado + w > disponivel || atual.Count - 1 >= maxPorFaixa) && atual.Count > 1)
                {
                    faixas.Add(atual.ToArray());
                    atual = [0];
                    usado = Largura(0, CaracteresNaFaixa);
                }
                atual.Add(j);
                usado += w;
            }
            faixas.Add(atual.ToArray());
            return faixas;
        }
    }

    /// Larguras (pt) das colunas, tamanho da fonte, orientação e padding:
    /// - cada coluna pede `chars[j]` caracteres (a sua linha de texto mais longa, teto de 40);
    /// - cabe em A4 retrato a 9 pt -> retrato (exceto `forcarPaisagem`: faixas de colunas ficam todas em paisagem);
    ///   senão cabe em paisagem a 9 pt -> paisagem; senão paisagem com a fonte reduzida até caber (mínimo 6 pt); ainda
    ///   assim não cabe -> 6 pt e as colunas largas dividem por igual o espaço que sobra depois das estreitas
    ///   ("enchimento por nível": coluna estreita nunca quebra) — o texto quebra.
    private static (float[] Larguras, float Fonte, bool Paisagem, float Padding) Geometria(int[] chars, bool forcarPaisagem)
    {
        int colunas = chars.Length;
        int soma = chars.Sum();

        float retrato = PageSize.A4.GetWidth() - 2 * MargemCsv;
        float paisagem = PageSize.A4.GetHeight() - 2 * MargemCsv;

        float Precisa(float f, float padding) => soma * AvancoEm * f + colunas * Extra(padding);
        float[] Larguras(float f, float padding) => chars.Select(c => c * AvancoEm * f + Extra(padding)).ToArray();

        const float pad = 2f;
        if (!forcarPaisagem && Precisa(FonteCsvPadrao, pad) <= retrato) return (Larguras(FonteCsvPadrao, pad), FonteCsvPadrao, false, pad);
        if (Precisa(FonteCsvPadrao, pad) <= paisagem) return (Larguras(FonteCsvPadrao, pad), FonteCsvPadrao, true, pad);

        const float padPequeno = 1f;
        float fonte = MathF.Floor((paisagem - colunas * Extra(padPequeno)) / (soma * AvancoEm) * 4f) / 4f; // passos de 0,25
        if (fonte >= FonteCsvMinima)
        {
            fonte = Math.Min(fonte, FonteCsvPadrao);
            return (Larguras(fonte, padPequeno), fonte, true, padPequeno);
        }

        // 6 pt e enchimento por nível do espaço de texto disponível
        float porChar = AvancoEm * FonteCsvMinima;
        float disponivel = paisagem - colunas * Extra(padPequeno);
        var desejado = chars.Select(c => c * porChar).ToArray();
        float lo = porChar, hi = desejado.Max();
        for (int it = 0; it < 50; it++)
        {
            float meio = (lo + hi) / 2;
            if (desejado.Sum(d => Math.Min(d, meio)) <= disponivel) lo = meio; else hi = meio;
        }
        var larguras = desejado.Select(d => Math.Min(d, lo) + Extra(padPequeno)).ToArray();
        return (larguras, FonteCsvMinima, true, padPequeno);
    }

    /// Quebra greedy em `capacidade` colunas: `\n` sempre quebra; numa linha cheia, quebra no último espaço (se
    /// houver), senão no caractere.
    internal static List<(string Texto, int Colunas)> Quebrar(string texto, int capacidade, Func<Rune, int> largura)
    {
        var saida = new List<(string, int)>(1);
        if (texto.Length <= capacidade && !texto.Contains('\n'))
        {
            saida.Add((texto, Colunas(texto, largura)));
            return saida;
        }
        var sb = new StringBuilder();
        foreach (var logica in texto.Split('\n'))
        {
            sb.Clear();
            int col = 0, espaco = -1, colNoEspaco = 0;
            bool continuacao = false; // linha nascida de uma quebra: espaços no começo dela são descartados
            foreach (var rune in logica.EnumerateRunes())
            {
                if (continuacao && sb.Length == 0 && rune.Value == ' ') continue;
                int w = largura(rune);
                if (w > 0 && col + w > capacidade)
                {
                    if (espaco > 0 && rune.Value != ' ') // o próprio espaço que transborda já é o ponto de quebra
                    {
                        saida.Add((sb.ToString(0, espaco), colNoEspaco));
                        var resto = sb.ToString(espaco + 1, sb.Length - espaco - 1);
                        sb.Clear().Append(resto);
                        col -= colNoEspaco + 1;
                    }
                    else
                    {
                        saida.Add((sb.ToString(), col));
                        sb.Clear();
                        col = 0;
                    }
                    espaco = -1;
                    continuacao = true;
                    if (rune.Value == ' ' && sb.Length == 0) continue;
                }
                if (rune.Value == ' ' && sb.Length > 0) { espaco = sb.Length; colNoEspaco = col; }
                sb.Append(rune.ToString());
                col += w;
            }
            saida.Add((sb.ToString(), col));
        }
        return saida;
    }

    private static int Colunas(string s, Func<Rune, int> largura)
    {
        int n = 0;
        foreach (var r in s.EnumerateRunes()) n += largura(r);
        return n;
    }

    /// Espaço da célula além do texto: padding dos dois lados + borda + folga de arredondamento.
    private static float Extra(float padding) => 2 * padding + 2 * Borda + 1f;

    private static int LinhaMaisLonga(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int max = 0, atual = 0;
        foreach (char c in s)
        {
            if (c == '\n' || c == '\r') { max = Math.Max(max, atual); atual = 0; }
            else if (!char.IsLowSurrogate(c)) atual++;
        }
        return Math.Max(max, atual);
    }

    /// Coluna numérica = todas as células NÃO vazias dos dados são número (e há pelo menos uma) — o cabeçalho dela
    /// também vai à direita.
    private static bool[] ColunasNumericas(IReadOnlyList<IReadOnlyList<string>> linhas, int colunas, int inicio)
    {
        var resultado = new bool[colunas];
        for (int j = 0; j < colunas; j++)
        {
            bool alguma = false, todas = true;
            for (int i = inicio; i < linhas.Count && todas; i++)
            {
                var c = j < linhas[i].Count ? linhas[i][j]?.Trim() : null;
                if (string.IsNullOrEmpty(c)) continue;
                alguma = true;
                todas = EhNumero(c);
            }
            resultado[j] = alguma && todas;
        }
        return resultado;
    }

    private const string NucleoNumero = @"[-+\u2212]?(?:R\$\s?)?[-+\u2212]?(?:\d{1,3}(?:\.\d{3})+|\d+)(?:,\d+)?\s?%?";
    private static readonly Regex Numero = new($@"^(?:{NucleoNumero}|\({NucleoNumero}\))$", RegexOptions.CultureInvariant);

    /// Número no formato pt-BR: 42; 0,5; 1.234,56; -5,00; −3,2; (10,50); R$ 10,00; -R$ 5,00; 12,5%. "1.5"
    /// (ponto decimal), datas, CEP e "1,2,3" não são.
    internal static bool EhNumero(string s) => s.Length is > 0 and <= 40 && Numero.IsMatch(s);

    private static PdfEditingException GrandeDemais(string oQue, Exception ex) =>
        new($"Não foi possível converter {oQue}: o arquivo é grande demais para converter.", ex);

    /// Decide o que desenhar para cada caractere: controles (Cc) e formatação invisível (Cf) somem; o que a fonte
    /// tem passa (largura 0 para marcas combinantes, 1 para o resto); o que ela não tem vira U+FFFD (ou '?').
    /// Cache por código (BMP) — um TXT grande tem milhões de caracteres e poucos distintos.
    private sealed class FiltroDeGlifos
    {
        private readonly PdfFont _fonte;
        private readonly sbyte[] _cache = new sbyte[65536]; // 0 = não visto; 1 = tem (largura 1); 2 = tem (largura 0); -1 = não tem; -2 = descartar
        private readonly string _substituto;

        public FiltroDeGlifos(PdfFont fonte)
        {
            _fonte = fonte;
            _substituto = fonte.ContainsGlyph(0xFFFD) ? "\uFFFD" : "?";
        }

        public (string? Repr, int Largura) Glifo(Rune r)
        {
            int cp = r.Value;
            sbyte estado = cp < 65536 ? _cache[cp] : (sbyte)0;
            if (estado == 0)
            {
                estado = Classificar(r);
                if (cp < 65536) _cache[cp] = estado;
            }
            return estado switch
            {
                1 => (r.ToString(), 1),
                2 => (r.ToString(), 0),
                -1 => (_substituto, 1),
                _ => (null, 0),
            };
        }

        private sbyte Classificar(Rune r)
        {
            var cat = Rune.GetUnicodeCategory(r);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format) return -2;
            if (r == Rune.ReplacementChar) return -1;
            if (cat is UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) return -1;
            if (!_fonte.ContainsGlyph(r.Value)) return -1;
            return _fonte.GetWidth(r.Value) == 0 ? (sbyte)2 : (sbyte)1;
        }

        public int Largura(Rune r) => Glifo(r).Largura;

        /// Texto de uma célula: tab vira espaço, `\r\n`/`\r` viram `\n` (quebra de linha na célula), o resto pelo filtro.
        public string LimparCelula(string s)
        {
            if (s.Length == 0) return s;
            s = Preparar(s);
            var sb = new StringBuilder(s.Length);
            foreach (var r in s.EnumerateRunes())
            {
                if (r.Value == '\n') { sb.Append('\n'); continue; }
                if (r.Value == '\t') { sb.Append(' '); continue; }
                var (repr, _) = Glifo(r);
                if (repr is not null) sb.Append(repr);
            }
            return sb.ToString();
        }
    }
}
