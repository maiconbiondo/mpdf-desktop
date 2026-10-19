using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using mPdf.Documents;
using mPdf.Editing;
using WpfList = System.Windows.Documents.List;

namespace mPdf.App.Services;

/// Abrir textos, Task 4 (plano 2026-10-17): ponto ÚNICO de conversão "RTF -> PDF" na fronteira do App, no molde de
/// `TextoImport` (a Task 5 roteia Abrir/arrastar/Juntar/Inserir por aqui).
///
/// Caminho: `SaneadorRtf` (mPdf.Documents: tira imagens/objetos/instruções de campo, marca as quebras de página, lê a
/// página, recusa aninhamento absurdo e arquivo > 20 MB) -> leitor RTF do WPF (`TextRange.Load(..., DataFormats.Rtf)`
/// num `FlowDocument`) -> modelo neutro `DocumentoFormatado` -> motor (`IPdfEditor.DocumentoFormatadoParaPdf`).
///
/// O leitor do WPF exige STA: roda numa thread DEDICADA (STA, fundo, pilha de 16 MB) — nunca na thread da UI, nunca
/// no pool — com tempo máximo (`TempoMaximo`). Estourado o tempo, o chamador recebe a mensagem pt-BR na hora; a thread
/// não pode ser abortada no .NET moderno e termina sozinha (é de fundo e o percurso do modelo confere o cancelamento
/// a cada parágrafo). Enquanto ela não termina, novas leituras são recusadas (revisão M4, `LeiturasAbandonadasEmCurso`).
///
/// Mapeamento (decisões, relatório abrir-task-4-report.md):
/// - Parágrafo: alinhamento, recuos (esquerdo/direito/1ª linha), espaço antes/depois, em pontos (WPF usa DIP 1/96").
/// - Trecho: negrito (peso >= 600), itálico (Italic/Oblique), sublinhado/tachado (decorações do trecho e dos
///   ancestrais, até o parágrafo), tamanho, cor (pincel sólido; outro pincel = preto), família (só dica).
/// - Lista: marcador como TEXTO ("•", "◦", "▪", "□", "1.", "a.", "A.", "i.", "I.") no 1º parágrafo do item, com o
///   recuo do item; listas aninhadas somam o recuo.
/// - Tabela: ACHATADA — cada linha vira UM parágrafo com as células separadas por " | " (parágrafos de uma célula
///   juntados com espaço; tabela dentro de célula achatada no mesmo texto). Decisão: " | " em vez de tabulação porque
///   a tabulação não alinha colunas de larguras diferentes e o separador visível deixa claro onde cada célula termina
///   (também na cópia do texto). Contada em `TabelasAchatadas`.
/// - Imagens, objetos, `BlockUIContainer`/`InlineUIContainer`, figuras/flutuantes: descartados e contados em
///   `ElementosDescartados` (junto com os que o saneador tirou).
/// - Quebra de página: a marca do saneador (`RtfSaneado.MarcaDeQuebraDePagina`, um caractere que o documento não usa) (e `BreakPageBefore`) -> `QuebraDePaginaAntes` do parágrafo
///   seguinte; um parágrafo que só continha a quebra não vira linha em branco.
///
/// Toda falha sai como `PdfEditingException` pt-BR NOMEANDO o arquivo, exceto arquivo inexistente
/// (`FileNotFoundException`, como em `ImageImport`/`TextoImport`).
internal static class RtfImport
{
    /// Tempo máximo da leitura do RTF pelo WPF (um RTF de 300 páginas lê em poucos segundos).
    public static readonly TimeSpan TempoMaximo = TimeSpan.FromSeconds(60);

    private const double PontosPorDip = 0.75;

    public static bool IsRtfPath(string path) => ImportacaoDeArquivos.TipoDe(path) == TipoDeArquivo.Rtf;

    public static byte[] ConvertToPdf(string path, IPdfEditor editor)
    {
        var documento = LerArquivo(path);
        return Converter(documento, editor, Path.GetFileName(path));
    }

    /// Envelope assíncrono: o arquivo é lido e o PDF desenhado no pool; o RTF, na thread STA dedicada.
    public static async Task<byte[]> ConvertToPdfAsync(string path, IPdfEditor editor) =>
        (await ConvertToPdfComRelatorioAsync(path, editor).ConfigureAwait(false)).Pdf;

