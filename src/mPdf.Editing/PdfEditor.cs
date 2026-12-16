using iText.Commons.Exceptions;
using iText.Forms;
using iText.Forms.Fields;
using iText.IO.Font;
using iText.IO.Font.Constants;
using iText.IO.Image;
using iText.Kernel.Font;
using iText.Kernel.Colors;
using iText.Kernel.Exceptions;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Navigation;
using iText.Kernel.Pdf.Xobject;
using iText.Kernel.Utils;
using iText.Pdfa;
using iText.Signatures;

namespace mPdf.Editing;

/// Única classe do projeto que toca tipos do iText de fato (a fronteira pública em Contract.cs é
/// neutra). Interna: só alcançável via PdfEditorFactory.Create().
internal sealed class PdfEditor : IPdfEditor
{
    /// Espessura de traço FIXA v1 (Task 8, Plano 3a, brief: "stroke width fixed 2pt") — constante,
    /// documentada aqui em vez de virar campo do contrato: nenhum caso de uso desta task pede largura
    /// variável por anotação.
    private const float StrokeWidthPt = 2f;

    public bool HasSignatures(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            return CountSignatures(doc) > 0;
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
    }

    public IReadOnlyList<AnnotationData> ReadAnnotations(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            var result = new List<AnnotationData>();
            for (int pageNumber = 1; pageNumber <= doc.GetNumberOfPages(); pageNumber++)
            {
                var page = doc.GetPage(pageNumber);
                // Frame EXIBIDO (fix/markup-cropbox + páginas giradas): o iText lê no espaço do usuário; o
                // contrato devolve no frame que o PDFium mostra — relativo à origem da CropBox e, em página
                // com /Rotate, já girado (ver `PageFrame`/`DisplayFrame` e o doc de `AnnotationData`). Rotação
                // 0 continua sendo só a translação de antes (bit a bit).
                var frame = PageFrame.Frame(page);
                foreach (var annot in page.GetAnnotations())
                {
                    var subtype = annot.GetSubtype();
                    // DECISÃO (task-2-brief): widgets são campos de formulário/assinatura, não
                    // anotações de usuário — EXCLUÍDOS de ReadAnnotations. Confirmado com
                    // fixture-carimbo.pdf (tem 1 widget da assinatura visível/PAdES e NENHUMA
                    // anotação de usuário): a lista resultante deve vir vazia.
                    if (PdfName.Widget.Equals(subtype)) continue;

                    var kind = Opcional(() => MapKind(subtype, annot));
                    if (kind is null) continue; // subtype ainda não suportado pela leitura (ex.: Popup)

                    // Revisão F1 (E1): UMA anotação malformada de outro programa não derruba a leitura do documento
                    // inteiro (no App: nenhuma anotação selecionável, sem aviso). Cada dado OPCIONAL degrada só ele
                    // (`Opcional` → null); geometria ilegível (/Rect) descarta só ESTA anotação (catch abaixo).
                    AnnotationData data;
                    try
                    {
                        var rect = annot.GetRectangle()?.ToRectangle();
                        var name = Opcional(() => annot.GetName());
                        var title = Opcional(() => annot.GetTitle()); // /T — autor em anotações de marcação (ver HIPÓTESE abaixo em AddAnnotation)
                        var contents = Opcional(() => annot.GetContents());
                        var lineEndpoints = Opcional(() => ReadLineEndpoints(annot)); // Task 8 (Plano 3a) — só não-nulo p/ Line/Arrow

                        data = new AnnotationData
                        {
                            Id = name?.ToUnicodeString(),
                            Kind = kind.Value,
                            PageIndex = pageNumber - 1,
                            LeftPt = rect?.GetLeft() ?? 0,
                            BottomPt = rect?.GetBottom() ?? 0,
                            RightPt = rect?.GetRight() ?? 0,
                            TopPt = rect?.GetTop() ?? 0,
                            ColorArgb = Opcional(() => ReadColorArgb(annot)),
                            FillArgb = Opcional(() => ReadFillArgb(annot)),
                            StrokeWidthPt = Opcional(() => ReadStrokeWidth(annot)),
                            Content = contents?.ToUnicodeString(),
                            Author = title?.ToUnicodeString(),
                            Quads = Opcional(() => ReadQuads(annot)),
                            InkStrokes = Opcional(() => ReadInkStrokes(annot)),
                            LineStartPt = lineEndpoints?.Start,
                            LineEndPt = lineEndpoints?.End,
                            ConteudoRotacaoGraus = Opcional(() => ReadContentRotation(annot, kind.Value, frame)),
                        };
                        // Fix round 2: formatação do FreeText (tamanho/negrito/itálico/família + cor do texto quando não
                        // há /C) — sem isso todo lift do App reescrevia a caixa em 12 pt Helvetica normal.
                        if (kind == AnnotationKind.FreeText) { var d0 = data; data = Opcional(() => WithFreeTextFormat(d0, annot)) ?? data; }
                        // v2.23: alinhamento do texto (/Q; ausente ou inválido = Esquerda).
                        if (kind == AnnotationKind.FreeText) data = data with { Alinhamento = ReadAlinhamento(annot) };
                        data = data with { Flags = Opcional(() => annot.GetPdfObject().GetAsNumber(PdfName.F)?.IntValue()) };
                        // Revisão F1 (E5): NoRotate em página girada — bbox = onde o PDFium desenha (ver `NoRotateDesenhado`).
                        if (NoRotateGirada(data.Flags, data.Kind, frame))
                        {
                            var (l, b, r, tp) = NoRotateDesenhado(data.LeftPt, data.BottomPt, data.RightPt, data.TopPt, frame.Rotation);
                            data = data with { LeftPt = l, BottomPt = b, RightPt = r, TopPt = tp };
                        }
                        // Line/Arrow: o bbox do contrato é o ENVELOPE dos 2 pontos (doc de `LineStartPt`). O /Rect
                        // gravado é maior (margem para a espessura e a ponta da seta do /AP — ver
                        // `SetLineAppearance`; outros programas fazem o mesmo), então o bbox vem do /L — senão o
                        // lift (Read→Remove→Add) inflaria a caixa a cada movimento.
                        if (kind is AnnotationKind.Line or AnnotationKind.Arrow && lineEndpoints is { } le)
                            data = data with
                            {
                                LeftPt = Math.Min(le.Start.XPt, le.End.XPt), RightPt = Math.Max(le.Start.XPt, le.End.XPt),
                                BottomPt = Math.Min(le.Start.YPt, le.End.YPt), TopPt = Math.Max(le.Start.YPt, le.End.YPt),
                            };
                        data = frame.ToDisplayed(data); // rotação 0 = `Translate(−origem)`, bit a bit como antes
                    }
                    catch (Exception ex) when (Malformado(ex)) { continue; } // geometria ilegível: só esta anotação some
                    result.Add(data);
                }
            }
            return result;
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
    }

    /// Revisão F1 (E1): exceções que um dado MALFORMADO de outro programa provoca nas leituras do iText (elemento não
    /// numérico num array, tipo errado, array curto). Usado só em leituras por anotação — nunca engole falha de I/O.
    internal static bool Malformado(Exception ex) =>
        ex is ITextException or InvalidCastException or NullReferenceException or IndexOutOfRangeException
            or ArgumentException or FormatException or OverflowException;

    /// Leitura OPCIONAL de uma anotação: malformada = `null` (perde só este dado, não a anotação nem o documento).
    /// (`T` é o tipo ANULÁVEL lido — `uint?`, `PdfString?`... —, então `default` é `null`.)
    private static T Opcional<T>(Func<T> ler)
    {
        try { return ler(); }
        catch (Exception ex) when (Malformado(ex)) { return default!; }
    }