    /// Como `ConvertToPdfAsync`, devolvendo também quantos elementos do RTF (imagens, objetos, figuras) ficaram de
    /// fora do PDF (`DocumentoFormatado.ElementosDescartados`) — a Task 5 avisa o usuário quando é > 0.
    public static async Task<(byte[] Pdf, int ElementosDescartados)> ConvertToPdfComRelatorioAsync(string path, IPdfEditor editor)
    {
        var bytes = await Task.Run(() => LerBytes(path)).ConfigureAwait(false);
        var documento = await LerComNome(bytes, Path.GetFileName(path), TempoMaximo, null).ConfigureAwait(false);
        var pdf = await Task.Run(() => Converter(documento, editor, Path.GetFileName(path))).ConfigureAwait(false);
        return (pdf, documento.ElementosDescartados);
    }

    /// Versão síncrona de `ConvertToPdfComRelatorioAsync` (Juntar converte o lote inteiro dentro de um único `Task.Run`).
    public static (byte[] Pdf, int ElementosDescartados) ConvertToPdfComRelatorio(string path, IPdfEditor editor)
    {
        var documento = LerArquivo(path);
        return (Converter(documento, editor, Path.GetFileName(path)), documento.ElementosDescartados);
    }

    /// Só a leitura (RTF -> modelo neutro), para quem quiser saber o que foi descartado/achatado.
    public static DocumentoFormatado LerArquivo(string path) =>
        LerComNome(LerBytes(path), Path.GetFileName(path), TempoMaximo, null).GetAwaiter().GetResult();

    private static byte[] LerBytes(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Arquivo não encontrado.", path);
        string nome = Path.GetFileName(path);
        try
        {
            return SaneadorRtf.LerArquivo(path);
        }
        catch (ArquivoDeTextoException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PdfEditingException(
                $"Não foi possível ler '{nome}': o arquivo está em uso por outro programa ou sem permissão de leitura.", ex);
        }
    }

    private static byte[] Converter(DocumentoFormatado documento, IPdfEditor editor, string nome)
    {
        try
        {
            return editor.DocumentoFormatadoParaPdf(documento);
        }
        catch (PdfEditingException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {TextoImport.Motivo(ex.Message)}", ex);
        }
    }

    private static async Task<DocumentoFormatado> LerComNome(byte[] rtf, string nome, TimeSpan tempoMaximo,
        Action? antesDeLerParaTeste)
    {
        try
        {
            return await Ler(rtf, tempoMaximo, antesDeLerParaTeste).ConfigureAwait(false);
        }
        catch (ArquivoDeTextoException ex)
        {
            throw new PdfEditingException($"Não foi possível converter '{nome}': {ex.Message}", ex);
        }
    }

    /// RTF (bytes) -> modelo neutro. Erros: `ArquivoDeTextoException` pt-BR em minúscula (sem o nome do arquivo).
    /// `antesDeLerParaTeste`: costura de teste, roda NA thread STA antes da leitura (produção passa null).
    internal static Task<DocumentoFormatado> Ler(byte[] rtf, TimeSpan tempoMaximo, Action? antesDeLerParaTeste = null,
        int maxParagrafos = LimitesDeDocumentoFormatado.MaxParagrafos, int maxCaracteres = LimitesDeDocumentoFormatado.MaxCaracteres)
    {
        var saneado = SaneadorRtf.Sanear(rtf); // aqui mesmo: recusa rápida, sem criar thread
        return LerNaThreadSta(saneado, tempoMaximo, antesDeLerParaTeste, maxParagrafos, maxCaracteres);
    }

    /// Costura de teste: o RTF vai ao leitor do WPF SEM o saneador (prova de que a recusa do WPF vira mensagem pt-BR).
    internal static DocumentoFormatado LerSemSanearParaTeste(byte[] rtf) =>
        LerNaThreadSta(new RtfSaneado(rtf, 0, new ConfiguracaoDePaginaRtf(null, null, null, null, null, null)), TempoMaximo, null,
            LimitesDeDocumentoFormatado.MaxParagrafos, LimitesDeDocumentoFormatado.MaxCaracteres).GetAwaiter().GetResult();

    /// Leituras que passaram do tempo máximo e ainda rodam na thread STA (não dá para abortar uma thread no .NET
    /// moderno). Revisão M4: enquanto houver uma, uma leitura NOVA é recusada na hora — N RTFs patológicos nunca
    /// viram N threads presas (cada uma com 16 MB de pilha reservada e o documento em memória).
    private static int _leiturasAbandonadas;

    internal static int LeiturasAbandonadasEmCurso => Volatile.Read(ref _leiturasAbandonadas);

    private const int EmCurso = 0, Abandonada = 1, Terminada = 2;

    private sealed class Situacao { public int Valor = EmCurso; }

    private static Task<DocumentoFormatado> LerNaThreadSta(RtfSaneado saneado, TimeSpan tempoMaximo, Action? antesDeLerParaTeste,
        int maxParagrafos, int maxCaracteres)
    {
        if (LeiturasAbandonadasEmCurso > 0)
            throw new ArquivoDeTextoException(
                "uma conversão de RTF anterior, que passou do tempo máximo, ainda está terminando. Tente de novo em alguns instantes.");

        var tcs = new TaskCompletionSource<DocumentoFormatado>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelado = new CancellationTokenSource();
        var situacao = new Situacao();
        var thread = new Thread(() =>
        {
            try
            {
                antesDeLerParaTeste?.Invoke();
                tcs.TrySetResult(LerNoSta(saneado, cancelado.Token, maxParagrafos, maxCaracteres));
            }
            // abandonada por tempo: o percurso parou no cancelamento — tarefa CANCELADA (nunca "não observada")
            catch (OperationCanceledException) when (cancelado.IsCancellationRequested) { tcs.TrySetCanceled(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
            finally
            {
                // o FlowDocument criou um Dispatcher para esta thread: encerra (libera a janela oculta de mensagens)
                try { Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                if (Interlocked.Exchange(ref situacao.Valor, Terminada) == Abandonada)
                    Interlocked.Decrement(ref _leiturasAbandonadas);
            }
        }, maxStackSize: 16 * 1024 * 1024)
        {
            IsBackground = true,
            Name = "mPdfRtfSTA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return Aguardar(tcs.Task, tempoMaximo, cancelado, situacao);
    }

    private static async Task<DocumentoFormatado> Aguardar(Task<DocumentoFormatado> leitura, TimeSpan tempoMaximo,
        CancellationTokenSource cancelado, Situacao situacao)
    {
        try
        {
            return await leitura.WaitAsync(tempoMaximo).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // conta ANTES de marcar: se a thread terminar entre as duas linhas, ela mesma desconta
            Interlocked.Increment(ref _leiturasAbandonadas);
            if (Interlocked.CompareExchange(ref situacao.Valor, Abandonada, EmCurso) != EmCurso)
                Interlocked.Decrement(ref _leiturasAbandonadas); // terminou no limite: nada ficou rodando
            cancelado.Cancel();
            // o resultado tardio (qualquer falha) é observado aqui: nunca vira UnobservedTaskException/CrashLog
            _ = leitura.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new ArquivoDeTextoException(
                $"a leitura do RTF passou de {tempoMaximo.TotalSeconds:0} segundos e a conversão foi abandonada (o documento é complexo demais).");
        }
    }

    private static DocumentoFormatado LerNoSta(RtfSaneado saneado, CancellationToken cancelado, int maxParagrafos, int maxCaracteres)
    {
        var flow = new FlowDocument
        {
            // padrões para o que o RTF não disser (o FlowDocument nasce Georgia 16 DIP justificado)
            FontFamily = new FontFamily("Arial"),
            FontSize = 16,
            TextAlignment = TextAlignment.Left,
        };
        var range = new TextRange(flow.ContentStart, flow.ContentEnd);
        try
        {
            using var ms = new MemoryStream(saneado.Bytes, writable: false);
            range.Load(ms, DataFormats.Rtf);
        }
        // revisão I2: qualquer falha do leitor (inclusive ExternalException do GDI+, COMException do WIC, XML...)
        // vira a mensagem pt-BR; só falta de memória segue (vira "grande demais" no classificador)
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new ArquivoDeTextoException("o arquivo RTF está corrompido ou usa recursos que não são suportados.", ex);
        }

        var leitor = new LeitorDoFlowDocument(cancelado, maxParagrafos, maxCaracteres, saneado.MarcaDeQuebraDePagina);
        leitor.Blocos(flow.Blocks, 0);
        return new DocumentoFormatado(leitor.Paragrafos)
        {
            Pagina = Pagina(saneado.Pagina),
            ElementosDescartados = saneado.ElementosDescartados + leitor.Descartados,
            TabelasAchatadas = leitor.Tabelas,
        };
    }

    private static PaginaFormatada Pagina(ConfiguracaoDePaginaRtf p)
    {
        var a4 = PaginaFormatada.A4;
        return new PaginaFormatada(
            p.LarguraPt ?? a4.LarguraPt, p.AlturaPt ?? a4.AlturaPt,
            p.MargemEsquerdaPt ?? a4.MargemEsquerdaPt, p.MargemDireitaPt ?? a4.MargemDireitaPt,
            p.MargemSuperiorPt ?? a4.MargemSuperiorPt, p.MargemInferiorPt ?? a4.MargemInferiorPt);
    }

    private static float Pt(double dip) => double.IsFinite(dip) ? (float)(dip * PontosPorDip) : 0f;

    /// Percurso do `FlowDocument` montando os parágrafos neutros.
    private sealed class LeitorDoFlowDocument(CancellationToken cancelado, int maxParagrafos, int maxCaracteres, char marcaDeQuebra)
    {
        public List<ParagrafoFormatado> Paragrafos { get; } = new();
        public int Descartados { get; private set; }
        public int Tabelas { get; private set; }

        private bool _quebraPendente;
        private long _caracteres;

        public void Blocos(IEnumerable<Block> blocos, float deslocamento)
        {
            foreach (var b in blocos)
            {
                cancelado.ThrowIfCancellationRequested();
                if (b.BreakPageBefore) _quebraPendente = true;
                switch (b)
                {
                    case Paragraph p: Paragrafo(p, deslocamento, null); break;
                    case WpfList l: Lista(l, deslocamento); break;
                    case Table t: Tabela(t, deslocamento); break;
                    case Section s: Blocos(s.Blocks, deslocamento + Pt(s.Margin.Left)); break;
                    default: Descartados++; break; // BlockUIContainer e afins
                }
            }
        }

        private void Lista(WpfList lista, float deslocamento)
        {
            int n = lista.StartIndex;
            float base_ = deslocamento + Pt(lista.Margin.Left) + Pt(lista.Padding.Left);
            foreach (var item in lista.ListItems)
            {
                float recuo = base_ + Pt(item.Margin.Left);
                string? marcador = Marcador(lista.MarkerStyle, n++);
                bool primeiro = true;
                foreach (var b in item.Blocks)
                {
                    cancelado.ThrowIfCancellationRequested();
                    if (b.BreakPageBefore) _quebraPendente = true;
                    if (primeiro && b is Paragraph p) { Paragrafo(p, recuo, marcador); primeiro = false; continue; }
                    primeiro = false;
                    Blocos([b], recuo);
                }
            }
        }

        private void Tabela(Table tabela, float deslocamento)
        {
            Tabelas++;
            foreach (var grupo in tabela.RowGroups)
            foreach (var linha in grupo.Rows)
            {
                cancelado.ThrowIfCancellationRequested();
                var trechos = new List<TrechoFormatado>();
                bool primeiraCelula = true;
                TrechoFormatado? modelo = null;
                foreach (var celula in linha.Cells)
                {
                    var daCelula = new Coletor();
                    TextoDaCelula(celula.Blocks, daCelula);
                    modelo ??= daCelula.Atual.FirstOrDefault();
                    if (!primeiraCelula) trechos.Add(Separador(modelo, " | "));
                    trechos.AddRange(daCelula.Atual);
                    primeiraCelula = false;
                }
                Emitir(new ParagrafoFormatado(Juntar(trechos))
                {
                    RecuoEsquerdoPt = deslocamento,
                    TamanhoPadraoPt = modelo?.TamanhoPt ?? 12f,
                });
            }
        }

        private static TrechoFormatado Separador(TrechoFormatado? modelo, string texto) =>
            new(texto) { TamanhoPt = modelo?.TamanhoPt ?? 12f, Familia = modelo?.Familia };

        /// Texto de uma célula: parágrafos juntados com espaço; listas e tabelas internas achatadas no mesmo texto.
        private void TextoDaCelula(IEnumerable<Block> blocos, Coletor coletor)
        {
            var destino = coletor.Atual;
            foreach (var b in blocos)
            {
                switch (b)
                {
                    case Paragraph p:
                        if (destino.Count > 0) destino.Add(Separador(destino[^1], " "));
                        foreach (var i in p.Inlines) Inline(i, coletor);
                        break;
                    case WpfList l:
                        int n = l.StartIndex;
                        foreach (var item in l.ListItems)
                        {
                            if (destino.Count > 0) destino.Add(Separador(destino[^1], " "));
                            if (Marcador(l.MarkerStyle, n++) is { } m) destino.Add(Separador(destino.LastOrDefault(), m + " "));
                            TextoDaCelula(item.Blocks, coletor);
                        }
                        break;
                    case Table t:
                        Tabelas++;
                        foreach (var g in t.RowGroups)
                        foreach (var r in g.Rows)
                        foreach (var c in r.Cells)
                        {
                            if (destino.Count > 0) destino.Add(Separador(destino[^1], " | "));
                            TextoDaCelula(c.Blocks, coletor);
                        }
                        break;
                    case Section s: TextoDaCelula(s.Blocks, coletor); break;
                    default: Descartados++; break;
                }
            }
        }

        private void Paragrafo(Paragraph p, float deslocamento, string? marcador)
        {
            var modelo = new ParagrafoFormatado([])
            {
                Alinhamento = p.TextAlignment switch
                {
                    TextAlignment.Center => AlinhamentoDoParagrafo.Centro,
                    TextAlignment.Right => AlinhamentoDoParagrafo.Direita,
                    TextAlignment.Justify => AlinhamentoDoParagrafo.Justificado,
                    _ => AlinhamentoDoParagrafo.Esquerda,
                },
                RecuoEsquerdoPt = deslocamento + Pt(p.Margin.Left),
                RecuoDireitoPt = Pt(p.Margin.Right),
                RecuoPrimeiraLinhaPt = Pt(p.TextIndent),
                EspacoAntesPt = Pt(p.Margin.Top),
                EspacoDepoisPt = Pt(p.Margin.Bottom),
                Marcador = marcador,
                TamanhoPadraoPt = Pt(p.FontSize),
            };

            // a marca de quebra de página do saneador divide o parágrafo: o que vem antes fecha aqui, o resto começa na
            // página seguinte com as mesmas propriedades. Pedaço vazio ao lado de uma quebra não vira linha em branco.
            var coletor = new Coletor();
            bool teveQuebra = false;
            void Fechar(bool final)
            {
                var juntos = Juntar(coletor.Atual);
                bool vazio = juntos.All(t => t.Texto.Length == 0);
                if (!(vazio && (teveQuebra || !final)))
                {
                    Emitir(modelo with { Trechos = juntos });
                    modelo = modelo with { Marcador = null }; // o marcador vai só na 1ª parte
                }
                coletor.Atual = new List<TrechoFormatado>();
                if (!final) { _quebraPendente = true; teveQuebra = true; }
            }
            coletor.Quebra = () => Fechar(final: false);
            foreach (var i in p.Inlines) Inline(i, coletor);
            Fechar(final: true);
        }

        /// Trechos do parágrafo (ou da célula) em montagem. `Quebra`: a marca de quebra de página fecha o parágrafo
        /// atual e troca `Atual` (só nos parágrafos; numa célula de tabela a marca é descartada).
        private sealed class Coletor
        {
            public List<TrechoFormatado> Atual = new();
            public Action? Quebra;
        }

        private void Inline(Inline inline, Coletor coletor)
        {
            switch (inline)
            {
                case Run r:
                    string texto = r.Text ?? "";
                    int k;
                    while (coletor.Quebra is not null && (k = texto.IndexOf(marcaDeQuebra)) >= 0)
                    {
                        if (k > 0) coletor.Atual.Add(Trecho(r, texto[..k]));
                        coletor.Quebra();
                        texto = texto[(k + 1)..];
                    }
                    texto = texto.Replace(marcaDeQuebra.ToString(), "");
                    if (texto.Length > 0) coletor.Atual.Add(Trecho(r, texto));
                    break;
                case LineBreak lb:
                    coletor.Atual.Add(Trecho(lb, "\n"));
                    break;
                case Span s:
                    foreach (var filho in s.Inlines) Inline(filho, coletor);
                    break;
                default:
                    Descartados++; // InlineUIContainer (imagem), Figure/Floater
                    break;
            }
        }

        private TrechoFormatado Trecho(TextElement e, string texto)
        {
            _caracteres += texto.Length;
            if (_caracteres > maxCaracteres)
                throw new ArquivoDeTextoException(
                    $"o documento tem texto demais (o limite é {maxCaracteres.ToString("N0", Pt_BR)} caracteres).");
            bool sublinhado = false, tachado = false;
            for (DependencyObject? d = e; d is TextElement te; d = te.Parent)
            {
                var decoracoes = te switch { Inline i => i.TextDecorations, Paragraph p => p.TextDecorations, _ => null };
                if (decoracoes is not null)
                    foreach (var dec in decoracoes)
                    {
                        if (dec.Location == TextDecorationLocation.Underline) sublinhado = true;
                        else if (dec.Location == TextDecorationLocation.Strikethrough) tachado = true;
                    }
                if (te is Block) break;
            }
            uint cor = e.Foreground is SolidColorBrush b
                ? (uint)b.Color.A << 24 | (uint)b.Color.R << 16 | (uint)b.Color.G << 8 | b.Color.B
                : 0xFF000000;
            string? familia = e.FontFamily?.Source;
            if (familia is not null && familia.IndexOf(',') is var virgula and > 0) familia = familia[..virgula].Trim();
            return new TrechoFormatado(texto)
            {
                Negrito = e.FontWeight.ToOpenTypeWeight() >= 600,
                Italico = e.FontStyle == FontStyles.Italic || e.FontStyle == FontStyles.Oblique,
                Sublinhado = sublinhado,
                Tachado = tachado,
                TamanhoPt = Pt(e.FontSize),
                CorArgb = cor,
                Familia = familia,
            };
        }

        private static readonly System.Globalization.CultureInfo Pt_BR = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

        private void Emitir(ParagrafoFormatado p)
        {
            if (Paragrafos.Count >= maxParagrafos)
                throw new ArquivoDeTextoException(
                    $"o documento tem parágrafos demais (o limite é {maxParagrafos.ToString("N0", Pt_BR)}).");
            if (_quebraPendente) { p = p with { QuebraDePaginaAntes = true }; _quebraPendente = false; }
            Paragrafos.Add(p);
        }

        /// Trechos vizinhos com a mesma formatação viram um só (o WPF põe cada trecho do RTF num Span próprio).
        private static List<TrechoFormatado> Juntar(List<TrechoFormatado> trechos)
        {
            var saida = new List<TrechoFormatado>(trechos.Count);
            foreach (var t in trechos)
            {
                if (saida.Count > 0 && saida[^1] with { Texto = t.Texto } == t)
                    saida[^1] = saida[^1] with { Texto = saida[^1].Texto + t.Texto };
                else saida.Add(t);
            }
            return saida;
        }
    }

    /// Marcador da lista como texto. `None` -> sem marcador.
    internal static string? Marcador(TextMarkerStyle estilo, int n) => estilo switch
    {
        TextMarkerStyle.Disc => "•",
        TextMarkerStyle.Circle => "◦",
        TextMarkerStyle.Square => "▪",
        TextMarkerStyle.Box => "□",
        TextMarkerStyle.Decimal => $"{n}.",
        TextMarkerStyle.LowerLatin => Letras(n).ToLowerInvariant() + ".",
        TextMarkerStyle.UpperLatin => Letras(n) + ".",
        TextMarkerStyle.LowerRoman => Romano(n).ToLowerInvariant() + ".",
        TextMarkerStyle.UpperRoman => Romano(n) + ".",
        _ => null,
    };

    private static string Letras(int n)
    {
        if (n < 1) return n.ToString();
        var s = "";
        for (; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }

    private static string Romano(int n)
    {
        if (n is < 1 or > 3999) return n.ToString();
        (int V, string S)[] tabela = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"),
            (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var sb = new System.Text.StringBuilder();
        foreach (var (v, s) in tabela) for (; n >= v; n -= v) sb.Append(s);
        return sb.ToString();
    }
}