    public byte[] AddAnnotation(byte[] pdf, AnnotationData annotation)
    {
        // Highlight (Task 2) + Underline/Strikeout (Task 6, Plano 3a) + StickyNote/FreeText (Task 7,
        // Plano 3a) + Ink/Rectangle/Line/Arrow (Task 8, Plano 3a) + ImageStamp (Task 9, Plano 3a — mesma
        // mecânica de bbox/cor/NM/T dos 9 anteriores; só o tipo concreto do iText e a appearance stream
        // custom da imagem mudam, ver BuildAnnotation/bloco de appearance abaixo). Todos os 10 kinds do
        // enum têm implementação agora. Checagem de INPUT pura — não abre o PDF, então fica antes de
        // qualquer coisa que toque iText.
        if (annotation.Kind is not (AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.Strikeout
            or AnnotationKind.StickyNote or AnnotationKind.FreeText
            or AnnotationKind.Ink or AnnotationKind.Rectangle or AnnotationKind.Line or AnnotationKind.Arrow
            or AnnotationKind.ImageStamp))
            throw new NotSupportedException(
                $"AddAnnotation: tipo '{annotation.Kind}' não reconhecido pelo módulo de edição.");

        // Formato do Id: outra checagem de INPUT pura (revisão pós-M11, rodada 2 — item 2a). Só o Id
        // INFORMADO é validado; nulo (= "gerar um GUID") nunca cai aqui.
        if (annotation.Id is not null && string.IsNullOrWhiteSpace(annotation.Id))
            throw new ArgumentException(
                "Id de anotação não pode ser vazio nem conter só espaços.", nameof(annotation));

        // Geometria OBRIGATÓRIA dos 3 kinds novos que carregam pontos próprios (Task 8, Plano 3a) —
        // checagem de INPUT pura, mesmo espírito do Id acima: falha ANTES de tocar o PDF, nunca grava
        // uma anotação degenerada (Ink sem nenhum traço; Line/Arrow sem os 2 pontos que o /L do spec
        // exige). Rectangle não entra aqui — sua geometria inteira já é o bbox Left/Bottom/Right/Top
        // que todo AnnotationData sempre carrega, sem campo extra nenhum (ver BuildAnnotation).
        if (annotation.Kind == AnnotationKind.Ink && (annotation.InkStrokes is null || annotation.InkStrokes.Count == 0))
            throw new ArgumentException("Ink requer InkStrokes com pelo menos 1 traço.", nameof(annotation));
        if (annotation.Kind is AnnotationKind.Line or AnnotationKind.Arrow
            && (annotation.LineStartPt is null || annotation.LineEndPt is null))
            throw new ArgumentException("Line/Arrow requer LineStartPt e LineEndPt.", nameof(annotation));
        // ImageStamp (Task 9, Plano 3a): mesma disciplina — a appearance stream customizada (ver bloco
        // abaixo) não existe sem os bytes da imagem; falha ANTES de tocar o PDF, nunca grava um /Stamp
        // sem nenhuma aparência visual.
        if (annotation.Kind == AnnotationKind.ImageStamp && (annotation.ImageBytes is null || annotation.ImageBytes.Length == 0))
            throw new ArgumentException("ImageStamp requer ImageBytes (os bytes PNG/JPG do carimbo).", nameof(annotation));
        // Orientação do conteúdo (revisão final das páginas giradas): só múltiplos de 90 — checagem de INPUT pura.
        if (annotation.ConteudoRotacaoGraus is { } giro && giro % 90 != 0)
            throw new ArgumentException("ConteudoRotacaoGraus deve ser múltiplo de 90.", nameof(annotation));

        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                ValidatePageIndex(doc, annotation.PageIndex); // ArgumentOutOfRangeException — antes de tocar a página/anotação
                // Unicidade de Id (item 2a): ANTES de qualquer escrita — nunca duplica um /NM existente.
                if (annotation.Id is not null) GuardAgainstDuplicateId(doc, annotation.Id);

                var page = doc.GetPage(annotation.PageIndex + 1); // iText é 1-based; contrato é 0-based
                // Frame EXIBIDO -> espaço do usuário (fix/markup-cropbox): a geometria chega relativa à
                // origem da CropBox (caixas do PDFium, cliques na página renderizada); o iText grava
                // /Rect, /QuadPoints, /InkList e /L no espaço do usuário. ReadAnnotations faz o inverso,
                // então o lift (Read -> Remove -> Add) do App não deriva. Ver `PageFrame`.
                //
                // PÁGINAS GIRADAS (2026-10-13): o contrato é o frame EXIBIDO também em /Rotate 90/180/270 —
                // `DisplayFrame` converte toda a geometria (bbox, Quads, InkStrokes, Line*) para o usuário, e
                // os kinds com conteúdo orientado (FreeText, ImageStamp, StickyNote, Underline/Strikeout) ganham
                // um /AP desenhado EM PÉ no frame exibido (BBox nas dimensões exibidas + /Matrix de rotação —
                // `UprightAppearance`). Rotação 0 segue EXATAMENTE o caminho de antes (pin tests:
                // AnnotationRotationPinTests).
                //
                // CONTEÚDO GIRADO (revisão final): `ConteudoRotacaoGraus` = quanto o conteúdo orientado está girado na
                // tela (a página foi girada DEPOIS de anotar). O /AP é desenhado no frame do CONTEÚDO (BBox com as
                // dimensões em pé do conteúdo) e a /Matrix é a `ContentMatrix` da rotação `apRot = página − conteúdo`
                // — o lift preserva a orientação vista em vez de "desvirar" o conteúdo numa caixa de proporção trocada.
                var frame = PageFrame.Frame(page);
                int contentRot = ContentRotation(annotation);
                int apRot = PageFrame.NormalizeRotation(frame.Rotation - contentRot);
                bool legacy = frame.Rotation == 0 && contentRot == 0; // o caminho de antes, bit a bit (pins)
                // Revisão F1 (E5): NoRotate em página girada — o PDFium desenha o /AP em pé, girado em torno do canto
                // sup.-esq. do /Rect. O bbox exibido é onde ele APARECE; o /Rect sai da conta inversa e o /AP é o
                // "plano" (em pé no espaço do usuário, como na rotação 0): o próprio PDFium o põe em pé na tela.
                bool noRotate = !legacy && NoRotateGirada(annotation.Flags, annotation.Kind, frame);
                bool plano = legacy || noRotate; // /AP sem /Matrix de rotação (ou, na nota, sem /AP: o PDFium gera)
                // CAIXA DE TEXTO que alarga para caber a linha (pedido explícito do App ao criar/editar — ver
                // `AnnotationData.AjustarLarguraAoTexto`): no frame EXIBIDO, antes de qualquer conversão; o crescimento
                // de ALTURA abaixo já mede na largura nova. Sem o pedido nada muda (pins de rotação 0 intactos).
                // v2.23: caixa NOVA abraça o texto (`EncaixarNoTexto`), alargar ancorado no alinhamento, e a altura
                // exata do texto depois da alça de largura (`AjustarAlturaAoTexto`) — tudo no frame do CONTEÚDO.
                if (annotation.Kind == AnnotationKind.FreeText && !noRotate)
                {
                    if (annotation.EncaixarNoTexto)
                        annotation = EncaixarCaixaNoTexto(doc, annotation, contentRot, frame);
                    else if (annotation.AjustarLarguraAoTexto)
                        annotation = AlargarCaixaDeTexto(doc, annotation, contentRot, frame);
                    if (annotation.EncaixarNoTexto || annotation.AjustarAlturaAoTexto)
                        annotation = AlturaExataDoTexto(doc, annotation, contentRot, frame);
                }
                // Revisão (item 5): NoRotate em página girada — o conteúdo aparece EM PÉ na tela (o bbox do contrato é onde
                // aparece), então a altura exata da alça de largura vale direto no frame exibido, sem rotação de conteúdo.
                else if (annotation.Kind == AnnotationKind.FreeText && annotation.AjustarAlturaAoTexto)
                    annotation = AlturaExataDoTexto(doc, annotation, 0, frame);
                Rectangle bbox;
                float[]? quadPoints = null; // null = BuildQuadPoints (rotação 0)
                var displayed = annotation; // geometria no frame EXIBIDO (o contrato), antes da conversão
                if (legacy)
                {
                    var (ox, oy) = PageFrame.DisplayedOrigin(page);
                    annotation = PageFrame.Translate(annotation, ox, oy);
                    bbox = new Rectangle(
                        (float)annotation.LeftPt, (float)annotation.BottomPt,
                        (float)(annotation.RightPt - annotation.LeftPt),
                        (float)(annotation.TopPt - annotation.BottomPt));

                    // CAIXA DE TEXTO (feedback do usuário: "se o texto for muito grande fica cortado"):
                    // cresce a ALTURA da caixa pra caber o texto quebrado na largura dela. Cobre criar/editar/
                    // mover de uma só vez — todos passam por aqui. `bbox` é a MESMA variável usada tanto pro
                    // /Rect da anotação (BuildAnnotation abaixo) quanto pro /AP (bloco FreeText mais abaixo),
                    // então crescer aqui alinha os dois automaticamente.
                    if (annotation.Kind == AnnotationKind.FreeText)
                        bbox = GrowFreeTextBoxToFitText(doc, annotation, bbox, (float)oy);
                }
                else if (noRotate)
                {
                    var u = frame.ToUser(displayed); // onde aparece, no usuário
                    var (l, b, r, tp) = NoRotateRect(u.LeftPt, u.BottomPt, u.RightPt, u.TopPt, frame.Rotation);
                    annotation = u with { LeftPt = l, BottomPt = b, RightPt = r, TopPt = tp };
                    bbox = new Rectangle((float)l, (float)b, (float)(r - l), (float)(tp - b));
                    // Cresce para baixo DO CONTEÚDO (= na tela): o canto de giro (sup.-esq. do /Rect) não se move.
                    if (annotation.Kind == AnnotationKind.FreeText)
                        bbox = GrowFreeTextBoxToFitText(doc, annotation, bbox, float.MinValue);
                }
                else
                {
                    // A caixa de texto cresce PARA BAIXO NA TELA: o crescimento é calculado no frame exibido
                    // (largura exibida; clamp no rodapé exibido, y=0) e só depois a caixa vai ao usuário.
                    if (displayed.Kind == AnnotationKind.FreeText && contentRot != 0)
                        displayed = GrowRotatedFreeText(doc, displayed, contentRot, frame);
                    else if (displayed.Kind == AnnotationKind.FreeText)
                    {
                        var dBox = new Rectangle((float)displayed.LeftPt, (float)displayed.BottomPt,
                            (float)(displayed.RightPt - displayed.LeftPt), (float)(displayed.TopPt - displayed.BottomPt));
                        var grown = GrowFreeTextBoxToFitText(doc, displayed, dBox, 0f);
                        if (!ReferenceEquals(grown, dBox)) displayed = displayed with { BottomPt = grown.GetBottom() };
                    }
                    annotation = frame.ToUser(displayed);
                    bbox = new Rectangle(
                        (float)annotation.LeftPt, (float)annotation.BottomPt,
                        (float)(annotation.RightPt - annotation.LeftPt),
                        (float)(annotation.TopPt - annotation.BottomPt));
                    // /QuadPoints por VÉRTICE (TL,TR,BL,BR EXIBIDOS levados ao usuário) — nunca reconstruídos dos
                    // retângulos normalizados de `ToUser` (que perdem a ordem dos vértices).
                    // Texto girado na tela: na ordem do CONTEÚDO (TL→TR = direção do texto) — é dela que
                    // `ReadAnnotations` relê a orientação.
                    if (displayed.Kind is AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.Strikeout)
                        quadPoints = MarkupQuads(displayed).SelectMany(q => frame.ContentQuadPointsToUser(q, contentRot)).ToArray();
                }

                var markup = BuildAnnotation(annotation, bbox, quadPoints);

                // Sentinela de cor (pós-M7): null -> NENHUM /C escrito (não default para preto). Vale
                // pros 5 kinds: Highlight/Underline/Strikeout usam /C como cor de marcação; StickyNote
                // como cor do ÍCONE; FreeText também recebe aqui (round-trip via ReadColorArgb, que só
                // enxerga /C) — a cor de TEXTO visível de FreeText é escrita separadamente no /DA
                // abaixo, espelhando este mesmo valor (ver bloco FreeText mais abaixo).
                // Revisão F1 (E4): FreeText COM fundo (`FillArgb`) grava o fundo em /C — a semântica do Acrobat/PDFBox
                // (/C = preenchimento da caixa; cor do texto só no /DA). Sem fundo, /C continua o espelho da cor do
                // texto (o que o mPDF grava desde a v2.16 — caixas sem fundo saem byte a byte iguais).
                uint? corC = annotation.Kind == AnnotationKind.FreeText && annotation.FillArgb is { } fundoC ? fundoC : annotation.ColorArgb;
                if (corC is { } argb)
                {
                    var (r, g, b) = ArgbToRgb(argb);
                    markup.SetColor(new DeviceRgb(r, g, b));
                }

                // NM: honra o Id informado pelo chamador (pós-M11/I5 — estabilidade de Id entre
                // chamadas, a Task 7/undo-redo depende disso); gera um GUID só se Id vier nulo.
                markup.SetName(new PdfString(annotation.Id ?? Guid.NewGuid().ToString("N")));
                // Revisão F1 (E5): /F de outro programa (lido em `Flags`) sobrevive ao lift EXATAMENTE — inclusive 0 (o
                // autor a fez não-imprimível de propósito). Sem `Flags`: a anotação NOVA (Id nulo) ou com Id do mPDF
                // (inclusive a relida de um mPDF antigo, que não gravava /F) sai com Print (/F 4) — sem ele Acrobat e cia.
                // a mostram na tela e a PULAM na impressão (PDF 32000 §12.5.3; bug de campo: a caixa branca de cobrir
                // sumia do papel). Outro Id sem /F (anotação de outro programa) continua sem /F: a MESMA regra do reparo
                // (`PareceIdDoMpdf`). Ver `AnnotationData.Flags`.
                if (annotation.Flags is { } flags) markup.SetFlags(flags);
                else if (annotation.Id is null || PareceIdDoMpdf(annotation.Id)) markup.SetFlags(PdfAnnotation.PRINT);
                if (annotation.Content is not null) markup.SetContents(annotation.Content);
                // /T é o campo de autor em anotações de marcação (PdfMarkupAnnotation herda
                // GetTitle/SetTitle de PdfAnnotation) — confirmado via reflexão contra itext.kernel.dll
                // 9.7.0 (não há GetAuthor/SetAuthor dedicado; /T É o autor por definição do spec PDF).
                if (annotation.Author is not null) markup.SetTitle(new PdfString(annotation.Author));

                // FreeText: o /DA e o /AP são montados À MÃO aqui. /DA = `BuildFreeTextDa` (fonte padrão-14,
                // tamanho, e SEMPRE uma cor `r g b rg` — preto explícito quando `ColorArgb` é null), não o
                // `AnnotationDefaultAppearance` do iText (que grava "/Courier-Oblique" para Helvetica itálico —
                // fix round 2). /AP /N = parágrafo do iText Layout num `PdfFormXObject` (`UprightAppearance` em
                // página girada), porque o PDFium não sintetiza o texto do FreeText a partir do /DA. `ReadAnnotations`
                // relê a formatação desse /DA e da fonte do /AP (`WithFreeTextFormat`).
                if (markup is PdfFreeTextAnnotation freeText)
                {
                    // Formatação (v2): tamanho/negrito/itálico/família — default 12pt, Helvetica, preto.
                    float fontSize = annotation.FontSizePt is > 0 ? (float)annotation.FontSizePt.Value : 12f;
                    // Cor: preto quando ausente — o texto TEM que aparecer (diferente do /C do retângulo,
                    // onde `null` = sem cor; aqui `null` = texto preto legível).
                    var (fr, fg, fb) = annotation.ColorArgb is { } c ? ArgbToRgb(c) : ((int)0, (int)0, (int)0);
                    var textColor = new DeviceRgb(fr, fg, fb);

                    // /DA (usado por editores de PDF ao re-editar a caixa, e por `ReadAnnotations` como reserva da
                    // formatação) — fonte-base/tamanho/cor. Fix round 2: escrito à mão com o MESMO nome padrão-14 do
                    // /AP (`StandardFontNameFor`): o `AnnotationDefaultAppearance` do iText 9.7 grava
                    // "/Courier-Oblique" para Helvetica itálico (medido) — a formatação lida de volta viraria Courier.
                    freeText.GetPdfObject().Put(PdfName.DA, new PdfString(BuildFreeTextDa(
                        StandardFontNameFor(annotation.FontFamily, annotation.Bold, annotation.Italic), fontSize, fr, fg, fb)));
                    // v2.23: /Q (alinhamento). Esquerda = padrão do spec = sem /Q (caixas à esquerda saem como antes).
                    if (annotation.Alinhamento is AlinhamentoTexto.Centro or AlinhamentoTexto.Direita)
                        freeText.GetPdfObject().Put(PdfName.Q, new PdfNumber((int)annotation.Alinhamento));

                    // /AP /N (RENDERIZAÇÃO): sem uma appearance stream explícita, o PDFium (motor deste
                    // app) NÃO sintetiza o texto do FreeText a partir do /DA — a caixa saía VAZIA na tela
                    // (bug relatado: "o texto não apareceu"). Desenha o texto dentro do bbox via iText
                    // Layout (quebra de linha automática; recorta o que exceder), fonte-base padrão-14
                    // (o PDFium renderiza as 14 nativas sem embutir — este AddAnnotation abre um
                    // PdfDocument comum, nunca valida PDF/A, então fonte não-embutida é OK aqui).
                    var pdfFont = PdfFontFactory.CreateFont(
                        StandardFontNameFor(annotation.FontFamily, annotation.Bold, annotation.Italic));
                    // Página girada: o texto é posto no frame EXIBIDO (BBox nas dimensões exibidas) e a /Matrix
                    // o gira junto com a página — sai em pé para o leitor (sonda "FreeText V2").
                    var textAppearance = plano ? new PdfFormXObject(bbox) : UprightAppearance(apRot, bbox);
                    using (var layout = new iText.Layout.Canvas(textAppearance, doc))
                    {
                        // Revisão F1 (E4): fundo da caixa (FreeText de outro programa com /C, ou caixa com fundo) —
                        // a BBox inteira, ANTES do texto. Sem `FillArgb` nada é escrito (caixas do mPDF intocadas).
                        if (annotation.FillArgb is { } fundo)
                        {
                            var (br, bg, bb) = ArgbToRgb(fundo);
                            layout.GetPdfCanvas().SaveState().SetFillColor(new DeviceRgb(br, bg, bb))
                                .Rectangle(textAppearance.GetBBox().ToRectangle()).Fill().RestoreState();
                        }
                        layout.Add(new iText.Layout.Element.Paragraph(TextoDaCaixa(annotation.Content))
                            .SetFont(pdfFont)
                            .SetFontSize(fontSize)
                            .SetFontColor(textColor)
                            .SetMargin(0)
                            .SetPadding(2)
                            .SetMultipliedLeading(1.05f)
                            .SetTextAlignment(annotation.Alinhamento switch
                            {
                                AlinhamentoTexto.Centro => iText.Layout.Properties.TextAlignment.CENTER,
                                AlinhamentoTexto.Direita => iText.Layout.Properties.TextAlignment.RIGHT,
                                _ => iText.Layout.Properties.TextAlignment.LEFT,
                            }));
                    }
                    freeText.SetNormalAppearance(textAppearance.GetPdfObject());
                }

                // ImageStamp (Task 9, Plano 3a): a IMAGEM em si é uma appearance stream custom — um
                // PdfFormXObject do TAMANHO DO BBOX (o App já manda o bbox com a proporção certa da
                // imagem, calculada a partir do tamanho natural — ver DocumentViewModel.PlaceStampAtAsync
                // — então preencher o bbox inteiro nunca distorce), com a imagem desenhada dentro via
                // PdfCanvas.AddImageFittedIntoRectangle, gravada como /AP /N via SetNormalAppearance.
                // Confirmado empiricamente (probe project, ver task-9-report.md): o XObject de imagem
                // resultante fica AUTOCONTIDO dentro de /AP/N/Resources/XObject (nenhum recurso extra
                // precisa ser anexado à PÁGINA) e PDFium/qualquer leitor de PDF pinta a partir de /AP/N
                // (nunca precisou de /Name — o ícone padrão que SetIconName grava, nunca usado aqui).
                // ImageDataFactory.Create detecta PNG/JPG automaticamente pelos bytes (magic number) —
                // sem branch por extensão. Falha de decodificação (bytes não são uma imagem válida) sobe
                // como ITextException, capturada pelo catch genérico abaixo (WrapGeneric) — mesmo canal
                // de erro neutro de qualquer outra falha do iText.
                if (markup is PdfStampAnnotation stamp)
                {
                    var imageData = ImageDataFactory.Create(annotation.ImageBytes!);
                    if (plano)
                    {
                        var appearance = new PdfFormXObject(bbox);
                        new PdfCanvas(appearance, doc).AddImageFittedIntoRectangle(imageData, bbox, false);
                        stamp.SetNormalAppearance(appearance.GetPdfObject());
                    }
                    else
                    {
                        // Página girada: imagem posta no frame EXIBIDO + /Matrix de rotação = em pé (sonda "img V2").
                        var appearance = UprightAppearance(apRot, bbox);
                        new PdfCanvas(appearance, doc).AddImageFittedIntoRectangle(imageData, appearance.GetBBox().ToRectangle(), false);
                        stamp.SetNormalAppearance(appearance.GetPdfObject());
                    }
                }

                // StickyNote em página girada: sem /AP o PDFium desenha o ícone no espaço do usuário (gira junto
                // com a página). Damos o MESMO desenho de balão do PDFium, posto em pé no frame exibido. Rotação
                // 0 continua sem /AP (o PDFium gera — pin tests).
                if (!plano && markup is PdfTextAnnotation note)
                {
                    var appearance = UprightAppearance(apRot, bbox);
                    DrawNoteIcon(new PdfCanvas(appearance, doc), appearance.GetBBox().ToRectangle());
                    note.SetNormalAppearance(appearance.GetPdfObject());
                }

                // Underline/Strikeout em página girada: o PDFium gera o /AP a partir do bbox NO ESPAÇO DO USUÁRIO
                // (traço na borda "de baixo" do usuário = um risco vertical ao lado da palavra, com qualquer ordem
                // de vértices — sonda `ul_norm_r90`). Damos o /AP: o traço do PDFium (1 pt; base+1 / meio de cada
                // quad) desenhado no frame exibido. Rotação 0 continua sem /AP (pin tests).
                if (!legacy && displayed.Kind is AnnotationKind.Underline or AnnotationKind.Strikeout)
                {
                    var appearance = UprightAppearance(apRot, bbox);
                    DrawMarkupLines(new PdfCanvas(appearance, doc), displayed, contentRot, annotation.ColorArgb);
                    markup.SetNormalAppearance(appearance.GetPdfObject());
                }

                // Line/Arrow (TODAS as rotações): o iText não gera /AP para /Line e o PDFium não sintetiza — a
                // linha/seta saíam INVISÍVEIS no mPDF mesmo em página normal (medido: 0 px; `AnnotationRotationRender
                // Tests.Line_*`/`Arrow_*` em rotação 0). Desenho geométrico no espaço do usuário (vale para
                // qualquer /Rotate); o /Rect ganha margem para a espessura e a ponta.
                if (markup is PdfLineAnnotation lineAnnot)
                    SetLineAppearance(doc, lineAnnot, annotation);

                // Espessura de traço (Task: StrokeWidthPt, Plano desenho-caixa-revisao). Só os 4 kinds
                // cujo visual é uma BORDA/TRAÇO precisam disto: Highlight/Underline/Strikeout marcam
                // texto (sem contorno); StickyNote/FreeText não têm contorno nesta v1. `SetBorder` mora
                // em `PdfAnnotation` (a raiz de toda a hierarquia, não só `PdfMarkupAnnotation`) —
                // reconciliado empiricamente (ver task-8-report.md): grava `/Border [0 0 W]` (raios de
                // canto 0, sem dash), servindo Ink/Square/Line/Arrow de uma vez sem um caso por kind.
                // REGRA "sem borda" (mesmo espírito do sentinela ColorArgb/FillArgb acima): ColorArgb==
                // null (sem cor no contorno) grava largura 0 — contorno invisível, permite uma caixa só
                // com preenchimento (FillArgb). Caso contrário, StrokeWidthPt ?? default (2pt, const
                // StrokeWidthPt abaixo — legado v1). Confirmado por render PDFium (AddAnnotation_Rectangle_
                // NoBorder_RendersNoOutline): largura 0 já é suficiente para o contorno não aparecer —
                // não foi preciso pular SetBorder.
                if (annotation.Kind is AnnotationKind.Ink or AnnotationKind.Rectangle or AnnotationKind.Line or AnnotationKind.Arrow)
                {
                    float w = annotation.ColorArgb is null ? 0f : (float)(annotation.StrokeWidthPt ?? StrokeWidthPt);
                    markup.SetBorder(new PdfAnnotationBorder(0, 0, w));
                }

                // Preenchimento (fill) do Retângulo — `/IC` (interior color), Task 1 (Plano
                // desenho-caixa-melhorias). Sentinela igual ao ColorArgb/`/C` da borda: FillArgb==null
                // -> NENHUM /IC escrito. Só Kind==Rectangle (o único que carrega este campo no
                // contrato); demais kinds nunca chegam aqui mesmo que FillArgb venha preenchido por
                // engano no caller (contrato documenta "ignorado nos demais" em Contract.cs).
                // `PdfSquareAnnotation.SetInteriorColor` NÃO tem overload `(Color)` no iText 9.7 —
                // só `(PdfArray)` e `(float[])` (confirmado por reflexão contra itext.kernel.dll
                // 9.7.0: GetMethods() de PdfSquareAnnotation lista exatamente essas 2 assinaturas).
                // Usamos `float[]` (mesma aritmética 0..255 -> 0..1 de ArgbToRgb/SetColor acima).
                if (annotation.Kind == AnnotationKind.Rectangle && annotation.FillArgb is { } fillArgb
                    && markup is PdfSquareAnnotation square)
                {
                    var (fr, fg, fb) = ArgbToRgb(fillArgb);
                    square.SetInteriorColor(new float[] { fr / 255f, fg / 255f, fb / 255f });
                }

                page.AddAnnotation(markup);
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        // Revisão F1 (E2): o iText.Layout (medição/desenho do texto da caixa) pode falhar com exceções que NÃO são
        // ITextException em casos-limite de geometria; o lift do App só trata PdfEditingException — nunca vaza crua.
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or IndexOutOfRangeException
            or InvalidCastException)
        { throw new PdfEditingException("Não foi possível processar o PDF.", ex); }
        return output.ToArray();
    }

    /// Revisão F1 (E9) — ver o doc em Contract.cs. 1ª passada só LÊ (nada a fazer = null, sem reescrever o arquivo).
    public byte[]? RegenerarAparenciasAusentes(byte[] pdf)
    {
        try
        {
            using (var probe = new PdfDocument(new PdfReader(new MemoryStream(pdf))))
            {
                if (!LinhasSemAparencia(probe).Any()) return null;
                if (CountSignatures(probe) > 0) return null; // reescrever invalidaria a assinatura
            }
            using var output = new MemoryStream();
            using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(output)))
                foreach (var (line, ends) in LinhasSemAparencia(doc).ToList())
                {
                    var data = new AnnotationData
                    {
                        Kind = IsArrowLine(line) ? AnnotationKind.Arrow : AnnotationKind.Line, PageIndex = 0,
                        ColorArgb = Opcional(() => ReadColorArgb(line)), StrokeWidthPt = Opcional(() => ReadStrokeWidth(line)),
                        LineStartPt = ends.Start, LineEndPt = ends.End,
                    };
                    SetLineAppearance(doc, line, data);
                }
            return output.ToArray();
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        // Revisão F2, fix round 2: anotação/estrutura malformada que escapa do iText como exceção crua = nada a regenerar (o App abre
        // como antes), nunca uma exceção crua na abertura/no lote.
        catch (Exception ex) when (Malformado(ex)) { return null; }
    }

    /// Anotações que imprimem — ver o doc em Contract.cs. Mesma forma de `RegenerarAparenciasAusentes`: a 1ª passada
    /// só LÊ (nada a fazer, ou documento assinado = null, sem reescrever o arquivo).
    public byte[]? RepararImpressaoDasAnotacoes(byte[] pdf)
    {
        try
        {
            int paginas;
            using (var probe = new PdfDocument(new PdfReader(new MemoryStream(pdf))))
            {
                if (!AnotacoesDoMpdfSemImpressao(probe).Any()) return null;
                if (CountSignatures(probe) > 0) return null; // reescrever invalidaria a assinatura
                // /Perms (direitos de uso UR/UR3 do Reader, DocMDP): assinados por quem os emitiu — a reescrita os quebra.
                if (probe.GetCatalog().GetPdfObject().Get(PdfName.Perms) is not null) return null;
                paginas = probe.GetNumberOfPages();
            }
            using var output = new MemoryStream();
            using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(output)))
                foreach (var dict in AnotacoesDoMpdfSemImpressao(doc).ToList())
                    dict.Put(PdfName.F, new PdfNumber(PdfAnnotation.PRINT));
            var reparado = output.ToArray();
            // Conferência do resultado (o App grava/assina estes bytes): reabre com o iText e confere as páginas; na
            // dúvida, null = o chamador usa os bytes originais (o reparo nunca pode estragar um documento).
            using (var confere = new PdfDocument(new PdfReader(new MemoryStream(reparado))))
                if (confere.GetNumberOfPages() != paginas || AnotacoesDoMpdfSemImpressao(confere).Any()) return null;
            return reparado;
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        // Estrutura malformada que escapa do iText como exceção crua = nada a reparar (grava como antes), nunca crua.
        catch (Exception ex) when (Malformado(ex)) { return null; }
    }

    /// Subtipos que o `AddAnnotation` grava (`BuildAnnotation`): só estes são candidatos ao reparo — um Link/Widget/Popup
    /// com /NM em forma de GUID nunca foi do mPDF.
    private static readonly PdfName[] SubtiposDoMpdf =
    {
        PdfName.Highlight, PdfName.Underline, PdfName.StrikeOut, PdfName.Text, PdfName.FreeText,
        PdfName.Ink, PdfName.Square, PdfName.Line, PdfName.Stamp,
    };

    /// `/NM` que o mPDF grava: `Guid.ToString("N")` (editor, Id nulo) ou `Guid.ToString()` = "D" (App: carimbo/imagem,
    /// colar, replicar). Sempre minúsculas; o lift preserva o Id lido, então nenhum outro formato nasce no mPDF.
    /// Regra ÚNICA de "anotação do mPDF" — usada pelo reparo (`RepararImpressaoDasAnotacoes`) e pelo `AddAnnotation`
    /// (quem ganha Print quando não há `Flags`).
    /// LIMITES CONHECIDOS (aceitos): (1) até a v2.16 o mPDF não preservava `/F` no lift, então uma anotação de OUTRO
    /// programa movida/editada nessa época ficou com o /NM dela e sem /F — não é reparada (não tem a forma de GUID);
    /// (2) uma anotação de outro programa SEM /F cujo /NM por acaso é um GUID em minúsculas é tomada como do mPDF e
    /// passa a imprimir.
    internal static bool PareceIdDoMpdf(string id) => NmDoMpdf.IsMatch(id);

    private static readonly System.Text.RegularExpressions.Regex NmDoMpdf = new(
        "^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// Dicionários das anotações sem `/F`, de subtipo do mPDF e com `/NM` de GUID (ver `RepararImpressaoDasAnotacoes`).
    /// Lê o /Annots cru (não `GetAnnotations`, que pularia entradas que o iText não reconhece); entrada malformada é
    /// ignorada.
    private static IEnumerable<PdfDictionary> AnotacoesDoMpdfSemImpressao(PdfDocument doc)
    {
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
        {
            if (Opcional(() => doc.GetPage(p).GetPdfObject().GetAsArray(PdfName.Annots)) is not { } annots) continue;
            for (int i = 0; i < annots.Size(); i++)
            {
                var dict = Opcional(() => annots.GetAsDictionary(i));
                if (dict is null || dict.Get(PdfName.F) is not null) continue;
                if (Opcional(() => dict.GetAsName(PdfName.Subtype)) is not { } subtipo
                    || !SubtiposDoMpdf.Any(s => s.Equals(subtipo))) continue;
                if (Opcional(() => dict.GetAsString(PdfName.NM)?.ToUnicodeString()) is not { } nm || !PareceIdDoMpdf(nm)) continue;
                yield return dict;
            }
        }
    }

    /// Revisão F2, fix round 1 (A1) — ver o doc em Contract.cs (implementação em `DirecaoDoTexto.cs`).
    public int? DirecaoDoTexto(byte[] pdf, int pageIndex, IReadOnlyList<PdfQuad> quads) =>
        mPdf.Editing.DirecaoDoTexto.Ler(pdf, pageIndex, quads);

    /// Revisão F2 (A9) — ver o doc em Contract.cs.
    public bool TemConteudoInterativo(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            {
                if (doc.GetPage(p).GetPdfObject().GetAsArray(PdfName.Annots) is not { } annots) continue;
                for (int i = 0; i < annots.Size(); i++)
                {
                    var subtype = Opcional(() => annots.GetAsDictionary(i)?.GetAsName(PdfName.Subtype));
                    if (subtype is null) continue; // malformada: nada que o leitor desenhe
                    if (!PdfName.Link.Equals(subtype) && !PdfName.Popup.Equals(subtype)) return true;
                }
            }
            return CountSignatures(doc) > 0;
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        catch (Exception ex) when (Malformado(ex)) { throw WrapMalformado(ex); } // Revisão F2, fix round 2: nunca crua (o App não avisa)
    }

    /// Revisão F2 (A3) — ver o doc em Contract.cs.
    public AnnotationData MapearParaOutraVersao(byte[] pdfOrigem, byte[] pdfDestino, AnnotationData a)
    {
        ArgumentNullException.ThrowIfNull(a);
        try
        {
            // Fix round 1 (A3): a página de `a.PageIndex` no destino só é "a mesma" se for o MESMO objeto da página da
            // origem (número + geração da referência indireta do dicionário). RotatePages/MovePage/DeletePages/
            // InsertPages/AddAnnotation reescrevem em modo stamping e preservam esses números; página nova ganha número
            // novo (IdentidadeDaPaginaTests). Outra página no índice (mover, excluir, inserir antes) = sem mapeamento.
            (DisplayFrame Frame, int Num, int Gen)? PaginaDe(byte[] pdf)
            {
                using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
                if (a.PageIndex < 0 || a.PageIndex >= doc.GetNumberOfPages()) return null;
                var page = doc.GetPage(a.PageIndex + 1);
                var r = page.GetPdfObject().GetIndirectReference();
                return r is null ? null : (PageFrame.Frame(page), r.GetObjNumber(), r.GetGenNumber());
            }
            if (PaginaDe(pdfOrigem) is not { } o || PaginaDe(pdfDestino) is not { } n) return a;
            if (o.Num != n.Num || o.Gen != n.Gen) return a; // outra página no mesmo índice
            var (antes, depois) = (o.Frame, n.Frame);
            if (antes == depois) return a;
            var mapeada = depois.ToDisplayed(antes.ToUser(a));
            bool orientada = a.Kind is AnnotationKind.FreeText or AnnotationKind.ImageStamp or AnnotationKind.StickyNote
                or AnnotationKind.Underline or AnnotationKind.Strikeout;
            bool noRotate = a.Flags is { } f && (f & PdfAnnotation.NO_ROTATE) != 0;
            if (!orientada || noRotate || antes.Rotation == depois.Rotation) return mapeada;
            int giro = (((a.ConteudoRotacaoGraus ?? 0) + depois.Rotation - antes.Rotation) % 360 + 360) % 360;
            return mapeada with { ConteudoRotacaoGraus = giro == 0 ? null : giro };
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        catch (Exception ex) when (Malformado(ex)) { return a; } // Revisão F2, fix round 2: frames ilegíveis = sem mapeamento (como antes da F2)
    }

    /// `/Line` sem /AP /N e com /L legível (a malformada fica como está: não há o que desenhar).
    private static IEnumerable<(PdfLineAnnotation Line, (PdfPoint Start, PdfPoint End) Ends)> LinhasSemAparencia(PdfDocument doc)
    {
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            foreach (var annot in doc.GetPage(p).GetAnnotations())
            {
                if (annot is not PdfLineAnnotation line) continue;
                if (Opcional(() => line.GetPdfObject().GetAsDictionary(PdfName.AP)?.Get(PdfName.N)) is not null) continue;
                if (Opcional(() => ReadLineEndpoints(line)) is { } ends) yield return (line, ends);
            }
    }

    public byte[] RemoveAnnotation(byte[] pdf, string annotationId)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        bool removed = false;
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);

                // Remove EXATAMENTE 1 (item 2b, revisão pós-M11 rodada 2): para no primeiro /NM que
                // bater — nunca "remove todas as que baterem". AddAnnotation garante Id único por
                // construção (GuardAgainstDuplicateId), então duplicidade só pode vir de um PDF de
                // origem EXTERNA (residual, não testável sem um fixture com /NM duplicado plantado à
                // mão — documentado em vez de fabricado; ver task-2-report.md).
                for (int pageNumber = 1; pageNumber <= doc.GetNumberOfPages() && !removed; pageNumber++)
                {
                    var page = doc.GetPage(pageNumber);
                    // .ToList(): materializa antes de remover — GetAnnotations() é apoiada no
                    // /Annots vivo da página, mutar durante o foreach quebraria a enumeração.
                    foreach (var annot in page.GetAnnotations().ToList())
                    {
                        if (annot.GetName()?.ToUnicodeString() == annotationId)
                        {
                            page.RemoveAnnotation(annot);
                            removed = true;
                            break;
                        }
                    }
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        if (!removed)
            throw new InvalidOperationException($"Anotação '{annotationId}' não encontrada no PDF.");
        return output.ToArray();
    }

    /// `// HIPÓTESE:` reconciliada por reflexão contra itext.forms.dll 9.7.0 (ver task-5-report.md):
    /// `PdfAcroForm.RemoveField(string)` remove o campo E o(s) widget(s) associado(s) da(s) página(s)
    /// de uma vez — confirmado empiricamente contra fixture-carimbo.pdf (1 assinatura PAdES real): a
    /// contagem de anotações da página cai de 1 para 0 no mesmo passo, sem precisar iterar
    /// `page.GetAnnotations()` à mão feito RemoveAnnotation acima. Só os nomes que `SignatureUtil`
    /// enxerga (campos `/FT /Sig`) são removidos — outros campos de formulário (texto, checkbox etc.),
    /// se algum dia existirem no PDF, nunca são tocados por este laço.
    public byte[] StripSignatures(byte[] pdf)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                var signatureNames = new SignatureUtil(doc).GetSignatureNames();
                if (signatureNames.Count > 0)
                {
                    // AcroForm SEMPRE existe se há >=1 assinatura (é onde o campo /FT /Sig mora) — o
                    // `?.` é defesa em profundidade, não uma hipótese de que possa ser nulo aqui.
                    var acroForm = PdfAcroForm.GetAcroForm(doc, false);
                    foreach (var name in signatureNames)
                        acroForm?.RemoveField(name);
                }
                // Doc sem assinatura: laço acima nunca roda — no-op por construção, mas o documento
                // ainda passa pelo ciclo PdfReader->PdfWriter (reescrita equivalente), então mesmo aqui
                // devolvemos um PDF válido reprocessado, nunca os bytes originais intocados.
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    // --- Task 2 (Plano 3b): motor de organização de páginas -------------------------------------
    // Decisões de contrato (extensão de IPdfEditor, índices 0-based, gate por operação) registradas
    // no XML doc de IPdfEditor em Contract.cs — não repetidas aqui.

    /// `// HIPÓTESE:` do brief — `PdfPage.SetRotation`/`GetRotation` — reconciliada por sonda
    /// empírica (probe project isolado, mesmo método da Task 8/9 do Plano 3a; ver task-2-report.md,
    /// Plano 3b): `SetRotation(int)` é ABSOLUTO, NÃO aditivo — chamar `SetRotation(90)` duas vezes
    /// seguidas (em 2 saves separados) grava `/Rotate 90` as DUAS vezes, nunca 180. Por isso este
    /// método LÊ a rotação existente antes de escrever — a que o PDFium EXIBE (`PageFrame.Rotation`, regra do
    /// PDFium sobre o /Rotate cru, já em 0/90/180/270), não o `GetRotation()` do iText —, soma `degreesClockwise`
    /// e grava `% 360` — uma rotação dupla de 90+90 (2 chamadas separadas a RotatePages) dá 180,
    /// confirmado empiricamente e coberto por teste (RotatePages_DoubleRotate90Plus90_Is180).
    public byte[] RotatePages(byte[] pdf, IReadOnlyList<int> pageIndexes, int degreesClockwise)
    {
        // Checagem de INPUT pura (não abre o PDF) — só 90/180/270 são ângulos válidos (mesmo
        // espírito de AddAnnotation.Kind).
        if (degreesClockwise is not (90 or 180 or 270))
            throw new ArgumentException(
                $"Ângulo de rotação inválido: {degreesClockwise}. Use 90, 180 ou 270 graus.",
                nameof(degreesClockwise));

        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                // Duplicatas em pageIndexes contam 1 vez só (mesmo raciocínio de DeletePages abaixo):
                // sem Distinct(), [0,0] giraria a página 0 DUAS vezes na mesma chamada — 90+90=180 em
                // vez dos 90 esperados de "girar a página 0 uma vez" (coberto por teste,
                // RotatePages_DuplicateIndexes_RotatesOnce).
                var distinct = pageIndexes.Distinct().ToList();
                // TODOS os índices validados ANTES de mutar QUALQUER página — nunca gira metade da
                // lista e falha na outra metade a meio caminho.
                foreach (var idx in distinct) ValidatePageIndex(doc, idx);

                foreach (var idx in distinct)
                {
                    var page = doc.GetPage(idx + 1); // iText é 1-based; contrato é 0-based
                    // Fix round 1 (páginas giradas): parte da rotação que o PDFium EXIBE (`PageFrame.Rotation`,
                    // regra do PDFium sobre o /Rotate cru) — com /Rotate fora de múltiplo de 90 o `% 360` do
                    // iText partia de outro valor (−135 exibe 270, mas GetRotation() dá 225 -> 225+90 = 315,
                    // que o PDFium ainda exibe como 270). Múltiplos de 90: idêntico ao de antes.
                    int existing = PageFrame.Rotation(page);
                    page.SetRotation((existing + degreesClockwise) % 360);
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// Limite de profundidade de recursão de `BuildOutlineNode` (revisão pós-Task 5, Important): o
    /// escritório abre PDFs de origem EXTERNA diariamente — um `/Outlines` FORJADO (ex.: `/First` de um
    /// nó filho apontando de volta pra um dicionário ANCESTRAL) poderia produzir um grafo cíclico que
    /// `BuildOutlineNode` percorreria pra sempre; mesmo sem ciclo, uma cadeia aninhada simplesmente MUITO
    /// funda (construível de propósito, sem precisar de ciclo nenhum) já basta pra estourar a pilha.
    /// `StackOverflowException` NÃO é capturável em .NET — derrubaria o PROCESSO inteiro, sem chance de
    /// notificar o usuário (diferente de toda outra defesa deste módulo, que sempre devolve um valor
    /// neutro ou lança uma exceção CAPTURÁVEL). 64 é generoso pra qualquer sumário real (a fixture de
    /// teste tem 3 níveis; nenhum documento de uso comum passa de uma dezena). Além do limite,
    /// `BuildOutlineNode` PARA de descender e devolve o nó COM `Children` vazio — nunca lança, nunca
    /// derruba a leitura da árvore JÁ construída até aquele ponto (mesmo espírito de `ResolvePageIndex`
    /// devolvendo `null` em vez de propagar uma falha isolada). Testado via
    /// `ReadOutline_DeeplyNestedOutline_StopsDescendingAtMaxDepth` (fixture com 100 níveis reais, gerada
    /// 1x via PoC — prova o CAMINHO DE RECURSÃO de verdade, não só a função de decisão isolada).
    private const int MaxOutlineDepth = 64;

    /// Sumário/bookmarks (Task 5, Plano 3b — ver HIPÓTESE/RESOLUÇÃO DE DESTINO em Contract.cs):
    /// leitura pura, sem gate de assinatura. `GetOutlines(false)` devolve a raiz VIRTUAL da árvore
    /// (achado empírico: `null` quando o documento não tem `/Outlines` nenhum — nunca uma raiz vazia)
    /// — só os FILHOS dela viram o `IReadOnlyList<OutlineNode>` de topo devolvido aqui.
    public IReadOnlyList<OutlineNode> ReadOutline(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            var root = doc.GetOutlines(false);
            if (root is null) return Array.Empty<OutlineNode>();
            var names = doc.GetCatalog().GetNameTree(PdfName.Dests);
            return root.GetAllChildren().Select(child => BuildOutlineNode(child, doc, names, depth: 0)).ToArray();
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
    }

    /// `depth` — profundidade do nó ATUAL (0 = filho direto da raiz virtual). Ver `MaxOutlineDepth`
    /// acima: em `depth >= MaxOutlineDepth`, este nó ainda é construído normalmente (título/página
    /// resolvidos), só `Children` é forçado vazio SEM consultar `GetAllChildren()` de novo — é isso que
    /// quebra a recursão (nunca chega a chamar `BuildOutlineNode` numa profundidade 65).
    private static OutlineNode BuildOutlineNode(PdfOutline outline, PdfDocument doc, IPdfNameTreeAccess names, int depth)
    {
        var children = depth >= MaxOutlineDepth
            ? Array.Empty<OutlineNode>()
            : outline.GetAllChildren().Select(child => BuildOutlineNode(child, doc, names, depth + 1)).ToArray();
        return new OutlineNode(outline.GetTitle() ?? string.Empty, ResolvePageIndex(outline, doc, names), children);
    }

    /// `null` (sem página) por TRÊS causas colapsadas de propósito — ver doc XML de `OutlineNode.
    /// PageIndex` em Contract.cs: (1) `GetDestination()` nulo — nó organizacional puro, sem `/Dest`/
    /// `/A`; (2) `GetDestination()` presente mas `GetDestinationPage` não resolve pra um `PdfDictionary`
    /// que `doc.GetPage`/`GetPageNumber` reconhece — destino nomeado sem entrada na árvore `/Dests`, ou
    /// qualquer outra forma de destino quebrado/inesperado; (3) a resolução LANÇA (`doc.GetPage(dict)`
    /// contra um dicionário que não é uma página válida do documento — cenário nunca observado na sonda
    /// empírica com `DeletePages`, ver task-5-report.md, mas defesa em profundidade contra um PDF de
    /// origem EXTERNA com outline malformado). Nunca deixa a exceção subir — um bookmark isolado
    /// quebrado não pode derrubar a leitura da árvore inteira, mesmo espírito de `MapKind` devolvendo
    /// `null` pra um subtype de anotação não suportado em `ReadAnnotations`.
    private static int? ResolvePageIndex(PdfOutline outline, PdfDocument doc, IPdfNameTreeAccess names)
    {
        var destination = outline.GetDestination();
        if (destination is null) return null;
        try
        {
            if (destination.GetDestinationPage(names) is not PdfDictionary pageDict) return null;
            var page = doc.GetPage(pageDict);
            int pageNumber = doc.GetPageNumber(page);
            return pageNumber > 0 ? pageNumber - 1 : null;
        }
        catch (ITextException) { return null; }
    }

    public byte[] DeletePages(byte[] pdf, IReadOnlyList<int> pageIndexes)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                foreach (var idx in pageIndexes) ValidatePageIndex(doc, idx);

                // Duplicatas em pageIndexes contam 1 vez só pro "excluir todas" E pra remoção em si
                // (remover o mesmo número 2x lançaria na 2ª tentativa).
                var distinct = pageIndexes.Distinct().ToList();
                if (distinct.Count == doc.GetNumberOfPages())
                    throw new ArgumentException(
                        "Não é possível excluir todas as páginas do documento.", nameof(pageIndexes));

                // Ordem DESCENDENTE (maior índice primeiro): `RemovePage(int)` é por número 1-based;
                // remover um número menor primeiro desloraria os números maiores AINDA não
                // removidos (a página que era #5 vira #4 depois de remover a #2) — descendente evita
                // o deslocamento por construção, sem precisar recalcular nada (confirmado
                // empiricamente, ver task-2-report.md).
                foreach (var idx in distinct.OrderByDescending(i => i))
                    doc.RemovePage(idx + 1);
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// `// HIPÓTESE:` do brief não indicava a API — reconciliada por sonda empírica (probe project
    /// isolado): `PdfDocument.MovePage(int pageNumberFrom, int insertBeforePosition)` EXISTE
    /// (1-based nos 2 argumentos), mas `insertBeforePosition` é medido na numeração ORIGINAL
    /// (pré-remoção) do documento, não na posição FINAL 0-based que este contrato promete. Fórmula
    /// reconciliada empiricamente (testada contra ~10 combinações from/to num doc de 5 páginas,
    /// incluindo mover para o início/fim e o caso `fromIndex==toIndex` como no-op): para pousar a
    /// página exatamente no índice 0-based `toIndex` desejado, o argumento nativo é `toIndex+1`
    /// quando `toIndex &lt;= fromIndex`, ou `toIndex+2` quando `toIndex &gt; fromIndex` (mover para
    /// frente desloca os itens intermediários 1 posição pra trás depois que a origem sai do lugar).
    public byte[] MovePage(byte[] pdf, int fromIndex, int toIndex)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                ValidatePageIndex(doc, fromIndex);
                ValidatePageIndex(doc, toIndex);

                int from1 = fromIndex + 1;
                int to1 = toIndex <= fromIndex ? toIndex + 1 : toIndex + 2;
                doc.MovePage(from1, to1);
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// SEM gate (política única com MergeDocuments/SplitByRanges — ver decisão em Contract.cs,
    /// revisada pela Opus review pós-Task 2: a versão original dava gate a ExtractPages com uma
    /// justificativa de "pluralidade de entradas" que não resistiu à comparação com SplitByRanges,
    /// que também recebe 1 único `pdf` e nunca teve gate). Aceita fonte assinada de propósito —
    /// `HasSignatures(resultado) == false` é assertado por teste
    /// (ExtractPages_FromSignedDocument_ProducesUnsignedResult), com o mesmo mecanismo de rede de
    /// segurança defensiva (`StripSignatures` no resultado) que MergeDocuments já usava.
    public byte[] ExtractPages(byte[] pdf, IReadOnlyList<int> pageIndexes)
    {
        // Checagem de INPUT pura (não abre o PDF) — lista vazia não é um pedido de extração válido.
        if (pageIndexes.Count == 0)
            throw new ArgumentException("ExtractPages requer ao menos 1 índice de página.", nameof(pageIndexes));

        // C1 (revisão final pré-merge, Plano 3b): `CopyPagesTo` copia a APARÊNCIA do carimbo de
        // assinatura (o widget visual /AP na página) mas NUNCA o `/AcroForm`/campo `/FT /Sig` que o
        // sustenta (achado empírico, ver XML doc de MergeDocuments abaixo — mesmo mecanismo) — o
        // `StripSignatures(output...)` no FIM deste método (rede de segurança "defensiva") já não
        // encontra NADA pra remover depois da cópia (`SignatureUtil` vê 0 campos no destino), então o
        // carimbo "Assinado digitalmente por…" sobrevive na página copiada, pixel-idêntico ao original,
        // enquanto `HasSignatures(resultado) == false` mente sobre isso — medido: 0 px de diferença
        // entre o render do resultado e o render do original ANTES deste fix, texto do carimbo intacto.
        // Fix: `StripSignatures` na ORIGEM, ANTES de copiar — `PdfAcroForm.RemoveField` remove o campo
        // E o widget associado NA MESMA chamada (ver XML doc de StripSignatures), então a página que
        // `CopyPagesTo` copia já sai sem o carimbo. `HasSignatures` primeiro evita o custo de um 2º
        // PdfReader->PdfWriter em todo documento NÃO assinado (o caso comum).
        var source = HasSignatures(pdf) ? StripSignatures(pdf) : pdf;

        using var input = new MemoryStream(source);
        using var output = new MemoryStream();
        try
        {
            // `srcDoc` só precisa de PdfReader (nunca é reescrito — "original untouched" é uma
            // consequência estrutural de nunca abrir um PdfWriter sobre ele, não uma checagem extra).
            using (var srcDoc = new PdfDocument(new PdfReader(input)))
            {
                foreach (var idx in pageIndexes) ValidatePageIndex(srcDoc, idx);

                using (var destDoc = new PdfDocument(new PdfWriter(output)))
                {
                    // `// HIPÓTESE:` iText copyPagesTo — reconciliada por sonda empírica:
                    // `PdfDocument.CopyPagesTo(IList<int>, PdfDocument)` copia na ORDEM EXATA da
                    // lista dada (não reordena por número crescente) — permite ExtractPages devolver
                    // as páginas fora de ordem se o chamador pedir assim.
                    var pageNumbers = pageIndexes.Select(i => i + 1).ToList();
                    srcDoc.CopyPagesTo(pageNumbers, destDoc);
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return StripSignatures(output.ToArray()); // rede de segurança defensiva (ver Contract.cs)
    }

    // Plano 25 (IMPOSIÇÃO): compõe um PDF novo — cada folha vira uma página, com as páginas-fonte
    // colocadas como XObjects nos retângulos/rotações que o App calculou (motor de imposição). Mesmo
    // padrão de doc-building de ExtractPages/Merge (PdfReader->PdfWriter, StripSignatures defensivo).
    public byte[] ImporEmFolhas(byte[] pdf, IReadOnlyList<ColocacaoFolha> colocacoes, double folhaLarguraPt, double folhaAlturaPt)
    {
        if (colocacoes.Count == 0)
            throw new ArgumentException("ImporEmFolhas requer ao menos 1 colocação.", nameof(colocacoes));
        if (folhaLarguraPt <= 0 || folhaAlturaPt <= 0)
            throw new ArgumentException("Tamanho de folha inválido (largura/altura devem ser > 0).");

        var source = HasSignatures(pdf) ? StripSignatures(pdf) : pdf;
        using var input = new MemoryStream(source);
        using var output = new MemoryStream();
        try
        {
            using (var srcDoc = new PdfDocument(new PdfReader(input)))
            {
                int origem = srcDoc.GetNumberOfPages();
                int folhas = 0;
                foreach (var c in colocacoes)
                {
                    if (c.PaginaFonte >= origem)
                        throw new ArgumentException($"Página-fonte {c.PaginaFonte} fora do documento (tem {origem} páginas).");
                    if (c.Folha + 1 > folhas) folhas = c.Folha + 1;
                }

                using (var destDoc = new PdfDocument(new PdfWriter(output)))
                {
                    var tamanho = new PageSize((float)folhaLarguraPt, (float)folhaAlturaPt);
                    var cache = new Dictionary<int, PdfFormXObject>();
                    for (int f = 0; f < folhas; f++)
                    {
                        var page = destDoc.AddNewPage(tamanho);
                        var canvas = new PdfCanvas(page);
                        foreach (var c in colocacoes)
                        {
                            if (c.Folha != f || c.PaginaFonte < 0 || c.LarguraPt <= 0 || c.AlturaPt <= 0) continue;
                            if (!cache.TryGetValue(c.PaginaFonte, out var xobj))
                            {
                                xobj = srcDoc.GetPage(c.PaginaFonte + 1).CopyAsFormXObject(destDoc);
                                cache[c.PaginaFonte] = xobj;
                            }
                            var frame = PageFrame.Frame(srcDoc.GetPage(c.PaginaFonte + 1));
                            // Revisão F1 (E8): TODAS as rotações pela caixa EXIBIDA (CropBox ∩ MediaBox, o que o App
                            // mediu). A rotação 0 usava `xobj.GetBBox()` (CropBox crua): CropBox maior que a MediaBox
                            // saía encolhida e fora do slot. Com CropBox ⊆ MediaBox a matriz é a mesma de antes (pin
                            // ImposicaoCropBoxTests.CropDentroDaMedia_MatrizIgualAAntes).
                            var m = MatrizImposicaoExibida(frame, c, folhaAlturaPt);
                            canvas.AddXObjectWithTransformationMatrix(xobj, m[0], m[1], m[2], m[3], m[4], m[5]);
                        }
                    }
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return StripSignatures(output.ToArray());
    }

    /// Páginas giradas (Task 6): `CopyAsFormXObject` copia o conteúdo no espaço do usuário NÃO-rotacionado e
    /// descarta o /Rotate, mas o App calcula a imposição com os tamanhos EXIBIDOS do PDFium (já girados). Compõe
    /// usuário→exibido (`DisplayFrame.ToDisplayed`, conteúdo fica em pé numa caixa exibida [0 0 DW DH]) com a
    /// matriz de imposição dessa caixa — a página cai na folha exatamente como é exibida. Rotação 0 (revisão F1/E8):
    /// `UserToDisplayedMatrix` é a translação −origem da caixa exibida — mesmo resultado da fórmula antiga com a bbox
    /// do XObject quando CropBox ⊆ MediaBox.
    private static float[] MatrizImposicaoExibida(DisplayFrame f, ColocacaoFolha c, double folhaAlturaPt)
    {
        var r = f.UserToDisplayedMatrix(); // usuário absoluto → exibido, [a b c d e f] (a álgebra de `ToDisplayed`)
        var i = MatrizImposicao(0, 0, f.DisplayedWidth, f.DisplayedHeight, c, folhaAlturaPt);
        // Composição "primeiro r, depois i" (vetor-linha do PDF: r × i).
        return
        [
            (float)(r[0] * i[0] + r[1] * i[2]), (float)(r[0] * i[1] + r[1] * i[3]),
            (float)(r[2] * i[0] + r[3] * i[2]), (float)(r[2] * i[1] + r[3] * i[3]),
            (float)(r[4] * i[0] + r[5] * i[2] + i[4]), (float)(r[4] * i[1] + r[5] * i[3] + i[5]),
        ];
    }

    /// Matriz [a b c d e f] que mapeia a caixa (bx,by,sw,sh) no retângulo destino, com rotação HORÁRIA, convertendo a
    /// origem topo-esquerda (Y p/ baixo) da imposição para a origem inferior-esquerda (Y p/ cima) do PDF. Proporção
    /// preservada pela imposição (s = destino/lado-correto).
    private static double[] MatrizImposicao(double bx, double by, double sw, double sh, ColocacaoFolha c, double folhaAlturaPt)
    {
        double dx = c.XPt;                                 // borda ESQUERDA do destino
        double dy = folhaAlturaPt - (c.YPt + c.AlturaPt);  // borda INFERIOR do destino (converte Y p/ cima)
        double s = (c.Rotacao is 90 or 270) ? c.LarguraPt / sh : c.LarguraPt / sw;

        return c.Rotacao switch
        {
            90  => [0, (-s), s, 0, (dx - s * by), (dy + s * sw + s * bx)],
            180 => [(-s), 0, 0, (-s), (dx + s * sw + s * bx), (dy + s * sh + s * by)],
            270 => [0, s, (-s), 0, (dx + s * sh + s * by), (dy - s * bx)],
            _   => [s, 0, 0, s, (dx - s * bx), (dy - s * by)],
        };
    }

    public byte[] InsertPages(byte[] pdf, byte[] source, int atIndex)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var targetDoc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(targetDoc); // gate no ALVO só (ver decisão em Contract.cs)
                ValidateInsertionIndex(targetDoc, atIndex);

                // SEM guard na origem, DE PROPÓSITO: inserir páginas de um PDF assinado é uma
                // LEITURA da origem (nunca uma edição dela) — só o alvo precisa estar livre de
                // assinatura. Coberto por teste (InsertPages_SignedSource_Works). C1 (revisão final
                // pré-merge): mesmo mecanismo de ExtractPages acima — `StripSignatures` na ORIGEM
                // ANTES de copiar, pra que o widget visual do carimbo não sobreviva órfão no ALVO
                // (o alvo em si nunca teve assinatura — `GuardAgainstSignedDocument` acima já garante
                // isso — então não há "resultado" pra passar por StripSignatures depois; só a ORIGEM
                // precisa do tratamento).
                var sourceBytes = HasSignatures(source) ? StripSignatures(source) : source;
                using var sourceInput = new MemoryStream(sourceBytes);
                using (var sourceDoc = new PdfDocument(new PdfReader(sourceInput)))
                {
                    // `// HIPÓTESE:` iText copyPagesTo com posição de inserção — reconciliada por
                    // sonda empírica: o overload de 3 argumentos `CopyPagesTo(IList<int>, PdfDocument,
                    // int insertBeforePage)` insere ANTES da página 1-based `insertBeforePage` do
                    // documento ALVO — `atIndex+1` direto (sem o ajuste que MovePage precisou, porque
                    // aqui não há remoção prévia deslocando nada: é inserção pura). `insertBeforePage
                    // == pageCount+1` insere no FIM, testado e funciona sem caso especial.
                    var pageNumbers = Enumerable.Range(1, sourceDoc.GetNumberOfPages()).ToList();
                    sourceDoc.CopyPagesTo(pageNumbers, targetDoc, atIndex + 1);
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// SEM gate (ver decisão em Contract.cs) — aceita fontes assinadas de propósito. Empírico
    /// (probe project isolado, ver task-2-report.md): `PdfMerger.Merge(PdfDocument, int, int)` NÃO
    /// preserva o AcroForm/campo de assinatura da fonte — testado com fixture-carimbo (1 assinatura
    /// PAdES real de verdade) como uma das entradas: o resultado mesclado sai SEM AcroForm nenhum
    /// (`SignatureUtil` já vê 0 assinaturas logo após o merge, nenhum passo extra necessário) — mas
    /// (C1, revisão final pré-merge — achado que a v1 acima NÃO tinha: medido por render-diff, não só
    /// por `SignatureUtil`) o WIDGET visual (a aparência do carimbo "Assinado digitalmente por…")
    /// sobrevive como anotação órfã/inerte na página, pixel-idêntico ao original — não é cosmético
    /// inofensivo, é o pior caso possível pra um escritório que gera um PDF "sem assinatura" que ainda
    /// PARECE assinado. Fix: `StripSignatures` PER FONTE, antes de `merger.Merge` — mesmo mecanismo de
    /// `ExtractPages`/`InsertPages` acima (remove o campo E o widget associado numa única chamada, ver
    /// XML doc de `StripSignatures`), então o widget nunca chega a ser copiado. O resultado ainda passa
    /// por `StripSignatures` como REDE DE SEGURANÇA defensiva antes de retornar (agora genuinamente
    /// no-op, já que nenhuma fonte assinada sobrevive até aqui) — garante o invariante
    /// `HasSignatures(MergeDocuments(...)) == false` mesmo se uma versão futura do iText passar a
    /// preservar o AcroForm da fonte.
    public byte[] MergeDocuments(IReadOnlyList<byte[]> pdfs)
    {
        // Checagem de INPUT pura (não abre nenhum PDF) — lista vazia não produz um documento válido.
        if (pdfs.Count == 0)
            throw new ArgumentException("MergeDocuments requer ao menos 1 documento.", nameof(pdfs));

        using var output = new MemoryStream();
        try
        {
            using (var destDoc = new PdfDocument(new PdfWriter(output)))
            {
                var merger = new PdfMerger(destDoc);
                foreach (var pdf in pdfs)
                {
                    var sourceBytes = HasSignatures(pdf) ? StripSignatures(pdf) : pdf;
                    using var srcInput = new MemoryStream(sourceBytes);
                    using var srcDoc = new PdfDocument(new PdfReader(srcInput));
                    merger.Merge(srcDoc, 1, srcDoc.GetNumberOfPages());
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return StripSignatures(output.ToArray()); // rede de segurança defensiva (ver XML doc acima)
    }

    /// SEM gate (política única com ExtractPages/MergeDocuments — ver decisão em Contract.cs) —
    /// leitura pura, `pdf` nunca é reescrito, mesmo se estiver assinado (só abre `srcDoc` com
    /// PdfReader, nunca com um PdfWriter por cima dele); `HasSignatures` de CADA saída `== false` é
    /// assertado por teste (SplitByRanges_FromSignedDocument_ProducesUnsignedResults), com o mesmo
    /// mecanismo de rede de segurança defensiva (`StripSignatures`) que MergeDocuments/ExtractPages
    /// já usam.
    public IReadOnlyList<byte[]> SplitByRanges(byte[] pdf, IReadOnlyList<(int from, int to)> ranges)
    {
        var results = new List<byte[]>();
        try
        {
            // C1 (revisão final pré-merge): mesmo mecanismo de ExtractPages/MergeDocuments/InsertPages
            // acima — `StripSignatures` na ORIGEM ANTES de copiar QUALQUER range, pra que o widget
            // visual do carimbo não sobreviva órfão em NENHUMA das partes geradas (1 strip serve todos
            // os ranges, já que é a MESMA origem pra todos eles).
            var source = HasSignatures(pdf) ? StripSignatures(pdf) : pdf;
            using var srcInput = new MemoryStream(source);
            using (var srcDoc = new PdfDocument(new PdfReader(srcInput)))
            {
                // TODOS os ranges validados (índices + `to >= from`) ANTES de construir QUALQUER
                // saída — um range inválido no MEIO da lista nunca deixa resultados parciais no
                // `IReadOnlyList` devolvido (mesmo espírito de RotatePages validar todos os índices
                // antes de girar qualquer página).
                foreach (var (from, to) in ranges)
                {
                    ValidatePageIndex(srcDoc, from);
                    ValidatePageIndex(srcDoc, to);
                    if (to < from)
                        throw new ArgumentException(
                            $"Intervalo inválido: fim ({to}) antes do início ({from}).", nameof(ranges));
                }

                foreach (var (from, to) in ranges)
                {
                    using var output = new MemoryStream();
                    using (var destDoc = new PdfDocument(new PdfWriter(output)))
                    {
                        // `// HIPÓTESE:` iText copyPagesTo por intervalo — reconciliada por sonda
                        // empírica: `CopyPagesTo(int pageFrom, int pageTo, PdfDocument)` (1-based,
                        // INCLUSIVO nos 2 extremos) copia o intervalo inteiro numa chamada.
                        srcDoc.CopyPagesTo(from + 1, to + 1, destDoc);
                    }
                    results.Add(StripSignatures(output.ToArray())); // rede de segurança defensiva
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return results;
    }

    /// Defesa em profundidade (revisão pós-M11): a Task 5 vai adicionar o mesmo gate na camada de
    /// App, mas o módulo de edição não deve confiar que todo chamador presente e futuro sempre checa
    /// antes de editar. Reutiliza o `doc` JÁ aberto (evita abrir o PDF 2x por chamada). Tipo dedicado
    /// (revisão pós-M11, rodada 2 — item 1): `PdfSignedDocumentException`, não mais a
    /// `InvalidOperationException` genérica — a Task 5 precisa capturar ESTE caso especificamente
    /// (para oferecer "Editar uma cópia") sem confundir com outras causas de InvalidOperationException.
    internal static void GuardAgainstSignedDocument(PdfDocument doc)
    {
        if (CountSignatures(doc) > 0)
            throw new PdfSignedDocumentException(
                "Documento contém assinaturas — edição bloqueada (spec §5.2). Use 'Editar uma cópia'.");
    }

    /// REVIEW (Task 2/Plano 3c, Important 2) — ACHADO REAL: `new SignatureUtil(doc)` aciona
    /// `PdfAcroForm.GetAcroForm` internamente, a MESMA falha empírica documentada em `HasXfa`
    /// (`PdfException: Root element is missing` ao parsear um `/XFA` malformado/dummy) — significa que
    /// `HasSignatures`/`GuardAgainstSignedDocument` (e portanto TODO mutador gateado deste contrato:
    /// `RotatePages`/`DeletePages`/`MovePage`/`InsertPages`/`AddAnnotation`/`RemoveAnnotation`/
    /// `SetFormFields`/`FlattenForm`) lançavam `PdfEditingException` genérica em QUALQUER documento com
    /// `/XFA`, mesmo um SEM assinatura nenhuma. Fix: quando `HasXfaKey(doc)` é verdadeiro, conta
    /// assinaturas via `CountSignaturesRaw` (varredura crua de `/AcroForm/Fields`, sem instanciar
    /// `PdfAcroForm`/`SignatureUtil`); documento SEM `/XFA` continua no caminho ORIGINAL, inalterado
    /// (`SignatureUtil`, nunca tocado por este fix).
    private static int CountSignatures(PdfDocument doc) =>
        HasXfaKey(doc) ? CountSignaturesRaw(doc) : new SignatureUtil(doc).GetSignatureNames().Count;

    /// Varredura CRUA de `/AcroForm/Fields` (recursiva via `/Kids` — grupos de campo aninhados) por
    /// `/FT /Sig` com `/V` presente — `/V` ausente é um placeholder VAZIO (não conta, mesma semântica de
    /// `SignatureUtil.GetSignatureNames()`, que só lista campos efetivamente assinados). Nunca instancia
    /// `PdfAcroForm`/`XfaForm` — só acessa o dicionário CRU, mesmo padrão de `HasXfaKey`.
    private static int CountSignaturesRaw(PdfDocument doc)
    {
        var fields = doc.GetCatalog().GetPdfObject().GetAsDictionary(PdfName.AcroForm)?.GetAsArray(PdfName.Fields);
        if (fields is null) return 0;
        int count = 0;
        CountSignaturesInFieldsArray(fields, ref count);
        return count;
    }

    private static void CountSignaturesInFieldsArray(PdfArray fields, ref int count)
    {
        for (int i = 0; i < fields.Size(); i++)
        {
            var field = fields.GetAsDictionary(i);
            if (field is null) continue;
            if (PdfName.Sig.Equals(field.GetAsName(PdfName.FT)) && field.ContainsKey(PdfName.V)) count++;

            var kids = field.GetAsArray(PdfName.Kids);
            if (kids is not null) CountSignaturesInFieldsArray(kids, ref count);
        }
    }

    /// Detector de PRESENÇA da chave `/XFA` no dicionário CRU do AcroForm — extraído (Important 2,
    /// revisão) porque agora tem 2 chamadores (`HasXfa` público + `CountSignatures` acima). NUNCA
    /// instancia `PdfAcroForm` (ver ACHADO EMPÍRICO em Contract.cs).
    private static bool HasXfaKey(PdfDocument doc) =>
        doc.GetCatalog().GetPdfObject().GetAsDictionary(PdfName.AcroForm)?.ContainsKey(PdfName.XFA) ?? false;

    /// Unicidade de Id (item 2a, revisão pós-M11 rodada 2): um /NM que já exista em QUALQUER
    /// anotação do documento (qualquer subtype, não só as que ReadAnnotations devolveria — um widget
    /// também tem /NM e colidir com ele seria igualmente ruim) faz AddAnnotation recusar ANTES de
    /// escrever. Ids gerados automaticamente (GUID) nunca passam por aqui — unicidade garantida por
    /// construção.
    private static void GuardAgainstDuplicateId(PdfDocument doc, string id)
    {
        for (int pageNumber = 1; pageNumber <= doc.GetNumberOfPages(); pageNumber++)
        {
            foreach (var annot in doc.GetPage(pageNumber).GetAnnotations())
            {
                if (annot.GetName()?.ToUnicodeString() == id)
                    throw new ArgumentException($"Id de anotação já existe no documento: {id}");
            }
        }
    }

    /// ArgumentOutOfRangeException com mensagem pt-BR — antes de qualquer manipulação de página/
    /// anotação (só depois de abrir o doc, que é o mínimo necessário para saber quantas páginas ele
    /// tem; ver task-2-report.md, seção do fix, para a justificativa dessa leitura de "antes de tocar
    /// o iText").
    internal static void ValidatePageIndex(PdfDocument doc, int pageIndex)
    {
        int pageCount = doc.GetNumberOfPages();
        if (pageIndex < 0 || pageIndex >= pageCount)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex,
                $"Índice de página {pageIndex} fora do intervalo válido (0 a {pageCount - 1}).");
    }

    /// Índice de INSERÇÃO (InsertPages, Task 2 do Plano 3b): ao contrário de ValidatePageIndex (que
    /// exige um índice de página JÁ EXISTENTE, 0..pageCount-1), aqui o intervalo válido é
    /// 0..pageCount INCLUSIVE — o valor `pageCount` é um caso de uso legítimo ("inserir no FIM",
    /// depois da última página), não um erro.
    private static void ValidateInsertionIndex(PdfDocument doc, int atIndex)
    {
        int pageCount = doc.GetNumberOfPages();
        if (atIndex < 0 || atIndex > pageCount)
            throw new ArgumentOutOfRangeException(nameof(atIndex), atIndex,
                $"Índice de inserção {atIndex} fora do intervalo válido (0 a {pageCount}).");
    }

    internal static PdfPasswordRequiredException WrapPassword(BadPasswordException ex) =>
        new("PDF protegido por senha — não é possível editar sem a senha correta.", ex);

    /// HIPÓTESE original do rider (I4): "outro PdfException -> PdfEditingException". Reconciliado
    /// empiricamente (teste AddAnnotation_CorruptBytes_ThrowsPdfEditingException): bytes corrompidos
    /// fazem o PdfReader lançar `iText.IO.Exceptions.IOException` ("PDF header not found"), que é
    /// IRMÃ de `PdfException` (ambas derivam de `iText.Commons.Exceptions.ITextException`), não uma
    /// subclasse dela — `catch (PdfException)` não pegava esse caso. Catch alargado para
    /// `ITextException` (a raiz comum real de qualquer falha do iText), mantendo `BadPasswordException`
    /// capturada primeiro (mais específica: `BadPasswordException : PdfException : ITextException`).
    /// Mensagem (revisão pós-M11, rodada 2 — Minor 3): "corrompido ou inválido" superafirmava a causa
    /// — nem toda `ITextException` significa arquivo corrompido (podia ser um limite de memória, uma
    /// referência cruzada cíclica, etc.); "Não foi possível processar o PDF." é honesta sobre o que
    /// de fato sabemos, e a causa real sobrevive em `InnerException` para quem precisar dela.
    internal static PdfEditingException WrapGeneric(ITextException ex) =>
        new("Não foi possível processar o PDF.", ex);

    /// Revisão F2, fix round 2: entrada malformada que o iText não traduz em `ITextException` — ex.: conteúdo de página
    /// que usa `/F99` ausente de /Resources faz o `PdfCanvasProcessor` lançar `NullReferenceException` CRUA (o PDFium
    /// tolera; o texto é selecionável). Mesma mensagem honesta de `WrapGeneric`; a causa fica em `InnerException`.
    internal static PdfEditingException WrapMalformado(Exception ex) =>
        new("Não foi possível processar o PDF.", ex);

    /// Task 8 (Plano 3a): Ink/Rectangle/Line entraram no mapeamento (Square -> Rectangle, mesma
    /// convenção de nome já usada por Highlight/Underline/etc.). Arrow é o caso especial — o spec PDF
    /// NÃO define um subtype `/Arrow` próprio; é um `/Line` cujo `/LE` (line ending styles) termina
    /// numa seta (ver `BuildAnnotation`, que só ESCREVE `[/None /OpenArrow]`). `IsArrowLine` abaixo
    /// decide a leitura: recebe o `PdfAnnotation` inteiro (não só o subtype) porque precisa inspecionar
    /// `/LE`, por isso a assinatura ganhou o 2º parâmetro nesta task.
    private static AnnotationKind? MapKind(PdfName subtype, PdfAnnotation annot)
    {
        if (PdfName.Highlight.Equals(subtype)) return AnnotationKind.Highlight;
        if (PdfName.Underline.Equals(subtype)) return AnnotationKind.Underline;
        if (PdfName.StrikeOut.Equals(subtype)) return AnnotationKind.Strikeout;
        if (PdfName.Text.Equals(subtype)) return AnnotationKind.StickyNote;
        if (PdfName.FreeText.Equals(subtype)) return AnnotationKind.FreeText;
        if (PdfName.Ink.Equals(subtype)) return AnnotationKind.Ink;
        if (PdfName.Square.Equals(subtype)) return AnnotationKind.Rectangle;
        if (PdfName.Line.Equals(subtype)) return IsArrowLine(annot) ? AnnotationKind.Arrow : AnnotationKind.Line;
        if (PdfName.Stamp.Equals(subtype)) return AnnotationKind.ImageStamp;
        return null;
    }

    /// Um `/Line` conta como Arrow quando seu `/LE` (line ending styles, array de 2 `PdfName` — [start,
    /// end]) tem, no elemento FINAL (índice 1 — "end", onde a ponta da seta mora na convenção que
    /// `BuildAnnotation` escreve), um dos 4 estilos de seta que o spec PDF define
    /// (OpenArrow/ClosedArrow/ROpenArrow/RClosedArrow — confirmado por reflexão contra itext.kernel.dll
    /// 9.7.0, ver task-8-report.md). v1 desta task só ESCREVE `OpenArrow`, mas o LEITOR reconhece os 4
    /// pra não overfit no único par que este módulo produz — um PDF de origem EXTERNA (ex.: Acrobat)
    /// com `ClosedArrow` também deve voltar como Arrow, não Line.
    private static bool IsArrowLine(PdfAnnotation annot)
    {
        if (annot is not PdfLineAnnotation line) return false;
        var le = line.GetLineEndingStyles();
        if (le is null || le.Size() == 0) return false;
        var end = le.Size() > 1 ? le.Get(1) : le.Get(0);
        return PdfName.OpenArrow.Equals(end) || PdfName.ClosedArrow.Equals(end)
            || PdfName.ROpenArrow.Equals(end) || PdfName.RClosedArrow.Equals(end);
    }

    /// `// HIPÓTESE:` do brief da Task 6 — "CreateUnderline/CreateStrikeout, mesma mecânica de
    /// QuadPoints de CreateHighLight" — reconciliada por leitura do XML doc de itext.kernel.dll 9.7.0
    /// (NuGet cache): as 3 fábricas estáticas de `PdfTextMarkupAnnotation` têm a MESMA assinatura
    /// `(Rectangle, float[])` — `CreateHighLight`, `CreateUnderline`, `CreateStrikeout` — só o subtype
    /// PDF resultante muda (`/Highlight`, `/Underline`, `/StrikeOut`).
    ///
    /// Task 7 (Plano 3a) ampliou este método (renomeado de `BuildMarkupAnnotation`) para StickyNote/
    /// FreeText — `// HIPÓTESE:` do brief ("PdfTextAnnotation — SetContents/popup"; "PdfFreeTextAnnotation
    /// — appearance/DefaultAppearance"), reconciliada por REFLEXÃO em runtime contra itext.kernel.dll
    /// 9.7.0 (não só XML doc desta vez — ver task-7-report.md): as 3 classes (`PdfTextMarkupAnnotation`,
    /// `PdfTextAnnotation`, `PdfFreeTextAnnotation`) derivam TODAS de `PdfMarkupAnnotation` (confirmado
    /// via `Type.BaseType`), então o tipo de retorno pôde alargar de `PdfTextMarkupAnnotation` para
    /// `PdfMarkupAnnotation` sem perder `SetColor`/`SetName`/`SetContents`/`SetTitle` (todos herdados) —
    /// o resto de AddAnnotation (bbox, cor, /NM, /T) continua idêntico pros 5 kinds.
    /// `PdfTextAnnotation` (StickyNote): ctor `(Rectangle)` só — sem Quads, sem contents no ctor (mesmo
    /// padrão de Highlight: Content é setado depois, só se não-nulo).
    /// `PdfFreeTextAnnotation` (FreeText): ctor `(Rectangle, PdfString contents)` EXIGE conteúdo — ao
    /// contrário dos outros 4 kinds, não há overload sem `contents`. Resíduo aceito (documentado, não
    /// testado): `Content == null` vira uma string VAZIA no /Contents (não a ausência do campo que os
    /// outros kinds preservam) — nenhum teste depende de `Content` nulo para FreeText especificamente.
    /// Task 8 (Plano 3a) ampliou o switch para Ink/Rectangle/Line/Arrow — `// HIPÓTESE:` do brief
    /// ("InkList: array de arrays [x1 y1 x2 y2...]"; "PdfSquareAnnotation"; "PdfLineAnnotation.SetLine?";
    /// "Arrow = Line + line-ending OpenArrow") reconciliada EMPIRICAMENTE (não só XML doc, que não
    /// documenta o ctor de 2 argumentos de `PdfInkAnnotation` — ver task-8-report.md): escrevi um PDF
    /// real com os 4 kinds e reli o dicionário CRU. `PdfInkAnnotation(Rectangle, PdfArray)` grava o
    /// `PdfArray` recebido DIRETO como `/InkList`, sem transformação — então PRECISA já estar no formato
    /// do spec (array de arrays, um sub-array de floats intercalados x,y por traço), ver `BuildInkList`.
    /// `PdfSquareAnnotation(Rectangle)`: geometria é só o `/Rect`, sem array próprio (confirmado: o
    /// dicionário resultante não tem NENHUMA chave além de `/Rect`/`/Subtype`/`/NM`) — por isso Rectangle
    /// não precisou de campo novo no contrato (`AnnotationData` já tem Left/Bottom/Right/Top). Não há
    /// `SetLine` em `PdfLineAnnotation` — o ctor `(Rectangle, float[4] {x1,y1,x2,y2})` já recebe a linha
    /// (não existe overload sem ela, ao contrário de Highlight/StickyNote). Arrow reusa o MESMO ctor de
    /// Line, só acrescentando `SetLineEndingStyles([None, OpenArrow])` — confirmado que isso grava
    /// `/LE [/None /OpenArrow]` sem alterar `/L`.
    private static PdfMarkupAnnotation BuildAnnotation(AnnotationData a, Rectangle bbox, float[]? quadPoints = null) =>
        a.Kind switch
        {
            AnnotationKind.Highlight => PdfTextMarkupAnnotation.CreateHighLight(bbox, quadPoints ?? BuildQuadPoints(a)),
            AnnotationKind.Underline => PdfTextMarkupAnnotation.CreateUnderline(bbox, quadPoints ?? BuildQuadPoints(a)),
            AnnotationKind.Strikeout => PdfTextMarkupAnnotation.CreateStrikeout(bbox, quadPoints ?? BuildQuadPoints(a)),
            AnnotationKind.StickyNote => new PdfTextAnnotation(bbox),
            AnnotationKind.FreeText => new PdfFreeTextAnnotation(bbox, new PdfString(a.Content ?? string.Empty)),
            AnnotationKind.Ink => new PdfInkAnnotation(bbox, BuildInkList(a)),
            AnnotationKind.Rectangle => new PdfSquareAnnotation(bbox),
            AnnotationKind.Line => new PdfLineAnnotation(bbox, BuildLineArray(a)),
            AnnotationKind.Arrow => BuildArrowAnnotation(bbox, a),
            // ImageStamp (Task 9, Plano 3a): `// HIPÓTESE:` do brief ("PdfStampAnnotation com uma
            // aparência de imagem") reconciliada EMPIRICAMENTE via probe project isolado (referenciando
            // itext 9.7.0 direto, mesmo método da Task 8 — ver task-9-report.md): `PdfStampAnnotation
            // (Rectangle)` É um ctor real (não documentado no XML doc — mesmo padrão do ctor de 2 args
            // de PdfInkAnnotation na Task 8), cria uma anotação NOVA sem nenhum ícone padrão (`/Name`
            // nunca é setado — este módulo nunca usa `SetIconName`). A aparência da IMAGEM em si é
            // escrita GRAVANDO uma appearance stream custom logo abaixo (bloco `if (markup is
            // PdfStampAnnotation stamp)`), não pelo construtor.
            AnnotationKind.ImageStamp => new PdfStampAnnotation(bbox),
            _ => throw new NotSupportedException(
                $"BuildAnnotation: tipo '{a.Kind}' sem fábrica de anotação — a checagem em " +
                "AddAnnotation deveria ter recusado este kind antes de chegar aqui."),
        };

    /// `a.InkStrokes` já foi validado NÃO-nulo/NÃO-vazio no topo de AddAnnotation — o `!` aqui é seguro
    /// por construção, não uma suposição nova. Um sub-array por traço, floats intercalados x,y (mesmo
    /// formato que `ReadInkStrokes` decodifica de volta).
    private static PdfArray BuildInkList(AnnotationData a)
    {
        var inkList = new PdfArray();
        foreach (var stroke in a.InkStrokes!)
        {
            var floats = new float[stroke.Count * 2];
            for (int i = 0; i < stroke.Count; i++)
            {
                floats[i * 2] = (float)stroke[i].XPt;
                floats[i * 2 + 1] = (float)stroke[i].YPt;
            }
            inkList.Add(new PdfArray(floats));
        }
        return inkList;
    }

    /// `a.LineStartPt`/`a.LineEndPt` já validados NÃO-nulos no topo de AddAnnotation p/ Kind Line/Arrow.
    private static float[] BuildLineArray(AnnotationData a)
    {
        var start = a.LineStartPt!.Value;
        var end = a.LineEndPt!.Value;
        return new[] { (float)start.XPt, (float)start.YPt, (float)end.XPt, (float)end.YPt };
    }

    private static PdfLineAnnotation BuildArrowAnnotation(Rectangle bbox, AnnotationData a)
    {
        var line = new PdfLineAnnotation(bbox, BuildLineArray(a));
        var le = new PdfArray();
        le.Add(PdfName.None);
        le.Add(PdfName.OpenArrow);
        line.SetLineEndingStyles(le);
        return line;
    }

    /// Quads de marcação de texto no frame do chamador; sem `Quads`, o próprio bbox (mesma regra de
    /// `BuildQuadPoints`).
    private static IReadOnlyList<PdfQuad> MarkupQuads(AnnotationData a) =>
        a.Quads is { Count: > 0 } q ? q : new[] { new PdfQuad(a.LeftPt, a.BottomPt, a.RightPt, a.TopPt) };

    /// `ConteudoRotacaoGraus` normalizado a 0/90/180/270 — só para os kinds com conteúdo orientado (0 nos demais).
    private static int ContentRotation(AnnotationData a) =>
        a.Kind is AnnotationKind.FreeText or AnnotationKind.ImageStamp or AnnotationKind.StickyNote
            or AnnotationKind.Underline or AnnotationKind.Strikeout && a.ConteudoRotacaoGraus is { } g
            ? PageFrame.NormalizeRotation(g) // múltiplo de 90 (validado no início de AddAnnotation): = ((g % 360) + 360) % 360
            : 0;

    /// Caixa de texto com o conteúdo girado na tela: cresce para "baixo" DO CONTEÚDO (o topo do texto fica parado) —
    /// 90° = para a esquerda na tela, 180° = para cima, 270° = para a direita —, limitada à página exibida.
    private static AnnotationData GrowRotatedFreeText(PdfDocument doc, AnnotationData d, int contentRot, DisplayFrame frame)
    {
        var (cw, ch) = DisplayFrame.ContentSize(contentRot, d.RightPt - d.LeftPt, d.TopPt - d.BottomPt);
        var box = new Rectangle(0, 0, (float)cw, (float)ch);
        var grown = GrowFreeTextBoxToFitText(doc, d, box, float.MinValue);
        if (ReferenceEquals(grown, box)) return d;
        double extra = grown.GetHeight() - ch;
        return contentRot switch
        {
            90 => d with { LeftPt = Math.Max(0, d.LeftPt - extra) },
            180 => d with { TopPt = Math.Min(frame.DisplayedHeight, d.TopPt + extra) },
            _ => d with { RightPt = Math.Min(frame.DisplayedWidth, d.RightPt + extra) },
        };
    }

    /// Folga até a borda da página exibida quando a caixa de texto alarga (`AjustarLarguraAoTexto`).
    internal const double MargemCaixaTextoPt = 18;

    /// Caixa no frame do CONTEÚDO (v2.23): `U` = sentido da leitura, `V` = "para cima" do texto — U0 é o começo da
    /// linha, V1 o topo do texto. 0° = (x, y); 90° = (−y, x); 180° = (−x, −y); 270° = (y, −x) — as mesmas direções de
    /// `AlargarCaixaDeTexto`/`GrowRotatedFreeText` (90°: o texto corre para baixo, o topo dele fica à direita na tela).
    private readonly record struct CaixaDoConteudo(double U0, double U1, double V0, double V1);

    private static CaixaDoConteudo ParaConteudo(double l, double b, double r, double t, int rot) => rot switch
    {
        90 => new(-t, -b, l, r),
        180 => new(-r, -l, -t, -b),
        270 => new(b, t, -r, -l),
        _ => new(l, r, b, t),
    };

    private static AnnotationData DoConteudo(AnnotationData d, CaixaDoConteudo c, int rot) => rot switch
    {
        90 => d with { TopPt = -c.U0, BottomPt = -c.U1, LeftPt = c.V0, RightPt = c.V1 },
        180 => d with { RightPt = -c.U0, LeftPt = -c.U1, TopPt = -c.V0, BottomPt = -c.V1 },
        270 => d with { BottomPt = c.U0, TopPt = c.U1, RightPt = -c.V0, LeftPt = -c.V1 },
        _ => d with { LeftPt = c.U0, RightPt = c.U1, BottomPt = c.V0, TopPt = c.V1 },
    };

    private static CaixaDoConteudo PaginaNoConteudo(DisplayFrame frame, int rot) =>
        ParaConteudo(0, 0, frame.DisplayedWidth, frame.DisplayedHeight, rot);

    /// Caixa de texto (frame EXIBIDO) alargada para caber a linha mais longa, ancorada pelo ALINHAMENTO (v2.23) no
    /// frame do conteúdo: Esquerda cresce no sentido da leitura (0° = para a direita na tela, 90° = para baixo, 180° =
    /// para a esquerda, 270° = para cima) até a borda da página exibida − `MargemCaixaTextoPt`; Direita cresce no
    /// sentido contrário (o fim da linha fica) até a outra borda − a margem; Centro cresce para os dois lados (centro
    /// fixo) até a largura da página − 2 margens, deslocando para dentro se encostar numa margem. Nunca estreita.
    private static AnnotationData AlargarCaixaDeTexto(PdfDocument doc, AnnotationData d, int contentRot, DisplayFrame frame)
    {
        var c = ParaConteudo(d.LeftPt, d.BottomPt, d.RightPt, d.TopPt, contentRot);
        var pg = PaginaNoConteudo(frame, contentRot);
        double cw = c.U1 - c.U0;
        const double m = MargemCaixaTextoPt;
        switch (d.Alinhamento)
        {
            case AlinhamentoTexto.Direita:
            {
                double w = LarguraParaCaberTexto(doc, d, cw, c.U1 - (pg.U0 + m));
                return w <= cw ? d : DoConteudo(d, c with { U0 = c.U1 - w }, contentRot);
            }
            case AlinhamentoTexto.Centro:
            {
                double w = LarguraParaCaberTexto(doc, d, cw, Math.Max(cw, pg.U1 - pg.U0 - 2 * m));
                if (w <= cw) return d;
                double lo = Math.Min(c.U0, pg.U0 + m), hi = Math.Max(c.U1, pg.U1 - m); // nunca "puxa" uma borda já além
                double centro = (c.U0 + c.U1) / 2, u0 = centro - w / 2, u1 = centro + w / 2;
                if (u0 < lo) { u1 += lo - u0; u0 = lo; }
                if (u1 > hi) { u0 -= u1 - hi; u1 = hi; }
                u0 = Math.Min(Math.Max(u0, lo), c.U0);
                u1 = Math.Max(u1, c.U1);
                return DoConteudo(d, c with { U0 = u0, U1 = u1 }, contentRot);
            }
            default:
            {
                double w = LarguraParaCaberTexto(doc, d, cw, pg.U1 - m - c.U0);
                return w <= cw ? d : DoConteudo(d, c with { U1 = c.U0 + w }, contentRot);
            }
        }
    }

    /// Caixa NOVA do tamanho do texto (`AnnotationData.EncaixarNoTexto`, v2.23) — só a LARGURA aqui (a altura vem de
    /// `AlturaExataDoTexto` logo depois): a linha mais longa + 1 pt, nunca menor que a largura mínima (`LarguraMinima`;
    /// texto vazio = a mínima), a partir do começo da linha (o clique), limitada à borda da página exibida −
    /// `MargemCaixaTextoPt`. Revisão (clique perto da borda): se o texto cabe numa linha dentro das margens da página
    /// mas não a partir do clique, a caixa RECUA para dentro (até a margem oposta) em vez de quebrar a palavra. Texto que
    /// quebra de qualquer jeito fica ancorado no clique e quebra na largura até a margem — exceto se essa largura for
    /// menor que metade da largura útil da página: aí usa a metade e recua (nunca uma coluna de letras empilhadas).
    private static AnnotationData EncaixarCaixaNoTexto(PdfDocument doc, AnnotationData d, int contentRot, DisplayFrame frame)
    {
        const double m = MargemCaixaTextoPt;
        var c = ParaConteudo(d.LeftPt, d.BottomPt, d.RightPt, d.TopPt, contentRot);
        var pg = PaginaNoConteudo(frame, contentRot);
        double pagina = pg.U1 - pg.U0;
        double minima = Math.Min(LarguraMinima(doc, d), pagina);
        double util = Math.Max(minima, pagina - 2 * m);            // largura útil: a página menos as 2 margens
        double desejada = Math.Max(MedirLinhaMaisLonga(doc, d) + 1, minima);
        double ateAMargem = pg.U1 - m - c.U0;                      // do clique até a margem direita (do conteúdo)
        double w = desejada <= util
            ? desejada                                             // cabe numa linha: recua se precisar
            : Math.Max(ateAMargem, util / 2);                      // quebra de qualquer jeito
        w = Math.Min(Math.Max(w, minima), util);
        double u0 = c.U0;
        if (u0 + w > pg.U1 - m) u0 = Math.Max(pg.U0 + m, pg.U1 - m - w);
        u0 = Math.Max(pg.U0, Math.Min(u0, pg.U1 - w));
        return DoConteudo(d, c with { U0 = u0, U1 = u0 + w }, contentRot);
    }

    /// Largura mínima de uma caixa de texto (v2.23): um "W" na formatação dela + o padding + 1 pt de folga — o que
    /// `LarguraDaLinhaMaisLonga` mede para "W", + 1.
    private static double LarguraMinima(PdfDocument doc, AnnotationData d) =>
        MedirLinhaMaisLonga(doc, d with { Content = "W" }) + 1;

    /// Altura (do conteúdo) = exatamente a do texto quebrado na largura atual (v2.23) — cresce ou encolhe, topo do
    /// conteúdo parado. Se não couber até o rodapé da página exibida, a caixa SOBE para caber inteira (caixa nova e
    /// alça de largura — revisão: nunca corta o texto em silêncio). Texto vazio/só espaços = a altura de uma linha (de
    /// um "W"). Nada cabe na largura = a caixa fica.
    private static AnnotationData AlturaExataDoTexto(PdfDocument doc, AnnotationData d, int contentRot, DisplayFrame frame)
    {
        var c = ParaConteudo(d.LeftPt, d.BottomPt, d.RightPt, d.TopPt, contentRot);
        float largura = (float)(c.U1 - c.U0);
        float? medida = TextoDaCaixa(d.Content).Trim().Length == 0
            ? MedirAlturaDoTexto(doc, d with { Content = "W" }, largura)
            : MedirAlturaDoTexto(doc, d, largura);
        if (medida is not { } h) return d;
        var pg = PaginaNoConteudo(frame, contentRot);
        double v1 = c.V1, v0 = v1 - h;
        if (v0 < pg.V0)
        {
            v1 = Math.Min(pg.V1, pg.V0 + h);
            v0 = pg.V0;
        }
        return DoConteudo(d, c with { V0 = v0, V1 = v1 }, contentRot);
    }

    /// Largura (pt) em que o texto da caixa cabe SEM quebra automática — a largura máxima do mesmo Paragraph do /AP
    /// (fonte/tamanho/padding; quebras explícitas respeitadas), + 1 pt de folga de arredondamento —, limitada a
    /// `disponivel` e nunca menor que `atual`.
    private static double LarguraParaCaberTexto(PdfDocument doc, AnnotationData a, double atual, double disponivel)
    {
        double natural = MedirLinhaMaisLonga(doc, a);
        if (natural <= 0) return atual;
        double desejada = natural + 1;
        if (desejada <= atual) return atual;
        return Math.Max(atual, Math.Min(desejada, disponivel));
    }

    /// Largura máxima (sem quebra automática) do MESMO Paragraph do /AP — fonte/tamanho/padding, texto de
    /// `TextoDaCaixa`. 0 = texto vazio/só espaços.
    private static double MedirLinhaMaisLonga(PdfDocument doc, AnnotationData a)
    {
        string content = TextoDaCaixa(a.Content);
        if (content.Trim().Length == 0) return 0;
        float fontSize = a.FontSizePt is > 0 ? (float)a.FontSizePt.Value : 12f;
        var pdfFont = PdfFontFactory.CreateFont(StandardFontNameFor(a.FontFamily, a.Bold, a.Italic));
        var para = new iText.Layout.Element.Paragraph(content)
            .SetFont(pdfFont).SetFontSize(fontSize).SetMargin(0).SetPadding(2).SetMultipliedLeading(1.05f);
        var measureBox = new PdfFormXObject(new Rectangle(0, 0, 1, 1)); // não referenciado: o escritor não o serializa
        using var canvas = new iText.Layout.Canvas(measureBox, doc);
        var renderer = (iText.Layout.Renderer.AbstractRenderer)para.CreateRendererSubTree().SetParent(canvas.GetRenderer());
        return renderer.GetMinMaxWidth().GetMaxWidth();
    }

    /// Revisão I3 — ver o doc em Contract.cs. Documento descartável só para o contexto de layout do iText.
    public double LarguraDaLinhaMaisLonga(AnnotationData caixa)
    {
        ArgumentNullException.ThrowIfNull(caixa);
        if (TextoDaCaixa(caixa.Content).Trim().Length == 0) return 0;
        using var ms = new MemoryStream();
        using var doc = new PdfDocument(new PdfWriter(ms));
        doc.AddNewPage();
        return MedirLinhaMaisLonga(doc, caixa);
    }

    /// Revisão F1 (E5): anotação de conteúdo orientado com a flag NoRotate numa página girada.
    private static bool NoRotateGirada(int? flags, AnnotationKind kind, DisplayFrame frame) =>
        frame.Rotation != 0 && flags is { } f && (f & PdfAnnotation.NO_ROTATE) != 0
        && kind is AnnotationKind.FreeText or AnnotationKind.ImageStamp or AnnotationKind.StickyNote;

    /// NoRotate: o PDFium (`AnnotGetMatrix`, cpdf_annot.cpp) encaixa o /AP no /Rect e o GIRA `rot` graus ANTI-horário
    /// (no espaço do usuário, y para cima) em torno do canto SUP.-ESQ. (L,T) do /Rect — o giro horário da página o
    /// deixa em pé na tela. Devolve o retângulo (usuário) onde ele aparece. Medido no render (NoRotateTests): rot 90
    /// → [L, T, L+h, T+w]; 180 → [L−w, T, L, T+h]; 270 → [L−h, T−w, L, T].
    private static (double L, double B, double R, double T) NoRotateDesenhado(double l, double b, double r, double t, int rot)
    {
        double w = r - l, h = t - b;
        return rot switch
        {
            90 => (l, t, l + h, t + w),
            180 => (l - w, t, l, t + h),
            _ => (l - h, t - w, l, t),
        };
    }

    /// Inversa de `NoRotateDesenhado`: o retângulo (usuário) onde a anotação deve APARECER → o /Rect a gravar.
    private static (double L, double B, double R, double T) NoRotateRect(double l, double b, double r, double t, int rot)
    {
        double dw = r - l, dh = t - b;
        return rot switch
        {
            90 => (l, b - dw, l + dh, b),   // canto de giro = inf.-esq. do desenhado
            180 => (r, b - dh, r + dw, b),  // = inf.-dir.
            _ => (r, t - dw, r + dh, t),    // = sup.-dir.
        };
    }

    /// Leitura de `ConteudoRotacaoGraus` (revisão final). FreeText/ImageStamp/StickyNote: NoRotate = em pé; /Rotate da
    /// anotação (Acrobat) = desenhada em pé para aquela rotação; senão a /Matrix do /AP /N (sem /AP, ou sem /Matrix =
    /// desenhada no espaço do usuário, em pé para a rotação 0 — o caso do que colocamos em página normal). Underline/
    /// Strikeout: a direção TL→TR do 1º quad de /QuadPoints. Não reconhecida = `null` (em pé). 0 = `null`.
    private static int? ReadContentRotation(PdfAnnotation annot, AnnotationKind kind, DisplayFrame frame)
    {
        int? r = null;
        var dict = annot.GetPdfObject();
        if (kind is AnnotationKind.Underline or AnnotationKind.Strikeout)
        {
            var qp = dict.GetAsArray(PdfName.QuadPoints);
            // Só confia na direção P1→P2 quando P3→P4 aponta para o MESMO lado (a nossa ordem TL,TR,BL,BR e a do
            // Acrobat). Ordens anti-horárias de outros programas (TL,BL,BR,TR ou BL,BR,TR,TL) têm P3→P4 oposto ou
            // perpendicular — aí não dá para saber a direção do texto: `null` (em pé), como antes desta revisão.
            // Revisão F1 (E3): e P1/P2 têm de ser a borda de CIMA do texto (P1→P2 × P1→P3 < 0, o sinal de
            // TL,TR,BL,BR — rotação preserva o sinal, então vale em qualquer /Rotate). Sem isto as ordens ESPELHADAS
            // (TR,TL,BR,BL → 180; TL,BL,TR,BR → 90; BL,TL,BR,TR → 270...) passavam e recolorir um sublinhado de
            // outro programa o virava "overline" ou um tique vertical. Não reconhecida = em pé (o PDFium usa só P3/P2).
            if (qp is { } && qp.Size() >= 8)
            {
                var f = qp.ToDoubleArray();
                var a = frame.ContentRotationOfAdvance(f[2] - f[0], f[3] - f[1]);
                var b = frame.ContentRotationOfAdvance(f[6] - f[4], f[7] - f[5]);
                double cross = (f[2] - f[0]) * (f[5] - f[1]) - (f[3] - f[1]) * (f[4] - f[0]);
                r = a == b && cross < 0 ? a : null;
            }
        }
        else if (kind is AnnotationKind.FreeText or AnnotationKind.ImageStamp or AnnotationKind.StickyNote)
        {
            if ((annot.GetFlags() & PdfAnnotation.NO_ROTATE) != 0) return null;
            var ap = dict.GetAsDictionary(PdfName.AP);
            if (dict.GetAsNumber(PdfName.Rotate) is { } rot)
                r = (frame.Rotation - PageFrame.NormalizeRotation(rot.IntValue()) + 360) % 360;
            else if (ap is null)
                r = frame.Rotation;
            else if (ap.GetAsStream(PdfName.N) is { } n)
            {
                var m = n.GetAsArray(PdfName.Matrix);
                if (m is null) r = frame.Rotation;
                else if (m.Size() >= 4)
                {
                    var f = m.ToDoubleArray();
                    r = frame.ContentRotationOfMatrix(f[0], f[1], f[2], f[3]);
                }
            }
        }
        return r is 0 ? null : r;
    }

    /// Páginas giradas: form XObject de /AP desenhado no FRAME EXIBIDO — BBox `[0 0 w h]` nas dimensões
    /// EXIBIDAS da caixa e `/Matrix [a b c d 0 0]` = `DisplayFrame.ContentMatrix`. O algoritmo do spec (§12.5.5:
    /// BBox transformada pela /Matrix e encaixada no /Rect) leva esse conteúdo ao /Rect do usuário GIRADO junto
    /// com a página — ou seja, em pé para o leitor (sondas "FreeText V2"/"img V2": em pé e no lugar nas 4
    /// rotações). NÃO usar a flag NoRotate: o PDFium a honra ancorando no canto sup.-esq. do /Rect (desloca).
    ///
    /// Revisão final: `rotation` = a rotação de página para a qual o conteúdo é desenhado EM PÉ (`página − conteúdo`
    /// girado na tela, ver `AnnotationData.ConteudoRotacaoGraus`); a BBox fica nas dimensões em pé do CONTEÚDO.
    private static PdfFormXObject UprightAppearance(int rotation, Rectangle userBox)
    {
        // BBox nas dimensões EM PÉ do conteúdo: a troca de eixos de 90/270 é a de `DisplayFrame.ContentSize`
        // (float -> double -> float é exato: mesmos bytes de antes).
        var (w, h) = DisplayFrame.ContentSize(rotation, userBox.GetWidth(), userBox.GetHeight());
        var form = new PdfFormXObject(new Rectangle(0, 0, (float)w, (float)h));
        var (a, b, c, d) = new DisplayFrame(rotation, 0, 0).ContentMatrix;
        form.GetPdfObject().Put(PdfName.Matrix, new PdfArray(new[] { (float)a, (float)b, (float)c, (float)d, 0f, 0f }));
        return form;
    }

    /// Ícone de nota (balão) — o MESMO desenho que o PDFium gera para `/Text` sem /AP (medido no render em
    /// rotação 0: 20×20 no canto sup.-esq. do /Rect, corpo com contorno preto de 1 pt, "rabicho" embaixo à
    /// esquerda, 3 linhas de texto), com o corpo SEMPRE amarelo (1 1 0): o gerador do PDFium IGNORA /C no
    /// preenchimento (medido: /C azul, vermelho ou laranja -> 255,255,0 em rotação 0). Task 6 (app real): pintar
    /// com /C fazia a MESMA nota mudar de cor conforme a rotação da página. `box` = BBox exibida.
    private static void DrawNoteIcon(PdfCanvas canvas, Rectangle box)
    {
        float x = box.GetLeft(), y = box.GetTop() - 20f;
        canvas.SaveState()
            .SetFillColor(new DeviceRgb(255, 255, 0)).SetStrokeColor(new DeviceRgb(0, 0, 0)).SetLineWidth(1f)
            .MoveTo(x + 0.5, y + 19.5).LineTo(x + 19.5, y + 19.5).LineTo(x + 19.5, y + 5.5).LineTo(x + 9.5, y + 5.5)
            .LineTo(x + 6, y + 0.5).LineTo(x + 4, y + 5.5).LineTo(x + 0.5, y + 5.5).ClosePathFillStroke();
        foreach (var ly in new[] { 16.0, 12.25, 8.25 })
            canvas.MoveTo(x + 2.5, y + ly).LineTo(x + 17.5, y + ly);
        canvas.Stroke().RestoreState();
    }

    /// Traço de Underline/Strikeout como o PDFium o gera (1 pt; base+1 ou meio de cada quad), no frame EXIBIDO
    /// relativo ao canto inf.-esq. do bbox exibido (= origem da BBox de `UprightAppearance`). Texto girado na tela
    /// (`contentRot`, revisão final M2): cada quad vai ao frame do CONTEÚDO e o traço segue a direção do texto.
    private static void DrawMarkupLines(PdfCanvas canvas, AnnotationData displayed, int contentRot, uint? colorArgb)
    {
        double x0 = Math.Min(displayed.LeftPt, displayed.RightPt), y0 = Math.Min(displayed.BottomPt, displayed.TopPt);
        double dw = Math.Abs(displayed.RightPt - displayed.LeftPt), dh = Math.Abs(displayed.TopPt - displayed.BottomPt);
        var (r, g, b) = colorArgb is { } c ? ArgbToRgb(c) : (0, 0, 0);
        canvas.SaveState().SetStrokeColor(new DeviceRgb(r, g, b)).SetLineWidth(1f);
        foreach (var q in MarkupQuads(displayed))
        {
            var rel = new PdfQuad(Math.Min(q.LeftPt, q.RightPt) - x0, Math.Min(q.BottomPt, q.TopPt) - y0,
                Math.Max(q.LeftPt, q.RightPt) - x0, Math.Max(q.BottomPt, q.TopPt) - y0);
            var k = DisplayFrame.DisplayedToContent(rel, contentRot, dw, dh);
            double y = displayed.Kind == AnnotationKind.Underline ? k.BottomPt + 1 : (k.BottomPt + k.TopPt) / 2;
            canvas.MoveTo(k.LeftPt, y).LineTo(k.RightPt, y);
        }
        canvas.Stroke().RestoreState();
    }

    /// /AP de Line/Arrow (o iText não gera e o PDFium não sintetiza — sem isto a linha é invisível). Desenhado
    /// no ESPAÇO DO USUÁRIO (`a` já convertida): BBox = /Rect, /Matrix identidade, então vale para qualquer
    /// /Rotate (geometria pura gira junto com a página, como o PDFium faz com Ink/Square). Traço na cor `/C` e na
    /// espessura da borda (mesma regra "sem cor = largura 0" do `/Border`), pontas redondas; Arrow = ponta ABERTA
    /// (`/LE /OpenArrow`) no ponto final: 2 abas de `max(8, 3·w)` pt a ±30°. O /Rect ganha margem (meia
    /// espessura + ponta + 1) — `ReadAnnotations` devolve o bbox a partir do /L (envelope dos 2 pontos).
    private static void SetLineAppearance(PdfDocument doc, PdfLineAnnotation line, AnnotationData a)
    {
        var s = a.LineStartPt!.Value;
        var e = a.LineEndPt!.Value;
        double w = a.ColorArgb is null ? 0 : Math.Max(0, a.StrokeWidthPt ?? StrokeWidthPt);
        bool arrow = a.Kind == AnnotationKind.Arrow;
        double head = arrow ? Math.Max(8.0, 3.0 * w) : 0;
        double m = w / 2 + head + 1;
        var rect = new Rectangle(
            (float)(Math.Min(s.XPt, e.XPt) - m), (float)(Math.Min(s.YPt, e.YPt) - m),
            (float)(Math.Abs(e.XPt - s.XPt) + 2 * m), (float)(Math.Abs(e.YPt - s.YPt) + 2 * m));
        line.SetRectangle(new PdfArray(rect));

        var form = new PdfFormXObject(rect);
        if (w > 0)
        {
            var (r, g, b) = ArgbToRgb(a.ColorArgb!.Value);
            var cv = new PdfCanvas(form, doc);
            cv.SaveState().SetStrokeColor(new DeviceRgb(r, g, b)).SetLineWidth((float)w)
                .SetLineCapStyle(PdfCanvasConstants.LineCapStyle.ROUND).SetLineJoinStyle(PdfCanvasConstants.LineJoinStyle.ROUND)
                .MoveTo(s.XPt, s.YPt).LineTo(e.XPt, e.YPt);
            double len = Math.Sqrt((e.XPt - s.XPt) * (e.XPt - s.XPt) + (e.YPt - s.YPt) * (e.YPt - s.YPt));
            if (arrow && len > 0)
            {
                double ux = (e.XPt - s.XPt) / len, uy = (e.YPt - s.YPt) / len;
                double cos = Math.Cos(Math.PI / 6), sin = Math.Sin(Math.PI / 6);
                cv.MoveTo(e.XPt - head * (ux * cos - uy * sin), e.YPt - head * (ux * sin + uy * cos))
                  .LineTo(e.XPt, e.YPt)
                  .LineTo(e.XPt - head * (ux * cos + uy * sin), e.YPt - head * (-ux * sin + uy * cos));
            }
            cv.Stroke().RestoreState();
        }
        line.SetNormalAppearance(form.GetPdfObject());
    }

    /// HIPÓTESE reconciliada por reflexão contra itext.kernel.dll 9.7.0: QuadPoints de markup
    /// annotation é um float[8*N] (N quads), ordem por quad = 4 pontos (x,y). A convenção documentada
    /// do PDF é TL,TR,BL,BR a partir do vértice superior-esquerdo. A ordem exata não é crítica aqui:
    /// ReadQuads reconstrói o quad via min/max dos 4 pontos (bounding box), então qualquer permutação
    /// dos 4 vértices dá o mesmo round-trip — confirmado pelo teste AddAnnotation_Highlight_RoundTrips
    /// (1 quad) e AddAnnotation_MultipleQuads_RoundTrips (2 quads, pós-M6).
    private static float[] BuildQuadPoints(AnnotationData a)
    {
        var quads = a.Quads is { Count: > 0 } q
            ? q
            : new[] { new PdfQuad(a.LeftPt, a.BottomPt, a.RightPt, a.TopPt) };

        var points = new List<float>(quads.Count * 8);
        foreach (var quad in quads)
        {
            points.Add((float)quad.LeftPt); points.Add((float)quad.TopPt);     // TL
            points.Add((float)quad.RightPt); points.Add((float)quad.TopPt);    // TR
            points.Add((float)quad.LeftPt); points.Add((float)quad.BottomPt);  // BL
            points.Add((float)quad.RightPt); points.Add((float)quad.BottomPt); // BR
        }
        return points.ToArray();
    }

    private static IReadOnlyList<PdfQuad>? ReadQuads(PdfAnnotation annot)
    {
        if (annot is not PdfTextMarkupAnnotation markup) return null;
        var qp = markup.GetQuadPoints();
        if (qp is null || qp.Size() == 0) return null;

        var floats = qp.ToFloatArray();
        var quads = new List<PdfQuad>();
        for (int i = 0; i + 7 < floats.Length; i += 8)
        {
            double xMin = Math.Min(Math.Min(floats[i], floats[i + 2]), Math.Min(floats[i + 4], floats[i + 6]));
            double xMax = Math.Max(Math.Max(floats[i], floats[i + 2]), Math.Max(floats[i + 4], floats[i + 6]));
            double yMin = Math.Min(Math.Min(floats[i + 1], floats[i + 3]), Math.Min(floats[i + 5], floats[i + 7]));
            double yMax = Math.Max(Math.Max(floats[i + 1], floats[i + 3]), Math.Max(floats[i + 5], floats[i + 7]));
            quads.Add(new PdfQuad(xMin, yMin, xMax, yMax));
        }
        return quads;
    }

    /// Task 8 (Plano 3a): não há um getter dedicado pra `/InkList` em `PdfInkAnnotation` (confirmado —
    /// 0 ocorrências de "InkList" no XML doc de itext.kernel.dll 9.7.0, ao contrário de QuadPoints
    /// acima) — lê o array CRU via `GetPdfObject()` (herdado de `PdfObjectWrapper`, público), mesmo
    /// espírito de `ReadLineEndpoints` abaixo. Formato espelha exatamente `BuildInkList`: um sub-array
    /// de floats intercalados x,y por traço.
    private static IReadOnlyList<IReadOnlyList<PdfPoint>>? ReadInkStrokes(PdfAnnotation annot)
    {
        if (annot is not PdfInkAnnotation) return null;
        var inkList = annot.GetPdfObject().GetAsArray(PdfName.InkList);
        if (inkList is null || inkList.Size() == 0) return null;

        var strokes = new List<IReadOnlyList<PdfPoint>>();
        for (int i = 0; i < inkList.Size(); i++)
        {
            var strokeArr = inkList.GetAsArray(i);
            if (strokeArr is null) continue;
            var floats = strokeArr.ToFloatArray();
            var pts = new List<PdfPoint>(floats.Length / 2);
            for (int j = 0; j + 1 < floats.Length; j += 2)
                pts.Add(new PdfPoint(floats[j], floats[j + 1]));
            strokes.Add(pts);
        }
        return strokes;
    }

    /// Task 8 (Plano 3a): `/L` de `PdfLineAnnotation` (via `GetLine()`, que ESTE tem — ao contrário de
    /// InkList acima) é `[x1 y1 x2 y2]`. Serve Line E Arrow (Arrow também é um `PdfLineAnnotation` por
    /// baixo — ver `IsArrowLine`).
    private static (PdfPoint Start, PdfPoint End)? ReadLineEndpoints(PdfAnnotation annot)
    {
        if (annot is not PdfLineAnnotation line) return null;
        var l = line.GetLine();
        if (l is null || l.Size() < 4) return null;
        var f = l.ToFloatArray();
        return (new PdfPoint(f[0], f[1]), new PdfPoint(f[2], f[3]));
    }

    private static (int r, int g, int b) ArgbToRgb(uint argb) =>
        ((int)((argb >> 16) & 0xFF), (int)((argb >> 8) & 0xFF), (int)(argb & 0xFF));

    /// Família normalizada (case-insensitive) — "times"/"courier" caem nas suas fontes-base; qualquer
    /// outra coisa (inclusive null, "arial", "helvetica", "sans") vira Helvetica (sem serifa).
    private enum FontFamilyKind { Helvetica, Times, Courier }
    private static FontFamilyKind NormalizeFamily(string? family) => family?.Trim().ToLowerInvariant() switch
    {
        "times" or "times-roman" or "serif" => FontFamilyKind.Times,
        "courier" or "mono" or "monospace" => FontFamilyKind.Courier,
        _ => FontFamilyKind.Helvetica,
    };

    /// Nome da fonte-base padrão-14 (`StandardFonts.*`) para a appearance stream `/AP` do FreeText,
    /// escolhido por família + negrito + itálico. O PDFium renderiza as 14 nativas sem embutir.
    internal static string StandardFontNameFor(string? family, bool bold, bool italic) =>
        NormalizeFamily(family) switch
        {
            FontFamilyKind.Times => (bold, italic) switch
            {
                (true, true) => StandardFonts.TIMES_BOLDITALIC,
                (true, false) => StandardFonts.TIMES_BOLD,
                (false, true) => StandardFonts.TIMES_ITALIC,
                _ => StandardFonts.TIMES_ROMAN,
            },
            FontFamilyKind.Courier => (bold, italic) switch
            {
                (true, true) => StandardFonts.COURIER_BOLDOBLIQUE,
                (true, false) => StandardFonts.COURIER_BOLD,
                (false, true) => StandardFonts.COURIER_OBLIQUE,
                _ => StandardFonts.COURIER,
            },
            _ => (bold, italic) switch
            {
                (true, true) => StandardFonts.HELVETICA_BOLDOBLIQUE,
                (true, false) => StandardFonts.HELVETICA_BOLD,
                (false, true) => StandardFonts.HELVETICA_OBLIQUE,
                _ => StandardFonts.HELVETICA,
            },
        };

    /// CAIXA DE TEXTO — cresce a ALTURA do bbox pra caber o texto (senão texto longo/fonte grande ficava
    /// CORTADO, feedback do usuário). Mede a altura ocupada pelo Paragraph (mesmos font/tamanho/padding/
    /// leading do /AP abaixo) na LARGURA da caixa, com altura "infinita" disponível; se exceder a altura
    /// atual, estende PARA BAIXO — mantém o TOPO onde o usuário clicou (o texto é ancorado no topo pelo
    /// iText.Layout), baixa o `bottom`, clampado ao rodapé da página EXIBIDA (`minBottom` = base da
    /// CropBox no espaço do usuário; antes era y=0, errado em página recortada). Idempotente: uma caixa já
    /// alta o suficiente não muda (importa porque MOVER re-passa por aqui a cada arrasto). Largura vazia/
    /// conteúdo vazio -> devolve o bbox intacto. A medição usa um PdfFormXObject NÃO referenciado por
    /// nada (só serve de parent de layout) — objeto inalcançável, o escritor do iText não o serializa.
    private static Rectangle GrowFreeTextBoxToFitText(PdfDocument doc, AnnotationData a, Rectangle bbox, float minBottom)
    {
        float width = bbox.GetWidth();
        if (MedirAlturaDoTexto(doc, a, width) is not { } needed) return bbox;
        if (needed <= bbox.GetHeight()) return bbox;
        float top = bbox.GetTop();
        float newBottom = Math.Max(minBottom, top - needed);
        return new Rectangle(bbox.GetLeft(), newBottom, width, top - newBottom);
    }

    /// Altura ocupada pelo MESMO Paragraph do /AP (fonte/tamanho/padding/leading) quebrado na largura `width`, com altura
    /// "infinita". `null` = texto vazio, largura ≤ 0, ou nem um glifo + o padding cabe na largura (revisão F1/E2: o
    /// iText devolve NOTHING sem área ocupada — nada a medir, a caixa fica como está; nunca uma NullReferenceException).
    /// A medição usa um PdfFormXObject NÃO referenciado (só parent de layout) — o escritor do iText não o serializa.
    private static float? MedirAlturaDoTexto(PdfDocument doc, AnnotationData a, float width)
    {
        string content = TextoDaCaixa(a.Content);
        if (content.Length == 0 || width <= 0f) return null;

        float fontSize = a.FontSizePt is > 0 ? (float)a.FontSizePt.Value : 12f;
        var pdfFont = PdfFontFactory.CreateFont(StandardFontNameFor(a.FontFamily, a.Bold, a.Italic));
        var para = new iText.Layout.Element.Paragraph(content)
            .SetFont(pdfFont).SetFontSize(fontSize).SetMargin(0).SetPadding(2).SetMultipliedLeading(1.05f);

        const float infinite = 100000f;
        var measureBox = new PdfFormXObject(new Rectangle(0, 0, width, infinite));
        using var canvas = new iText.Layout.Canvas(measureBox, doc);
        var renderer = para.CreateRendererSubTree().SetParent(canvas.GetRenderer());
        var result = renderer.Layout(new iText.Layout.Layout.LayoutContext(
            new iText.Layout.Layout.LayoutArea(1, new Rectangle(0, 0, width, infinite))));
        var area = result.GetStatus() == iText.Layout.Layout.LayoutResult.NOTHING ? null : result.GetOccupiedArea();
        return area?.GetBBox().GetHeight();
    }

    /// Texto que a caixa DESENHA e MEDE (revisão M3): espaços no FIM de cada linha saem — o iText os mede ("abc" + 200
    /// espaços alargava a caixa até a margem) e os quebra em linhas em branco que empurravam o resto para baixo. São
    /// invisíveis; o `/Contents` guarda o texto exatamente como digitado.
    private static string TextoDaCaixa(string? content) =>
        string.Join("\n", (content ?? string.Empty).Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None)
            .Select(l => l.TrimEnd()));

    /// `/DA` do FreeText: `/<fonte padrão-14> <tamanho> Tf <r> <g> <b> rg` (cor em 0..1).
    private static string BuildFreeTextDa(string fontName, float size, int r, int g, int b)
    {
        static string N(double v) => v.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        return $"/{fontName} {N(size)} Tf {N(r / 255.0)} {N(g / 255.0)} {N(b / 255.0)} rg";
    }

    /// Nomes curtos de fonte que o Acrobat grava no /DA (com o /DR do AcroForm) → família/negrito/itálico.
    private static readonly Dictionary<string, (string Family, bool Bold, bool Italic)> AcrobatShortFonts = new(StringComparer.Ordinal)
    {
        ["Helv"] = ("Helvetica", false, false), ["HeBo"] = ("Helvetica", true, false),
        ["HeOb"] = ("Helvetica", false, true), ["HeBO"] = ("Helvetica", true, true),
        ["TiRo"] = ("Times", false, false), ["TiBo"] = ("Times", true, false),
        ["TiIt"] = ("Times", false, true), ["TiBI"] = ("Times", true, true),
        ["Cour"] = ("Courier", false, false), ["CoBo"] = ("Courier", true, false),
        ["CoOb"] = ("Courier", false, true), ["CoBO"] = ("Courier", true, true),
    };

    /// Nome de fonte (padrão-14, curto do Acrobat ou qualquer outro) → família canônica ("Helvetica"/"Times"/
    /// "Courier", as do diálogo) + negrito + itálico. Melhor esforço: o que não é serifada nem mono vira Helvetica.
    private static (string Family, bool Bold, bool Italic) FontNameToFormat(string name)
    {
        if (AcrobatShortFonts.TryGetValue(name, out var curto)) return curto;
        var n = name.ToLowerInvariant();
        string family = n.Contains("courier") || n.Contains("mono") ? "Courier"
            : n.Contains("times") || (n.Contains("serif") && !n.Contains("sans")) ? "Times"
            : "Helvetica";
        return (family, n.Contains("bold"), n.Contains("italic") || n.Contains("oblique"));
    }

    /// v2.23: `/Q` do FreeText → alinhamento. Ausente, não numérico ou fora de 0..2 = Esquerda (o padrão do spec).
    /// Um /Q não inteiro (ex.: 2.5) é inválido — Esquerda, nunca truncado.
    private static AlinhamentoTexto ReadAlinhamento(PdfAnnotation annot) =>
        annot.GetPdfObject().GetAsNumber(PdfName.Q)?.GetValue() switch
        {
            1.0 => AlinhamentoTexto.Centro,
            2.0 => AlinhamentoTexto.Direita,
            _ => AlinhamentoTexto.Esquerda,
        };

    /// Fix round 2: formatação do FreeText lida de volta. Família/negrito/itálico: a fonte do /AP /N que NÓS
    /// desenhamos (`/BaseFont` padrão-14 — a que aparece na tela; também conserta documentos da v2.16, cujo /DA
    /// dizia "/Courier-Oblique" para Helvetica itálico), senão o nome da fonte do /DA (outros programas, nomes
    /// curtos do Acrobat). Tamanho: o `Tf` do /DA (0 = automático = null). Cor do texto: a do /DA (`rg`/`g`,
    /// preto = `null`); /C = o espelho dela (caixa do mPDF) ou o FUNDO (`FillArgb`, revisão F1/E4). Nada legível = defaults.
    private static AnnotationData WithFreeTextFormat(AnnotationData data, PdfAnnotation annot)
    {
        var dict = annot.GetPdfObject();
        string? daFont = null; double? size = null; uint? daColor = null;
        if (dict.GetAsString(PdfName.DA)?.ToUnicodeString() is { } da)
        {
            var t = da.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            bool Num(int i, out double v) { v = 0; return i >= 0 && i < t.Length && double.TryParse(t[i], System.Globalization.NumberStyles.Float, inv, out v); }
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] == "Tf" && i >= 2 && t[i - 2].StartsWith('/') && Num(i - 1, out var sz))
                { daFont = t[i - 2][1..]; size = sz > 0 ? sz : null; }
                else if (t[i] == "rg" && Num(i - 3, out var r) && Num(i - 2, out var g) && Num(i - 1, out var b))
                    daColor = Argb(r, g, b);
                else if (t[i] == "g" && Num(i - 1, out var gray))
                    daColor = Argb(gray, gray, gray);
            }
        }
        string? apFont = null;
        var fonts = dict.GetAsDictionary(PdfName.AP)?.GetAsStream(PdfName.N)?.GetAsDictionary(PdfName.Resources)?.GetAsDictionary(PdfName.Font);
        if (fonts is not null)
            foreach (var key in fonts.KeySet())
                if (fonts.GetAsDictionary(key)?.GetAsName(PdfName.BaseFont)?.GetValue() is { } bf && StandardFonts.IsStandardFont(bf))
                { apFont = bf; break; }

        var nome = apFont ?? daFont;
        var fmt = nome is null ? ((string?)null, false, false) : FontNameToFormat(nome);
        // Revisão F1 (E4): cor do TEXTO = /DA (`rg`/`g`; preto = null, o default). /C: o espelho da cor do texto que o
        // mPDF grava (= a cor do /DA) continua sendo a cor do texto; qualquer outro /C é o FUNDO da caixa (Acrobat/
        // PDFBox) e vai para `FillArgb` — antes virava a cor do texto e o fundo sumia no lift.
        uint? texto = daColor is 0xFF000000u ? null : daColor;
        uint? c = data.ColorArgb; // /C cru (ReadColorArgb)
        bool espelho = c is not null && daColor == c;
        return data with
        {
            FontFamily = fmt.Item1, Bold = fmt.Item2, Italic = fmt.Item3, FontSizePt = size,
            ColorArgb = espelho ? c : texto,
            FillArgb = espelho ? null : c,
        };

        static uint Argb(double r, double g, double b)
        {
            static uint C(double v) => (uint)Math.Round(Math.Clamp(v, 0, 1) * 255);
            return 0xFF000000u | (C(r) << 16) | (C(g) << 8) | C(b);
        }
    }

    /// Sentinela (pós-M7): `null` quando `/C` está ausente OU vazio (0 componentes — spec PDF usa
    /// array vazio para "sem cor"/transparente), em vez do preto opaco presumido antes da revisão.
    /// Só RGB (3 componentes) é interpretado; Gray (1) e CMYK (4) também caem em `null` por ora —
    /// fora do escopo desta task (só Highlight/RGB é escrito por este módulo).
    private static uint? ReadColorArgb(PdfAnnotation annot)
    {
        var color = annot.GetColorObject();
        if (color is null || color.Size() != 3) return null;
        var f = color.ToFloatArray();
        byte r = (byte)Math.Round(Math.Clamp(f[0], 0f, 1f) * 255);
        byte g = (byte)Math.Round(Math.Clamp(f[1], 0f, 1f) * 255);
        byte b = (byte)Math.Round(Math.Clamp(f[2], 0f, 1f) * 255);
        return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
    }

    /// Espelha `ReadColorArgb`, mas para `/IC` (interior/fill, Task 1 — Plano desenho-caixa-
    /// melhorias). `GetInteriorColor()` só existe em `PdfSquareAnnotation` na hierarquia do iText
    /// 9.7 (não em `PdfMarkupAnnotation`/`PdfAnnotation` genérico — confirmado por reflexão contra
    /// itext.kernel.dll 9.7.0), daí o `is PdfSquareAnnotation` em vez de um `GetColorObject()`-like
    /// disponível pra qualquer anotação; devolve `Color` (não `PdfArray`, ao contrário da hipótese
    /// inicial do brief) — `null` quando `/IC` está ausente. `GetColorValue()` extrai os componentes
    /// 0..1 do `Color`; só RGB (3 componentes) é interpretado, mesma aritmética inversa de
    /// `ReadColorArgb` (alfa sempre 0xFF, sem opacidade no v1). try/catch -> `null`, mesmo espírito
    /// de `ResolvePageIndex` acima — um `/IC` malformado (PDF de origem externa) não derruba a
    /// leitura da anotação inteira.
    private static uint? ReadFillArgb(PdfAnnotation annot)
    {
        if (annot is not PdfSquareAnnotation square) return null;
        try
        {
            var f = square.GetInteriorColor()?.GetColorValue();
            if (f is null || f.Length != 3) return null;
            byte r = (byte)Math.Round(Math.Clamp(f[0], 0f, 1f) * 255);
            byte g = (byte)Math.Round(Math.Clamp(f[1], 0f, 1f) * 255);
            byte b = (byte)Math.Round(Math.Clamp(f[2], 0f, 1f) * 255);
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        catch (ITextException) { return null; }
    }

    /// Lê a largura de borda gravada por este módulo — 3º elemento do array `/Border [Rh Rv W]` (o
    /// formato que o ramo de escrita acima sempre grava: raios de canto 0, sem dash, só `W` varia).
    /// `GetBorder()` devolve o `PdfArray` cru (reflexão contra itext.kernel.dll 9.7.0 — não existe
    /// `GetBorderStyle()`-like dedicado em `PdfAnnotation`; `/BS /W` é a forma ALTERNATIVA do spec PDF
    /// pra largura de borda, checada como fallback pra um PDF de origem EXTERNA que use essa forma em
    /// vez de `/Border`). Ausente/tamanho errado/malformado -> `null` (mesmo espírito de `ReadFillArgb`
    /// acima — nunca derruba a leitura da anotação inteira); não distingue "nunca escrito" de "0
    /// explícito" (ambos voltam como o valor real gravado, 0 pra sem-borda).
    private static double? ReadStrokeWidth(PdfAnnotation annot)
    {
        try
        {
            var border = annot.GetBorder();
            if (border is not null && border.Size() >= 3)
                return border.GetAsNumber(2)?.DoubleValue();

            var bs = annot.GetPdfObject().GetAsDictionary(PdfName.BS);
            return bs?.GetAsNumber(PdfName.W)?.DoubleValue();
        }
        catch (ITextException) { return null; }
    }

    // --- Task 1 (Plano 3c): motor de formulários AcroForm ---------------------------------------
    // Decisões de contrato (gate por operação, HIPÓTESE + reconciliação empírica) registradas no XML
    // doc de IPdfEditor em Contract.cs — não repetidas aqui.

    /// Leitura pura, sem gate (ver Contract.cs). `GetAcroForm(doc, false)` nulo (documento sem
    /// AcroForm nenhum) -> lista vazia, mesmo padrão de `ReadOutline`/`GetOutlines(false)` nulo.
    public IReadOnlyList<FormFieldData> ReadFormFields(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            var acroForm = PdfAcroForm.GetAcroForm(doc, false);
            if (acroForm is null) return Array.Empty<FormFieldData>();

            var result = new List<FormFieldData>();
            foreach (var pair in acroForm.GetAllFormFields())
                result.Add(BuildFormFieldData(pair.Key, pair.Value, doc));
            return result;
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
    }

    /// Detector de PRESENÇA da chave `/XFA` no dicionário CRU do AcroForm — NUNCA instancia
    /// `PdfAcroForm` (ver ACHADO EMPÍRICO em Contract.cs: `PdfAcroForm.GetAcroForm` relendo um `/XFA`
    /// mesmo dummy LANÇA, porque tenta parsear como XML incondicionalmente). Leitura pura, sem gate.
    public bool HasXfa(byte[] pdf)
    {
        try
        {
            using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
            return HasXfaKey(doc); // extraído (Important 2, revisão) — mesmo detector usado por CountSignatures
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
    }

    public byte[] SetFormFields(byte[] pdf, IReadOnlyDictionary<string, string> values)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                var acroForm = PdfAcroForm.GetAcroForm(doc, false);

                // TODAS as entradas validadas (existe + não é readonly + valor pertence às opções pra
                // Radio/Combo/ListBox) ANTES de escrever QUALQUER campo — mesmo espírito de
                // RotatePages/DeletePages/SplitByRanges (nunca aplica metade de um pedido).
                var toSet = new List<(PdfFormField Field, string Value)>();
                foreach (var (name, value) in values)
                {
                    var field = acroForm?.GetField(name);
                    if (field is null)
                        throw new ArgumentException(
                            $"Campo de formulário não encontrado: '{name}'.", nameof(values));
                    if (field.IsReadOnly())
                        throw new ArgumentException(
                            $"Campo '{name}' é somente leitura — não é possível definir valor.", nameof(values));

                    var type = MapFormFieldType(field);
                    // Review (Task 1 fix): FormFieldType.Other cobre push button e campo de
                    // assinatura — os 2 são ALCANÇÁVEIS aqui (nenhum outro guard os bloqueia antes:
                    // um botão não é readonly por padrão, e um placeholder de assinatura AINDA NÃO
                    // assinado não tem `/V` de assinatura real, então `HasSignatures`/o gate de
                    // documento assinado não pega — sonda ao vivo confirmou os 2, ver task-1-report.md
                    // "## Fix"). Sem esta recusa, `field.SetValue(string)` (herdado de PdfFormField)
                    // NÃO lança pra nenhum dos 2: no push button o valor é silenciosamente descartado
                    // (`GetValueAsString()` continua vazio depois — perda silenciosa, sem sinal pro
                    // chamador); no campo de assinatura a string crua é gravada em `/V` como
                    // `PdfString` — um `/V` poluído nesse campo é um risco real porque o Plano 4 vai
                    // ASSINAR esses mesmos placeholders depois (a chave que deveria só existir com
                    // conteúdo de assinatura de verdade, nunca com lixo de formulário).
                    if (type == FormFieldType.Other)
                        throw new ArgumentException(
                            $"Campo '{name}' não é preenchível (botão ou assinatura).", nameof(values));
                    if (type is FormFieldType.Radio or FormFieldType.Combo or FormFieldType.ListBox)
                    {
                        var options = ReadOptions(field, type);
                        if (!options.Contains(value))
                            throw new ArgumentException(
                                $"Valor '{value}' inválido para o campo '{name}' — opções válidas: " +
                                $"{string.Join(", ", options)}.", nameof(values));
                    }
                    toSet.Add((field, value));
                }

                // SetValue(string) de 1 argumento regenera a aparência por default (sonda ao vivo —
                // ver Contract.cs) — nenhum SetGenerateAppearance explícito é necessário aqui.
                foreach (var (field, value) in toSet)
                    field.SetValue(value);
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// `FlattenFields()` (sem argumentos) — sonda ao vivo confirmou que remove o AcroForm inteiro E
    /// os widgets das páginas quando não sobra nenhum campo (ver Contract.cs). Documento sem AcroForm
    /// -> no-op (mesmo espírito de StripSignatures), nunca lança.
    public byte[] FlattenForm(byte[] pdf)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                var acroForm = PdfAcroForm.GetAcroForm(doc, false);
                acroForm?.FlattenFields();
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    /// Checkbox E radio são AMBOS `PdfButtonFormField` (`/FT /Btn`) — distinguidos por
    /// `IsRadio()`/`IsPushButton()` (nenhum dos 2 -> Checkbox, ver reconciliação em Contract.cs);
    /// Combo/ListBox são AMBOS `PdfChoiceFormField` (`/FT /Ch`) — distinguidos por `IsCombo()`.
    /// `PdfSignatureFormField` e qualquer outro tipo não reconhecido caem em `Other`.
    private static FormFieldType MapFormFieldType(PdfFormField field) => field switch
    {
        PdfTextFormField => FormFieldType.Text,
        PdfChoiceFormField choice => choice.IsCombo() ? FormFieldType.Combo : FormFieldType.ListBox,
        PdfButtonFormField button => button.IsRadio() ? FormFieldType.Radio
            : button.IsPushButton() ? FormFieldType.Other
            : FormFieldType.Checkbox,
        _ => FormFieldType.Other,
    };

    /// Ver XML doc de `FormFieldData.Options` em Contract.cs: Combo/ListBox -> valores do menu (na
    /// ordem do PDF); Checkbox/Radio -> estados "on" possíveis, SEM "Off"; Text/Other -> vazia.
    /// `GetAppearanceStates()` no campo PAI já devolve a UNIÃO dos estados de TODOS os widgets-filho
    /// pra Radio (sonda ao vivo — ver Contract.cs), não precisa iterar `GetKids()` manualmente.
    private static IReadOnlyList<string> ReadOptions(PdfFormField field, FormFieldType type)
    {
        if (type is FormFieldType.Combo or FormFieldType.ListBox && field is PdfChoiceFormField choice)
        {
            var arr = choice.GetOptions();
            if (arr is null) return Array.Empty<string>();
            var list = new List<string>(arr.Size());
            for (int i = 0; i < arr.Size(); i++)
            {
                // Cada opção pode ser um PdfString simples OU um PdfArray [exportValue, displayText]
                // (a forma que `ChoiceFormFieldBuilder.SetOptions(string[][])` produziria) — este
                // módulo só ESCREVE a forma simples (flat), mas a LEITURA trata as 2 formas pra não
                // quebrar num PDF de origem externa com opções [valor, rótulo]: usa o PRIMEIRO
                // elemento (export value) nesse caso.
                var entry = arr.Get(i);
                if (entry is PdfArray pair && pair.Size() > 0)
                    list.Add(pair.Get(0) is PdfString pairStr ? pairStr.ToUnicodeString() : pair.Get(0).ToString()!);
                else if (entry is PdfString s)
                    list.Add(s.ToUnicodeString());
            }
            return list;
        }
        if (type is FormFieldType.Checkbox or FormFieldType.Radio)
        {
            var states = field.GetAppearanceStates();
            return states is null ? Array.Empty<string>() : states.Where(s => s != "Off").Distinct().ToArray();
        }
        return Array.Empty<string>();
    }

    /// `WidgetRect`/`PageIndex`: retângulo e página do PRIMEIRO widget do campo (`GetWidgets()[0]`),
    /// no frame EXIBIDO (rotação + CropBox) — ver decisão de contrato em `FormFieldData.WidgetRect`
    /// (Contract.cs). `GetWidgets()` cobre tanto o caso "campo terminal = o próprio widget" (Text/
    /// Checkbox/Combo — `GetKids()` nulo) quanto "campo com kids-widget" (Radio — `GetKids()` tem os
    /// botões) numa só chamada, mesmo pra Radio onde `GetKids()` sozinho não bastaria.
    private static FormFieldData BuildFormFieldData(string name, PdfFormField field, PdfDocument doc)
    {
        var type = MapFormFieldType(field);
        var options = ReadOptions(field, type);

        var widgets = field.GetWidgets();
        PdfQuad? widgetRect = null;
        int pageIndex = 0;
        if (widgets is { Count: > 0 })
        {
            var widget = widgets[0];
            var rect = widget.GetRectangle()?.ToRectangle();
            var page = widget.GetPage();
            // Frame EXIBIDO (fix/markup-cropbox): relativo à origem da CropBox ∩ MediaBox (ver `PageFrame`
            // e AnnotationData) — o App desenha o destaque do campo nesse frame. Sem página resolvida
            // (residual), fica no espaço do usuário como antes.
            // Páginas giradas (Task 3 do plano páginas-giradas): o /Rect do widget está no espaço do usuário;
            // `DisplayFrame` o leva ao frame EXIBIDO (rotação + origem). Rotação 0 = `rel - origem`, como antes.
            if (rect is not null)
            {
                var userRect = new PdfQuad(rect.GetLeft(), rect.GetBottom(), rect.GetRight(), rect.GetTop());
                if (page is not null)
                    widgetRect = PageFrame.Frame(page).ToDisplayed(userRect);
                else
                    widgetRect = userRect;
            }
            if (page is not null)
            {
                int pageNumber = doc.GetPageNumber(page);
                if (pageNumber > 0) pageIndex = pageNumber - 1;
            }
        }

        return new FormFieldData(name, type, field.GetValueAsString(), options, pageIndex, widgetRect, field.IsReadOnly());
    }

    // --- Task 1 (Plano 7): motor ImageToPdf ------------------------------------------------------
    // Decisões de contrato (arquitetura, HIPÓTESE + reconciliação empírica via probe project) registradas
    // no XML doc de IPdfEditor.ImageToPdf/IsSupportedImage em Contract.cs — não repetidas aqui.

    /// Mensagem COMPARTILHADA (decisão do brief) pra "não é um JPG/PNG utilizável" — cobre magic bytes
    /// desconhecidos (BMP/GIF/etc.) E bytes corrompidos com magic bytes válidos que o iText não
    /// decodifica: o usuário não precisa saber a causa exata, só o que fazer (usar JPG ou PNG).
    private const string UnsupportedImageMessage = "Formato de imagem não suportado. Use JPG ou PNG.";

    /// Teto de pixels suportado por `ImageToPdf` — ver justificativa MEDIDA no comentário do call site.
    private const long MaxImagePixels = 50_000_000; // 50 megapixels

    private static PdfEditingException OversizedImageException() => new(
        $"Imagem excede o limite de {MaxImagePixels / 1_000_000}MP suportado. Use uma imagem menor.");

    /// Sniff por magic bytes — ver XML doc em Contract.cs. Puro, sem I/O, sem iText.
    public bool IsSupportedImage(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 4) return false;
        if (bytes[0] == 0xFF && bytes[1] == 0xD8) return true; // JPEG: SOI
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true; // PNG
        return false;
    }

    /// Task 3 (Plano 7) — ver XML doc em Contract.cs. Reusa TryReadJpegSofInfo/TryReadPngDimensions
    /// (mesmos parsers overflow-safe de ImageToPdf, NUNCA reimplementados aqui) — nenhuma mudança no
    /// código de ImageToPdf em si (zero risco de regressão no teto já revisado/hardenizado lá).
    public bool IsWithinImagePixelLimit(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 4) return true; // sem opinião — IsSupportedImage decide formato
        bool isJpeg = bytes[0] == 0xFF && bytes[1] == 0xD8;
        if (isJpeg)
        {
            // SOF ilegível/truncado -> sem opinião (mesmo fail-open de ImageToPdf: segue pro decode real).
            return !TryReadJpegSofInfo(bytes, out int width, out int height, out _) || (long)width * height <= MaxImagePixels;
        }
        if (TryReadPngDimensions(bytes, out long pngWidth, out long pngHeight))
            // Checagem por DIMENSÃO INDIVIDUAL antes do produto — mesma proteção contra overflow de 32
            // bits (C3, task-1-report.md) que ImageToPdf já aplica pro mesmo par de valores.
            return pngWidth <= MaxImagePixels && pngHeight <= MaxImagePixels && pngWidth * pngHeight <= MaxImagePixels;
        return true; // IHDR ilegível/truncado -> sem opinião
    }

    /// Task 3 (Plano 7) — ver XML doc em Contract.cs. Reusa ReadJpegExifOrientationRotation (mesmo
    /// parser TIFF/IFD0 de ImageToPdf, nunca reimplementado aqui).
    public int ReadJpegExifOrientation(byte[] image) =>
        image is { Length: >= 2 } && image[0] == 0xFF && image[1] == 0xD8
            ? ReadJpegExifOrientationRotation(image)
            : 0;

    public byte[] ImageToPdf(byte[] image) => ImagesToPdf([image]);

    /// Abrir imagens (Task 1) — ver XML doc em Contract.cs. STREAMING (I3d da revisão): a sequência é
    /// consumida 1 item por vez e cada página ANTERIOR é descarregada no stream de saída (`Flush(true)`,
    /// imagem inclusa) antes de preparar a próxima — o pico de memória não cresce com o nº de páginas
    /// (só a saída cresce). TUDO-OU-NADA mantido: qualquer exceção (da preparação, do iText ou da própria
    /// sequência — o App decodifica quadros sob demanda) aborta e NADA é devolvido. O fechamento do
    /// documento no caminho de erro é "melhor esforço" e engolido: com 0 páginas o iText lança "documento
    /// sem páginas", que não pode mascarar a falha original. Com 1 imagem nenhuma página é descarregada
    /// antes do fechamento — mesmos bytes que `ImageToPdf` sempre produziu.
    public byte[] ImagesToPdf(IEnumerable<byte[]> images)
    {
        ArgumentNullException.ThrowIfNull(images);

        using var output = new MemoryStream();
        try
        {
            var doc = new PdfDocument(new PdfWriter(output));
            try
            {
                PdfPage? previous = null;
                foreach (var image in images)
                {
                    var p = PrepareImagePage(image);
                    previous?.Flush(true);
                    var page = doc.AddNewPage(new PageSize((float)p.CorrectedWidthPt, (float)p.CorrectedHeightPt));
                    var canvas = new PdfCanvas(page);
                    var localRect = new Rectangle(0, 0, (float)p.RawWidthPt, (float)p.RawHeightPt);
                    if (p.Rotation == 0)
                    {
                        canvas.AddImageFittedIntoRectangle(p.Image, localRect, false);
                    }
                    else
                    {
                        var m = ComputeRotationMatrix(p.Rotation, p.RawWidthPt, p.RawHeightPt);
                        canvas.SaveState();
                        canvas.ConcatMatrix(m.A, m.B, m.C, m.D, m.E, m.F);
                        canvas.AddImageFittedIntoRectangle(p.Image, localRect, false);
                        canvas.RestoreState();
                    }
                    previous = page;
                }
                if (previous is null) throw new ArgumentException("Nenhuma imagem para converter.", nameof(images));
            }
            catch
            {
                try { doc.Close(); } catch { /* melhor esforço — ver XML doc acima */ }
                throw;
            }
            doc.Close();
        }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    public byte[] SvgToPdf(byte[] svg) => SvgConversion.ToPdf(svg);

    public byte[] TextoParaPdf(string texto) => TextoConversion.TextoParaPdf(texto);

    public byte[] CsvParaPdf(IReadOnlyList<IReadOnlyList<string>> linhas, bool temCabecalho, IReadOnlyList<string>? preambulo = null) =>
        TextoConversion.CsvParaPdf(linhas, temCabecalho, preambulo);

    public byte[] DocumentoFormatadoParaPdf(DocumentoFormatado documento) => DocumentoFormatadoConversion.ParaPdf(documento);

    /// Uma página de imagem JÁ validada e dimensionada (núcleo de `ImageToPdf`, sem escrever nada).
    private readonly record struct PreparedImagePage(
        ImageData Image, double RawWidthPt, double RawHeightPt, double CorrectedWidthPt, double CorrectedHeightPt, int Rotation);

    private PreparedImagePage PrepareImagePage(byte[] image)
    {
        if (!IsSupportedImage(image))
            throw new PdfEditingException(UnsupportedImageMessage);

        bool isJpeg = image[0] == 0xFF && image[1] == 0xD8;

        // C2 (revisão pré-merge, task-1-report.md "## Fix"): CMYK e teto de pixels são decididos por
        // VARREDURA DE HEADER (sem iText, sem decodificar) ANTES de `ImageDataFactory.Create` — medido
        // que o decode (sobretudo PNG com alpha, que o iText separa em SMask) já é o trabalho CARO que
        // o teto existe pra evitar; checar DEPOIS de já ter pago esse custo derrota o propósito.
        //
        // JPEG: `sofWidth`/`sofHeight` vêm de campos de 2 bytes do SOF (0..65535 cada, ver
        // `TryReadJpegSofInfo`) — o PRODUTO máximo possível é 65535*65535 ≈ 4.29e9, MUITO abaixo de
        // `long.MaxValue` (~9.22e18): estruturalmente IMUNE ao overflow que atingiu o ramo PNG abaixo
        // (não precisa do mesmo tratamento — não há combinação de bytes de SOF que overflowe `long`).
        if (isJpeg)
        {
            if (TryReadJpegSofInfo(image, out int sofWidth, out int sofHeight, out int sofComponents))
            {
                if (sofComponents == 4)
                    throw new PdfEditingException("JPEG CMYK não é suportado.");
                if ((long)sofWidth * sofHeight > MaxImagePixels)
                    throw OversizedImageException();
            }
            // SOF ilegível/truncado: segue pro Create() abaixo — recusa por corrupção, ou (se decodificar
            // mesmo assim) cai na rede de segurança pós-Create abaixo.
        }
        else if (TryReadPngDimensions(image, out long pngWidth, out long pngHeight))
        {
            // C3 (revisão pós-merge, task-1-report.md "## Fix" — CRÍTICO, achado real do revisor): PNG
            // IHDR é campo de 4 bytes cada (width/height até 0xFFFFFFFF = 4294967295) — o produto de
            // dois valores nesse tamanho (~1.84e19) EXCEDE `long.MaxValue` (~9.22e18) e OVERFLOWA pra
            // NEGATIVO em aritmética `long` padrão (unchecked); `pngWidth*pngHeight > MaxImagePixels`
            // comparado contra um produto negativo nunca dispara — um PNG hostil com as duas dimensões
            // no máximo de 32 bits atravessava o teto inteiro. Fix: comparar CADA dimensão
            // INDIVIDUALMENTE contra o teto ANTES de multiplicar — por construção, se os dois checks
            // individuais passam (nenhuma dimensão sozinha excede `MaxImagePixels`=50_000_000), o
            // produto máximo possível é 50_000_000² = 2.5e15, muito abaixo de `long.MaxValue`, então a
            // multiplicação seguinte NUNCA overflowa.
            if (pngWidth > MaxImagePixels || pngHeight > MaxImagePixels || pngWidth * pngHeight > MaxImagePixels)
                throw OversizedImageException();
        }

        ImageData imageData;
        try { imageData = ImageDataFactory.Create(image); }
        catch (ITextException ex) { throw new PdfEditingException(UnsupportedImageMessage, ex); }

        // C3 (revisão pós-merge — mesmo achado acima): um PNG com IHDR 0xFFFFFFFF×0xFFFFFFFF SEM IDAT
        // sobrevive à checagem de header acima (bloqueada pelo overflow) E o iText devolve `GetWidth()/
        // GetHeight() == -1` pra essa imagem degenerada (lê o campo de 4 bytes como `int` SINALIZADO —
        // 0xFFFFFFFF vira -1) — sem esta checagem, `pixelCount = (-1)*(-1) = 1` passaria a rede de
        // segurança abaixo TAMBÉM, produzindo silenciosamente um PDF com `/MediaBox [0 0 -0.75 -0.75]`
        // (dimensões NEGATIVAS, documento inválido). Dimensão não-positiva nunca é uma imagem válida —
        // recusa tipada ANTES de calcular qualquer coisa a partir dela.
        if (imageData.GetWidth() <= 0 || imageData.GetHeight() <= 0)
            throw new PdfEditingException("Imagem inválida (dimensões inconsistentes).");

        // Rede de segurança (defesa em profundidade — mesmo espírito do StripSignatures "defensivo" em
        // ExtractPages/MergeDocuments): só dispara se a varredura de header acima não conseguiu ler as
        // dimensões (arquivo malformado que o iText ainda assim decodificou).
        long pixelCount = (long)imageData.GetWidth() * (long)imageData.GetHeight();
        if (pixelCount > MaxImagePixels)
            throw OversizedImageException();

        double dpiX = imageData.GetDpiX() > 0 ? imageData.GetDpiX() : 96;
        double dpiY = imageData.GetDpiY() > 0 ? imageData.GetDpiY() : 96;
        double rawWidthPt = imageData.GetWidth() * 72.0 / dpiX;
        double rawHeightPt = imageData.GetHeight() * 72.0 / dpiY;

        // Minor (revisão pré-merge, task-1-report.md "## Fix"): PISO de tamanho de página — achado
        // REAL do teste `ImageToPdf_OnePixelImage_...` (imagem 1x1 @ fallback 96dpi = 0.75x0.75pt):
        // `Docnet.Core.Readers.IPageReader.GetPageWidth()/GetPageHeight()` (confirmado via reflexão
        // sobre Docnet.Core.dll) devolvem `int` — um MediaBox de 0.75pt, escrito CORRETAMENTE pelo
        // iText (confirmado inspecionando o PDF bruto: `/MediaBox[0 0 0.75 0.75]`), TRUNCA pra 0 no
        // motor de render que este app usa de verdade (`mPdf.Rendering`/PDFium), produzindo uma
        // página tecnicamente válida mas INUTILIZÁVEL (invisível/degenerada em qualquer tela do app).
        // `MinPageDimensionPt` escala as 2 dimensões PROPORCIONALMENTE (nunca distorce, nunca reduz)
        // só o suficiente pra garantir que nenhuma fique abaixo do que o motor consegue reportar —
        // margem de 2pt (não 1pt cravado) contra imprecisão de ponto flutuante na trilha DPI->pt.
        const double MinPageDimensionPt = 2.0;
        double growScale = Math.Max(1.0, Math.Max(MinPageDimensionPt / rawWidthPt, MinPageDimensionPt / rawHeightPt));
        if (growScale > 1.0) { rawWidthPt *= growScale; rawHeightPt *= growScale; }

        int rotation = isJpeg ? ReadJpegExifOrientationRotation(image) : 0;

        // I3 (revisão pré-merge, task-1-report.md "## Fix" — "o /Rotate collision"): a página do PDF
        // resultante NUNCA gira (/Rotate fica 0 SEMPRE) — invariante ASSERTADO por teste. Girar a página
        // (abordagem anterior, `PdfPage.SetRotation`) fazia, na época, o gate de rotação do Plano 3b
        // bloquear anotação/assinatura em QUALQUER foto de celular convertida com EXIF != 1 (gate REMOVIDO
        // depois, no plano páginas-giradas). Continua valendo: a foto vira uma página COMUM, sem /Rotate que
        // o usuário teria de "desgirar" no Organizar ou que imposição/OCR teriam de compensar. Fix por CONSTRUÇÃO:
        // a correção de EXIF é aplicada via MATRIZ DE TRANSFORMAÇÃO no desenho da imagem
        // (`PdfCanvas.ConcatMatrix`), nunca via `PdfPage.SetRotation` — ver `ComputeRotationMatrix` pra
        // derivação explícita. A página nasce DIRETO no tamanho CORRIGIDO (upright); só o desenho da
        // imagem dentro dela é rotacionado.
        bool swapDims = rotation is 90 or 270;
        double correctedWidthPt = swapDims ? rawHeightPt : rawWidthPt;
        double correctedHeightPt = swapDims ? rawWidthPt : rawHeightPt;

        return new PreparedImagePage(imageData, rawWidthPt, rawHeightPt, correctedWidthPt, correctedHeightPt, rotation);
    }

    /// Matriz `[a b c d e f]` (convenção PDF/`PdfCanvas.ConcatMatrix` — confirmado via XML doc de
    /// itext.kernel.dll 9.7.0: `x' = a*x + c*y + e`, `y' = b*x + d*y + f`) que rotaciona `rotation`
    /// graus HORÁRIOS o retângulo LOCAL (0,0)-(w0,h0) — onde `w0`/`h0` = `rawWidthPt`/`rawHeightPt`,
    /// o tamanho NATURAL (pré-correção) da imagem, o mesmo retângulo que `AddImageFittedIntoRectangle`
    /// sempre recebeu — e traduz o resultado pra caber exatamente em (0,0)-(w0,h0) [180°] ou
    /// (0,0)-(h0,w0) [90°/270°, dimensões trocadas]. Derivação (mapeamento dos 4 cantos do retângulo
    /// local pro retângulo final, espaço PDF y-para-cima):
    ///   90°:  (x,y) -> (y, w0-x)     => a=0  b=-1 c=1  d=0  e=0  f=w0   (span final: x'∈[0,h0] y'∈[0,w0])
    ///   180°: (x,y) -> (w0-x, h0-y)  => a=-1 b=0  c=0  d=-1 e=w0 f=h0   (span final: x'∈[0,w0] y'∈[0,h0])
    ///   270°: (x,y) -> (h0-y, x)     => a=0  b=1  c=-1 d=0  e=h0 f=0    (span final: x'∈[0,h0] y'∈[0,w0])
    /// Verificado empiricamente (mesma fixture Orientation=6 usada pra reconciliar a HIPÓTESE original,
    /// ver Contract.cs): o render via PDFium desta matriz bate cor-a-cor, pixel a pixel, com o que
    /// `PdfPage.SetRotation` produzia antes do fix I3 — só que agora `/Rotate` da página fica 0.
    private static (double A, double B, double C, double D, double E, double F) ComputeRotationMatrix(
        int rotation, double w0, double h0) => rotation switch
    {
        90 => (0, -1, 1, 0, 0, w0),
        180 => (-1, 0, 0, -1, w0, h0),
        270 => (0, 1, -1, 0, h0, 0),
        _ => (1, 0, 0, 1, 0, 0), // 0° — ImageToPdf nunca chama ComputeRotationMatrix pra este caso; identidade defensiva
    };

    /// EXIF Orientation (tag 0x0112) de um JPEG — parser COMPACTO do segmento APP1/TIFF, byte a byte,
    /// sem pacote novo (achado empírico via probe, ver Contract.cs: iText não lê este tag sozinho).
    /// Devolve os graus de rotação HORÁRIA que `ComputeRotationMatrix` precisa aplicar pra corrigir:
    /// Orientation 1 (normal) ou ausente -> 0; 3 -> 180; 6 -> 90; 8 -> 270. Valores com espelhamento
    /// (2/4/5/7) -> 0 (residual documentado, fora do escopo v1 — o brief só exige os 4 casos de
    /// rotação pura, que cobrem o cenário real de foto de celular). Qualquer segmento malformado
    /// devolve 0 (defesa em profundidade — nunca lança; um EXIF quebrado não pode derrubar a
    /// conversão inteira, mesmo espírito de `ResolvePageIndex` em ReadOutline).
    private static int ReadJpegExifOrientationRotation(byte[] jpeg)
    {
        int i = 2; // após SOI (FF D8)
        while (i + 4 <= jpeg.Length && jpeg[i] == 0xFF)
        {
            byte marker = jpeg[i + 1];
            if (marker == 0xD9 || marker == 0xDA) break; // EOI ou SOS (dados de scan) — EXIF sempre vem antes
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; } // TEM/RSTn: sem tamanho
            // (a checagem `i+4>jpeg.Length` que existia aqui era CÓDIGO MORTO — revisão pré-merge: a
            // condição do `while` acima já garante `i+4<=jpeg.Length` neste ponto, sempre; removida.)
            int segLen = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (segLen < 2) break; // segmento malformado — nunca deveria acontecer num JPEG válido
            if (marker == 0xE1) // APP1 — candidato a EXIF ("Exif\0\0" + TIFF)
            {
                int payloadStart = i + 4;
                if (payloadStart + 6 <= jpeg.Length &&
                    jpeg[payloadStart] == 'E' && jpeg[payloadStart + 1] == 'x' && jpeg[payloadStart + 2] == 'i' &&
                    jpeg[payloadStart + 3] == 'f' && jpeg[payloadStart + 4] == 0 && jpeg[payloadStart + 5] == 0)
                {
                    int rotation = ParseTiffOrientationRotation(jpeg, payloadStart + 6);
                    if (rotation != 0) return rotation;
                }
            }
            i += 2 + segLen;
        }
        return 0;
    }

    /// TIFF/IFD0 dentro do payload EXIF — procura o tag Orientation (0x0112, tipo SHORT) e devolve a
    /// rotação horária correspondente (ver mapeamento em `ReadJpegExifOrientationRotation`).
    ///
    /// C1 (revisão pré-merge, task-1-report.md "## Fix" — CRÍTICO, achado real de fuzzing): o offset
    /// de IFD0 (`ifd0Offset`) vem de 4 bytes NÃO CONFIÁVEIS do arquivo — qualquer valor de 32 bits é
    /// "válido" sintaticamente. A versão anterior fazia `int ifd0Start = tiffStart + ifd0Offset;` em
    /// aritmética `int`: um `ifd0Offset` grande o bastante (próximo de `int.MaxValue`) faz
    /// `ifd0Start` OVERFLOWAR pra um valor ainda positivo e pequeno (passa despercebido pelo guard
    /// `ifd0Start < 0`), mas a checagem SEGUINTE (`ifd0Start + 2 > jpeg.Length`) overflowava DE NOVO
    /// pra um número bem negativo — `negativo > jpeg.Length` é sempre falso, então os DOIS guards
    /// davam falso positivo de "dentro dos limites" e `jpeg[ifd0Start]` lançava `IndexOutOfRangeException`
    /// CRUA, escapando de `ImageToPdf` sem nunca virar `PdfEditingException` (reproduzido pelo revisor
    /// com um JPEG hostil artesanal). Fix: TODA a aritmética de offset/limite desta função roda em
    /// `long` (`ReadUInt32` abaixo devolve `long`, nunca `int`, especificamente pra este caso —
    /// carrega o valor UNSIGNED de 32 bits completo sem jamais virar negativo por overflow de sinal;
    /// `long` tem margem de sobra pra somar qualquer combinação de valores de 32 bits sem overflowar).
    /// Só depois de VALIDAR (`entryStart + 12 <= jpeg.Length`, em `long`) um offset converte de volta
    /// pra `int` — nesse ponto já é seguro por construção (bounded por `jpeg.Length`, que é `int`).
    private static int ParseTiffOrientationRotation(byte[] jpeg, int tiffStart)
    {
        if (tiffStart + 8 > jpeg.Length) return 0;
        bool bigEndian = jpeg[tiffStart] == 'M' && jpeg[tiffStart + 1] == 'M';
        bool littleEndian = jpeg[tiffStart] == 'I' && jpeg[tiffStart + 1] == 'I';
        if (!bigEndian && !littleEndian) return 0;

        long ifd0Offset = ReadUInt32(jpeg, tiffStart + 4, bigEndian); // 0..4294967295 — NUNCA negativo
        long ifd0Start = tiffStart + ifd0Offset; // aritmética em `long`: sem risco de overflow (ver acima)
        if (ifd0Start + 2 > jpeg.Length) return 0; // ifd0Start já é sempre >= tiffStart >= 0

        int entryCount = ReadUInt16(jpeg, (int)ifd0Start, bigEndian); // seguro: ifd0Start+2<=jpeg.Length validado acima
        for (int e = 0; e < entryCount; e++)
        {
            long entryStart = ifd0Start + 2 + (long)e * 12; // long: e*12 sozinho não overflowaria, mas
                                                              // somado a um ifd0Start hostil poderia.
            if (entryStart + 12 > jpeg.Length) break;
            int entryStartInt = (int)entryStart; // seguro agora: validado < jpeg.Length (que é int)
            int tag = ReadUInt16(jpeg, entryStartInt, bigEndian);
            if (tag != 0x0112) continue;
            int type = ReadUInt16(jpeg, entryStartInt + 2, bigEndian);
            if (type != 3) return 0; // esperado SHORT — outro tipo é malformado, sem correção
            int orientation = ReadUInt16(jpeg, entryStartInt + 8, bigEndian); // cabe nos 2 primeiros bytes do campo de 4
            return orientation switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 }; // 1=normal; 2/4/5/7=espelhado, fora de escopo v1
        }
        return 0;
    }

    /// Varredura crua (sem iText) do marcador SOF (Start Of Frame — 0xC0-0xCF, exceto 0xC4/0xC8/0xCC
    /// que não são SOF de verdade: DHT/JPG/DAC) de um JPEG — devolve largura/altura/nº de componentes
    /// de cor DIRETO do header, sem decodificar nada. Usado tanto pelo detector de CMYK (nº de
    /// componentes==4, ver `IsCmykJpeg`) quanto pelo teto de pixels em `ImageToPdf` (C2 da revisão —
    /// precisa saber o tamanho ANTES de chamar `ImageDataFactory.Create`, o trabalho caro que o teto
    /// existe pra evitar). `false` quando o SOF não é encontrado ou o header está truncado — chamador
    /// trata como "sem informação confiável", nunca lança.
    private static bool TryReadJpegSofInfo(byte[] jpeg, out int width, out int height, out int numComponents)
    {
        width = 0; height = 0; numComponents = 0;
        int i = 2; // após SOI (FF D8)
        while (i + 4 <= jpeg.Length && jpeg[i] == 0xFF)
        {
            byte marker = jpeg[i + 1];
            if (marker == 0xD9 || marker == 0xDA) break; // EOI ou SOS — SOF sempre vem antes
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; } // TEM/RSTn: sem tamanho
            int segLen = (jpeg[i + 2] << 8) | jpeg[i + 3];
            if (segLen < 2) break;
            bool isSof = marker is >= 0xC0 and <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                int payloadStart = i + 4; // precisão(1) + altura(2) + largura(2) + nComponentes(1)
                if (payloadStart + 6 > jpeg.Length) return false; // header truncado — sem dado confiável
                height = (jpeg[payloadStart + 1] << 8) | jpeg[payloadStart + 2];
                width = (jpeg[payloadStart + 3] << 8) | jpeg[payloadStart + 4];
                numComponents = jpeg[payloadStart + 5];
                return true;
            }
            i += 2 + segLen;
        }
        return false;
    }

    /// FIX (revisão pós-merge da Task 3, Plano 7) — ver XML doc em Contract.cs. Era `private static`,
    /// NUNCA chamado por nada (`ImageToPdf` sempre checou `sofComponents == 4` inline, direto, sem
    /// passar por este helper) — promovido a instância pública pra virar a implementação de
    /// `IPdfEditor.IsCmykJpeg`, reusando `TryReadJpegSofInfo` (nunca reimplementado). Null/curto demais
    /// -> `false` (mesmo fail-safe de `IsWithinImagePixelLimit`) — sem essa guarda, `bytes.Length`
    /// dentro de `TryReadJpegSofInfo` lançaria `NullReferenceException` crua pra um `bytes` nulo.
    public bool IsCmykJpeg(byte[] bytes)
    {
        if (bytes is not { Length: >= 4 } || bytes[0] != 0xFF || bytes[1] != 0xD8) return false; // não é JPEG -> não pode ser CMYK
        return TryReadJpegSofInfo(bytes, out _, out _, out int numComponents) && numComponents == 4;
    }

    // --- Task 3 (Plano 15): camada de texto invisível de OCR ------------------------------------
    // Decisões de contrato (gate, mapeamento px→pt, rotação, invisível) registradas no XML doc de
    // IPdfEditor.ApplyOcrTextLayer em Contract.cs — não repetidas aqui.

    /// Grava a camada de texto invisível (render mode 3) por página. GATE de assinatura + validação
    /// de TODOS os `PageIndex` ANTES de gravar qualquer coisa (mesmo espírito de RotatePages/
    /// SetFormFields — nunca aplica metade de um pedido). A rotação (baseline EXIBIDA -> `Tm` no espaço do
    /// usuário, texto em pé) está em `DisplayFrame.TextMatrix` (PageFrame.cs — tabela da derivação lá).
    public byte[] ApplyOcrTextLayer(byte[] pdf, IReadOnlyList<OcrTextLayer> layers)
    {
        using var input = new MemoryStream(pdf);
        using var output = new MemoryStream();
        try
        {
            using (var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output)))
            {
                GuardAgainstSignedDocument(doc);
                // TODOS os índices validados ANTES de gravar QUALQUER texto — nunca grava metade das
                // páginas e falha na outra metade (mesma disciplina de RotatePages/DeletePages).
                foreach (var layer in layers) ValidatePageIndex(doc, layer.PageIndex);

                // Fonte padrão Helvetica (uma das 14 fontes-base do PDF — sem embutir bytes de fonte).
                // Basta pra busca/seleção: o glifo nunca é PINTADO (render mode 3 INVISIBLE), só a
                // string e a posição importam. Criada 1x e reusada em todas as páginas deste doc.
                var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);

                foreach (var layer in layers)
                {
                    if (layer.Boxes is null || layer.Boxes.Count == 0) continue;
                    // Sem dimensão-fonte confiável não há como calcular a escala px→pt — pula a página
                    // inteira (defesa em profundidade; o App sempre preenche estes valores).
                    if (layer.SourceWidthPx <= 0 || layer.SourceHeightPx <= 0) continue;

                    var page = doc.GetPage(layer.PageIndex + 1); // iText 1-based; contrato 0-based
                    // fix/markup-cropbox: o bitmap do OCR é a página EXIBIDA — o PDFium rasteriza a
                    // CropBox recortada pela MediaBox, não a MediaBox. Escala e origem vêm dessa caixa
                    // (`PageFrame`); sem /CropBox é a própria MediaBox (comportamento intocado).
                    // Páginas giradas (2026-10-13): o frame (caixa + origem + `/Rotate` normalizado) vem da
                    // transformação ÚNICA exibido↔usuário (`DisplayFrame`, PageFrame.cs).
                    var frame = PageFrame.Frame(page);

                    // O bitmap de OCR foi rasterizado NA orientação EXIBIDA (PDFium já aplica /Rotate):
                    // para 90/270 a largura-exibida corresponde à ALTURA do MediaBox e vice-versa.
                    double dispWpt = frame.DisplayedWidth;
                    double dispHpt = frame.DisplayedHeight;
                    double fatorX = dispWpt / layer.SourceWidthPx;
                    double fatorY = dispHpt / layer.SourceHeightPx;

                    var canvas = new PdfCanvas(page);
                    // q..Q em volta da camada: `Tz`/`Tr`/`Tf` são estado GRÁFICO (sobrevivem ao ET) — sem
                    // isto vazariam para qualquer conteúdo acrescentado depois na página.
                    canvas.SaveState();
                    foreach (var box in layer.Boxes)
                    {
                        if (string.IsNullOrWhiteSpace(box.Text)) continue; // texto vazio -> nada a gravar

                        // Baseline da caixa no espaço EXIBIDO (y para CIMA, origem inferior-esquerda do
                        // frame exibido): canto INFERIOR-esquerdo da caixa (a origem px é topo-esquerda,
                        // y para BAIXO — o "fundo" da caixa em px é Top+Height).
                        double xbDisp = box.LeftPx * fatorX;
                        double ybDisp = dispHpt - (box.TopPx + box.HeightPx) * fatorY;
                        double fontSize = box.HeightPx * fatorY; // altura da caixa em pt (exibido)
                        if (fontSize <= 0) continue;

                        // Baseline exibida -> usuário com o texto EM PÉ para o leitor (ver DisplayFrame.TextMatrix).
                        var m = frame.TextMatrix(new PdfPoint(xbDisp, ybDisp));
                        // Largura-alvo = a da caixa do OCR no frame EXIBIDO (fatorX) — ver EscreverPalavraOcrInvisivel.
                        EscreverPalavraOcrInvisivel(canvas, font, box.Text, fontSize, box.WidthPx * fatorX, m);
                    }
                    canvas.RestoreState();
                }
            }
        }
        catch (BadPasswordException ex) { throw WrapPassword(ex); }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return output.ToArray();
    }

    // Corrigir texto (2026-10-09): implementação em TextCorrectionEngine (pdfSweep isolado lá).
    public TextStyleProbe? ProbeTextStyle(byte[] pdf, int pageIndex, PdfQuad areaPt) => TextCorrectionEngine.Probe(pdf, pageIndex, areaPt);
    public byte[] ApplyTextCorrection(byte[] pdf, TextCorrection correction) => TextCorrectionEngine.Apply(pdf, correction);
    public double MeasureTextWidth(TextFontFamily family, bool bold, bool italic, double sizePt, string text) => TextCorrectionEngine.Measure(family, bold, italic, sizePt, text);

    /// Task 3/4 (SDD "Salvar como PDF/A"): compõe uma imagem por página num PDF/A-1b/2b/3b válido
    /// (OutputIntent sRGB embutido, título/autor sincronizados no XMP pelo próprio `PdfADocument`).
    /// Se `pag.Texto` tiver caixas, desenha por cima uma camada de texto INVISÍVEL (render mode 3)
    /// com a fonte embutida `fonteInvisivelTtf` — reusa a MESMA matemática px→pt de
    /// `DisplayFrame.TextMatrix` (rotação 0, já que estas páginas são recém-criadas, nunca giradas) e a MESMA
    /// escrita por palavra `EscreverPalavraOcrInvisivel` (largura da caixa do OCR via `Tz`, só comprime).
    /// `PdfADocument` RECUSA gerar bytes fora das regras do PDF/A (lança em vez de devolver um
    /// documento inválido) — se este método retorna, o documento é válido por construção.
    public byte[] CriarPdfADeImagens(
        IReadOnlyList<PdfAPaginaImagem> paginas, PdfANivel nivel, PdfAMetadados metadados,
        byte[]? fonteInvisivelTtf)
    {
        if (paginas is null || paginas.Count == 0)
            throw new ArgumentException("PDF/A precisa de ao menos uma pagina.", nameof(paginas));

        // Precondição do contrato (Contract.cs): página com texto OCR exige fonte embutível — sem
        // isso não há como gravar texto extraível dentro das regras do PDF/A (fonte-base não
        // embutida é PROIBIDA). Checada ANTES de abrir o PdfADocument (mesma disciplina de
        // "nada é gravado se a validação falhar" do resto do módulo).
        bool temTexto = paginas.Any(p => p.Texto is { Count: > 0 });
        if (temTexto && (fonteInvisivelTtf is null || fonteInvisivelTtf.Length == 0))
            throw new ArgumentException(
                "Paginas com texto OCR exigem uma fonte embutivel (fonteInvisivelTtf).", nameof(fonteInvisivelTtf));

        var conformance = nivel switch
        {
            PdfANivel.A1B => PdfAConformance.PDF_A_1B,
            PdfANivel.A2B => PdfAConformance.PDF_A_2B,
            PdfANivel.A3B => PdfAConformance.PDF_A_3B,
            _ => throw new ArgumentOutOfRangeException(nameof(nivel)),
        };

        using var iccStream = typeof(PdfEditor).Assembly.GetManifestResourceStream(ResolveIccResourceName());
        if (iccStream is null) throw new PdfEditingException("Perfil de cor sRGB embutido nao encontrado.");

        using var ms = new MemoryStream();
        var outputIntent = new PdfOutputIntent("Custom", "", "https://www.color.org", "sRGB IEC61966-2.1", iccStream);
        try
        {
            using (var pdfDoc = new PdfADocument(new PdfWriter(ms), conformance, outputIntent))
            {
                var titulo = string.IsNullOrWhiteSpace(metadados.Titulo) ? "Documento" : metadados.Titulo!;
                pdfDoc.GetDocumentInfo().SetTitle(titulo);
                if (!string.IsNullOrWhiteSpace(metadados.Autor)) pdfDoc.GetDocumentInfo().SetAuthor(metadados.Autor);

                // Fonte embutida (só criada se alguma página tiver texto — obrigatório embutir bytes
                // TTF: uma fonte-base como Helvetica NÃO é permitida em PDF/A). Criada 1x e reusada
                // em todas as páginas deste documento (mesma disciplina de ApplyOcrTextLayer).
                PdfFont? fonteInv = temTexto
                    ? PdfFontFactory.CreateFont(fonteInvisivelTtf!, PdfEncodings.IDENTITY_H,
                          PdfFontFactory.EmbeddingStrategy.FORCE_EMBEDDED)
                    : null;
                // feat/pdfa-ocr-largura: marca o glifo do ESPAÇO como usado no subset (efeito colateral de
                // `ConvertToBytes`, que registra o glifo no /W e no /ToUnicode; nada é desenhado). Sem isso o
                // espaço não entra no /W e o leitor do iText (copiar/exportar texto) cai no /DW 1000 — um
                // "espaço" de 1 em, cuja metade é o limiar dele de separação de palavras: "JoaquimPereira".
                // A Helvetica de ApplyOcrTextLayer não precisa (fonte-base: larguras completas e conhecidas).
                fonteInv?.ConvertToBytes(" ");

                foreach (var pag in paginas)
                {
                    var page = pdfDoc.AddNewPage(new PageSize((float)pag.LarguraPt, (float)pag.AlturaPt));
                    var canvas = new PdfCanvas(page);
                    var img = ImageDataFactory.Create(pag.JpegRgb);
                    canvas.AddImageFittedIntoRectangle(img, new Rectangle(0, 0, (float)pag.LarguraPt, (float)pag.AlturaPt), false);

                    if (pag.Texto is { Count: > 0 } && fonteInv is not null)
                    {
                        // Página recém-criada: sem /Rotate (rotação 0), MediaBox começa em (0,0) —
                        // dispensa a reconciliação de orientação-exibida de ApplyOcrTextLayer, mas
                        // REUSA a MESMA `DisplayFrame.TextMatrix` (rotação 0, origem 0,0) pra manter
                        // uma única fonte de verdade do mapeamento px->pt (fator = pt/px da própria
                        // página, igual à derivação de fatorX/fatorY em ApplyOcrTextLayer).
                        double fatorX = pag.LarguraPt / pag.FonteLarguraPx;
                        double fatorY = pag.AlturaPt / pag.FonteAlturaPx;

                        // feat/pdfa-ocr-largura: MESMA escrita por palavra da camada OCR (largura da caixa via `Tz`,
                        // só comprime) — a Inter natural invadia a vizinha e a extração juntava palavras. q..Q isola
                        // `Tz`/`Tr`/`Tf` (estado gráfico) do resto da página, como em ApplyOcrTextLayer.
                        canvas.SaveState();
                        foreach (var box in pag.Texto)
                        {
                            if (string.IsNullOrWhiteSpace(box.Text)) continue; // texto vazio -> nada a gravar

                            double xbDisp = box.LeftPx * fatorX;
                            double ybDisp = pag.AlturaPt - (box.TopPx + box.HeightPx) * fatorY;
                            double fontSize = box.HeightPx * fatorY;
                            if (fontSize <= 0) continue;

                            var m = new DisplayFrame(0, pag.LarguraPt, pag.AlturaPt).TextMatrix(new PdfPoint(xbDisp, ybDisp));
                            EscreverPalavraOcrInvisivel(canvas, fonteInv, box.Text, fontSize, box.WidthPx * fatorX, m);
                        }
                        canvas.RestoreState();
                    }
                }
            }
        }
        catch (ITextException ex) { throw WrapGeneric(ex); }
        return ms.ToArray();
    }

    /// Escrita ÚNICA de uma palavra da camada OCR invisível — usada por `ApplyOcrTextLayer` (Helvetica) e por
    /// `CriarPdfADeImagens` (fonte TTF embutida): BT, fonte/tamanho, render mode 3, `Tz`, `Tm`, texto, ET.
    /// O chamador abre/fecha o q..Q em volta da camada inteira (`Tz`/`Tr`/`Tf` são estado GRÁFICO — sobrevivem
    /// ao ET e vazariam para qualquer conteúdo acrescentado depois na página).
    ///
    /// feat/ocr-largura: a palavra invisível é COMPRIMIDA (escala horizontal `Tz` < 100%) até a largura da caixa
    /// do OCR (`larguraAlvoPt`) quando a largura natural NA FONTE USADA passaria dela — em fonte estreita ela
    /// invadia a vizinha (busca/seleção engoliam o vizinho; o Corrigir texto apagava glifos dele). `Tz` age no
    /// espaço do texto, ANTES de `Tm`: como `Tm` aqui é só rotação+translação, a escala cai ao longo da baseline
    /// EXIBIDA nas 4 rotações. Explícito em TODA palavra porque `Tz` persiste entre BT..ET.
    ///
    /// NUNCA estica (teto 100%; revisão, fix round 2): caixa mais larga que a fonte natural é comum (palavra só
    /// de maiúsculas ou de letras baixas: a caixa é mais baixa que o corpo, então a fonte sai pequena) e esticar
    /// 140–190% faz o limiar de espaço do PDFium crescer junto — "MARIAAPARECIDA", "RUAXV", "2023 -CENTRO" e
    /// quebras de linha falsas na extração. Mais estreita que a tinta, a palavra continua pesquisável e não
    /// invade nada. Caixa sem largura (ou largura natural nula) -> 100 (largura natural). Piso 10% contra caixa
    /// degenerada.
    ///
    /// Escala-se o AVANÇO (o que o iText/`ProbeTextStyle` enxergam = a caixa do OCR, quando comprime; a baseline
    /// começa na borda esquerda da caixa). O PDFium mede a caixa do GLIFO: os recuos laterais da 1ª/última letra,
    /// escalados, ficam dentro da caixa — aceito, ver ApplyOcrTextLayerTests/PdfAEditorTests. `Tz` é operador
    /// padrão do PDF 1.x (permitido em PDF/A-1/2/3).
    private static void EscreverPalavraOcrInvisivel(PdfCanvas canvas, PdfFont font, string texto, double fontSize,
        double larguraAlvoPt, (double A, double B, double C, double D, double E, double F) m)
    {
        double escala = 100;
        double larguraNatural = font.GetWidth(texto, (float)fontSize);
        if (larguraNatural > 0 && larguraAlvoPt > 0)
            escala = Math.Clamp(larguraAlvoPt / larguraNatural * 100, 10, 100);

        canvas.BeginText();
        canvas.SetFontAndSize(font, (float)fontSize);
        // Render mode 3 (INVISIBLE) — o glifo NÃO pinta tinta nenhuma (prova de pixel ~zero no render), mas a
        // string continua extraível/pesquisável/copiável.
        canvas.SetTextRenderingMode(PdfCanvasConstants.TextRenderingMode.INVISIBLE);
        canvas.SetHorizontalScaling((float)escala);
        canvas.SetTextMatrix((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F);
        canvas.ShowText(texto);
        canvas.EndText();
    }

    // Nome lógico do recurso ICC (namespace-raiz + caminho pontuado). Resolve por sufixo pra não
    // depender do namespace-raiz exato.
    private static string ResolveIccResourceName() =>
        typeof(PdfEditor).Assembly.GetManifestResourceNames()
            .Single(n => n.EndsWith("sRGB2014.icc"));

    /// Lê largura/altura direto do chunk IHDR de um PNG — offsets FIXOS pelo spec (assinatura de 8
    /// bytes; depois `length`(4, ignorado aqui) + `"IHDR"`(4) + `width`(4, big-endian) +
    /// `height`(4, big-endian), sempre o PRIMEIRO chunk de um PNG válido) — sem decodificar nada.
    /// Usado pelo teto de pixels em `ImageToPdf` ANTES de `ImageDataFactory.Create` (C2 da revisão).
    /// `long` de propósito (mesma disciplina do fix C1 acima): width/height vêm de 4 bytes NÃO
    /// CONFIÁVEIS do arquivo — um PNG hostil pode declarar até 4294967295 em cada campo; `long`
    /// carrega esse valor inteiro sem qualquer risco de overflow no produto `width*height` do chamador.
    private static bool TryReadPngDimensions(byte[] png, out long width, out long height)
    {
        width = 0; height = 0;
        if (png.Length < 24) return false;
        if (!(png[12] == 'I' && png[13] == 'H' && png[14] == 'D' && png[15] == 'R')) return false;
        width = ((long)png[16] << 24) | ((long)png[17] << 16) | ((long)png[18] << 8) | png[19];
        height = ((long)png[20] << 24) | ((long)png[21] << 16) | ((long)png[22] << 8) | png[23];
        return true;
    }

    private static int ReadUInt16(byte[] b, int offset, bool bigEndian) =>
        bigEndian ? (b[offset] << 8) | b[offset + 1] : (b[offset + 1] << 8) | b[offset];

    /// `long` de propósito (C1 da revisão, ver XML doc de `ParseTiffOrientationRotation` acima) —
    /// devolve o valor UNSIGNED de 32 bits completo (0..4294967295); um `int` sofreria overflow de
    /// SINAL pra qualquer valor >= 0x80000000, virando negativo silenciosamente.
    private static long ReadUInt32(byte[] b, int offset, bool bigEndian) =>
        bigEndian
            ? ((long)b[offset] << 24) | ((long)b[offset + 1] << 16) | ((long)b[offset + 2] << 8) | b[offset + 3]
            : ((long)b[offset + 3] << 24) | ((long)b[offset + 2] << 16) | ((long)b[offset + 1] << 8) | b[offset];
}
