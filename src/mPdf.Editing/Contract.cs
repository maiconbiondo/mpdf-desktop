namespace mPdf.Editing;

/// Tipos de anotação suportados pelo contrato. Highlight (Task 2) + Underline/Strikeout (Task 6,
/// Plano 3a) + StickyNote/FreeText (Task 7, Plano 3a) + Ink/Rectangle/Line/Arrow (Task 8, Plano 3a) +
/// ImageStamp (Task 9, Plano 3a) têm implementação em AddAnnotation — todos os 10 kinds do enum.
/// Arrow (Task 8) não tem subtype PRÓPRIO no spec PDF: é gravado como um `/Line` com `/LE` (line ending
/// styles) terminando numa seta — ver `PdfEditor.BuildAnnotation`/`MapKind`.
public enum AnnotationKind
{
    Highlight,
    Underline,
    Strikeout,
    StickyNote,
    FreeText,
    Ink,
    Rectangle,
    Line,
    Arrow,
    ImageStamp,
}

/// Ponto em coordenadas de página, em pontos PDF (origem inferior-esquerda) — usado para traços de
/// tinta (Ink). Neutro: nenhum tipo iText ou WPF (ex.: System.Windows.Point) atravessa esta fronteira.
public readonly record struct PdfPoint(double XPt, double YPt);

/// Quadrilátero alinhado aos eixos, em pontos PDF — usado para QuadPoints de anotações de marcação de
/// texto (Highlight/Underline/Strikeout). Substitui o `System.Windows.Rect` cogitado no brief: WPF não
/// pode vazar para este projeto nem para o contrato que o App consome.
public readonly record struct PdfQuad(double LeftPt, double BottomPt, double RightPt, double TopPt);

/// Plano 25: uma página-fonte posicionada numa FOLHA de saída da imposição (N-up / livreto). Neutro
/// (só int/double; nenhum tipo iText/WPF atravessa). Coordenadas em pontos PDF, mas com origem no CANTO
/// SUPERIOR-ESQUERDO da folha e Y para BAIXO (mesma convenção do motor de imposição do App) — o editor
/// converte para a origem inferior-esquerda do PDF ao compor. `PaginaFonte` é 0-based; `-1` = célula em
/// branco (padding do livreto, nada é desenhado). `Rotacao` ∈ {0,90,180,270}, sentido HORÁRIO.
public readonly record struct ColocacaoFolha(
    int Folha,
    int PaginaFonte,
    double XPt, double YPt,
    double LarguraPt, double AlturaPt,
    int Rotacao);

/// Nó da árvore de sumário/bookmarks de um PDF (Task 5, Plano 3b) — neutro, nenhum tipo iText
/// (PdfOutline, PdfDestination, etc.) atravessa esta fronteira, mesmo espírito de AnnotationData/
/// PdfQuad acima. `PageIndex` é 0-based (convenção do resto do contrato — ver AnnotationData.PageIndex)
/// — `null` quando o nó não aponta pra nenhuma página: nó puramente organizacional
/// (sem `/Dest`/`/A` no PDF) OU um destino presente que não resolveu pra uma página válida do
/// documento (ver HIPÓTESE em `IPdfEditor.ReadOutline`) — as duas causas colapsam no mesmo `null`,
/// por design: o consumidor (TreeView do App) só precisa saber "clicável ou não", nunca precisa
/// distinguir a causa. `Children` é SEMPRE não-nulo (lista vazia pra nó-folha, nunca `null`) —
/// dispensa checagem de nulidade em quem consome.
public sealed record OutlineNode(string Title, int? PageIndex, IReadOnlyList<OutlineNode> Children)
{
    /// Conveniência de UI (TreeView do App, Task 5 Plano 3b) — `true` quando `PageIndex` não é nulo.
    /// Propriedade CALCULADA (sem backing field, corpo `=>`) — não participa da igualdade gerada pelo
    /// compilador pra este record (que só compara os 3 parâmetros posicionais acima), então não muda
    /// nenhum comportamento de comparação/round-trip já coberto pelos testes de ReadOutline.
    public bool HasPage => PageIndex is not null;
}

/// Rotação de CONTEÚDO de uma anotação (`AnnotationData.ConteudoRotacaoGraus`) para quem desenha prévia/caixa fora do
/// motor (o App): a MESMA normalização do motor (`PageFrame.NormalizeRotation`, regra do PDFium), para o App nunca
/// fazer aritmética de rotação própria. Os valores do contrato são múltiplos de 90 (onde a regra coincide com `% 360`).
public static class RotacaoDeConteudo
{
    /// Graus horários normalizados a 0/90/180/270 (`null` = 0 = em pé).
    public static int Normalizada(int? graus) => PageFrame.NormalizeRotation(graus ?? 0);

    /// O conteúdo está deitado na tela (90/270)? Então largura e altura do conteúdo aparecem trocadas.
    public static bool TrocaEixos(int? graus) => Normalizada(graus) is 90 or 270;
}

/// Representação neutra de uma anotação de PDF — nenhum tipo do iText (PdfAnnotation, PdfName, etc.)
/// aparece nesta assinatura pública; é o contrato que src/mPdf.App consome sem nunca referenciar iText.
///
/// FRAME DE COORDENADAS (fix/markup-cropbox, 2026-10-09): TODA a geometria (Left/Bottom/Right/TopPt,
/// `Quads`, `InkStrokes`, `LineStartPt`/`LineEndPt`) está em PONTOS, relativa à origem (canto
/// inferior-esquerdo) da CropBox recortada pela MediaBox — a página EXIBIDA, o mesmo frame das caixas de
/// caractere do PDFium/Docnet e dos cliques na página renderizada —, com orientação PDF (y para cima),
/// e — PÁGINAS GIRADAS (2026-10-13) — já GIRADO por /Rotate como o PDFium mostra (0/90/180/270). `AddAnnotation`
/// converte para o espaço do usuário (`DisplayFrame`: origem + rotação; /QuadPoints por vértice; FreeText/
/// ImageStamp/StickyNote/Underline/Strikeout com /AP em pé via /Matrix); `ReadAnnotations` faz o inverso (também
/// para anotações de outros programas, sem reescrever o /AP delas) — o round-trip (e o lift Remove+Add do App) é
/// estável. Rotação 0 = só a translação da origem (bit a bit como antes). Sem /CropBox,
/// vale a MediaBox. Nada muda quando a caixa EXIBIDA (CropBox ∩ MediaBox) começa em (0,0) — o caso
/// comum; páginas SEM CropBox mas com MediaBox fora da origem também são convertidas. Mesmo frame de
/// `TextCorrection` (ver abaixo; em página girada: Task 4) e de `VisibleStampSpec.Rect` (mPdf.Signing).
public sealed record AnnotationData
{
    /// Nome/NM da anotação no PDF. Ao CRIAR: se informado, AddAnnotation o usa como `/NM` do PDF
    /// (revisão pós-M11 — "honrar o Id informado", Plano 3a Task 2 fix); se nulo, AddAnnotation gera
    /// um GUID. Em ambos os casos, o Id final (informado ou gerado) volta preenchido ao ler de novo
    /// via ReadAnnotations — estabilidade de Id entre chamadas é o que a Task 7 (undo/redo) precisa.
    /// Validação (revisão pós-M11, rodada 2 — "unicidade de Id"): um Id informado vazio/só espaços,
    /// ou que já exista em outra anotação do MESMO documento, faz `AddAnnotation` lançar
    /// `ArgumentException` ANTES de qualquer escrita — nunca silenciosamente sobrescreve/duplica um
    /// `/NM`. Não se aplica ao Id gerado automaticamente (GUID, unicidade garantida por construção).
    public string? Id { get; init; }
    public required AnnotationKind Kind { get; init; }
    /// Índice de página, base 0 (convenção do resto do codebase — ver PdfDocumentRenderer/DocumentSession).
    public required int PageIndex { get; init; }
    public double LeftPt { get; init; }
    public double BottomPt { get; init; }
    public double RightPt { get; init; }
    public double TopPt { get; init; }
    /// Cor ARGB. `null` é um valor de SENTINELA distinto de qualquer cor, inclusive preto — significa
    /// "sem `/C` no PDF" (anotação sem cor definida, ex.: transparente por spec). Ao LER, `null`
    /// reflete a ausência real de `/C` (nunca um palpite de preto opaco). Ao CRIAR com `null`,
    /// AddAnnotation NÃO escreve `/C` na anotação (revisão pós-M7 — "sentinela de cor").
    /// FreeText: COR DO TEXTO. Ao CRIAR vai para o `rg` do `/DA` e para o /AP (`null` = texto PRETO — o `/DA` sempre
    /// leva uma cor) e é espelhada em `/C` quando a caixa não tem fundo (`FillArgb` null). Ao LER vem do `/DA`
    /// (preto = `null`); um `/C` que não é esse espelho é o fundo e vai para `FillArgb` (ver lá).
    public uint? ColorArgb { get; init; }
    /// Cor de PREENCHIMENTO ARGB. Vale para DOIS kinds (ignorado nos demais — Line/Arrow/Ink/marcação de texto não
    /// têm interior): Rectangle (abaixo) e FreeText (parágrafo seguinte).
    /// Rectangle: o interior — `/IC` no PDF. `null` = SEM preenchimento (não escreve `/IC`; sentinela igual ao
    /// `ColorArgb`/`/C` da borda).
    /// Ao LER, reflete a ausência real de `/IC` (null) ou a cor lida. Sólido no v1 (sem opacidade).
    /// FreeText (revisão F1/E4): FUNDO da caixa de texto. No PDF é o `/C` do FreeText (semântica do Acrobat/PDFBox;
    /// a cor do texto mora no `/DA`). Ao LER: um `/C` que não é o espelho da cor do texto do `/DA` (o que o mPDF
    /// grava em caixa sem fundo) vira `FillArgb`; ao CRIAR, `FillArgb` vai para `/C` e é pintado na BBox inteira do
    /// /AP, sob o texto. `null` = sem fundo (caixas do mPDF: byte a byte como antes). Limite: fundo IGUAL à cor do
    /// texto é lido como espelho (sem fundo) — caso ilegível de qualquer forma.
    public uint? FillArgb { get; init; }
    /// Espessura da BORDA/contorno em pontos (`/Border [0 0 W]`). `null` = default 2pt (comportamento
    /// legado). Só se aplica às formas com contorno (Ink/Rectangle/Line/Arrow). REGRA "sem borda":
    /// quando `ColorArgb==null` (sem cor no contorno) numa forma, a borda é gravada com LARGURA 0
    /// (contorno invisível) — permite uma caixa só com preenchimento. `0` explícito também = sem borda.
    public double? StrokeWidthPt { get; init; }
    public string? Content { get; init; }
    public string? Author { get; init; }
    /// Quadriláteros de marcação de texto (Highlight/Underline/Strikeout). Se nulo/vazio ao criar,
    /// AddAnnotation usa o retângulo Left/Bottom/Right/Top acima como quad único.
    public IReadOnlyList<PdfQuad>? Quads { get; init; }
    /// Traços de tinta (Ink, Task 8, Plano 3a) — cada traço é uma polilinha de pontos, em pontos de
    /// página. v1 (brief): AddAnnotation aceita N traços (o /InkList do spec é sempre "array de
    /// arrays"), mas a ferramenta de desenho do App só produz 1 traço por gesto — múltiplos traços por
    /// anotação é um caso de uso fora de escopo desta task, não uma limitação do contrato/editor.
    /// AddAnnotation exige ao menos 1 traço não-vazio ao criar Kind=Ink (ArgumentException senão).
    public IReadOnlyList<IReadOnlyList<PdfPoint>>? InkStrokes { get; init; }
    /// Ponto inicial/final de uma anotação de Linha ou Seta (Task 8, Plano 3a), em pontos de página —
    /// nulo para os demais kinds. AddAnnotation exige os 2 preenchidos ao criar Kind=Line/Arrow
    /// (ArgumentException senão); Left/Bottom/Right/Top acima continuam sendo o BBOX (envelope
    /// min/max dos 2 pontos), igual ao papel que já cumprem para Highlight/Quads.
    public PdfPoint? LineStartPt { get; init; }
    public PdfPoint? LineEndPt { get; init; }
    /// Bytes de imagem PNG/JPG (ImageStamp, Task 9, Plano 3a) — exigido ao CRIAR (`ArgumentException`
    /// se nulo/vazio, mesmo espírito de Ink/Line/Arrow). DECISÃO DE DESIGN (v1): `ReadAnnotations`
    /// SEMPRE devolve `null` aqui, mesmo para um `/Stamp` recém-criado por este módulo — extrair a
    /// imagem de volta da appearance stream (`/AP /N /Resources /XObject`) é possível mas fora de
    /// escopo v1 (bbox/autor/cor/Id continuam preservados no round-trip, só a imagem em si não volta).
    /// CONSEQUÊNCIA DIRETA (documentada em `DocumentViewModel.MoveSelectedAnnotationAsync`): o lift
    /// (Remove+Add) que Editar/Mover usam para Highlight/StickyNote/Ink/etc. não tem como reconstruir
    /// a appearance de um ImageStamp sem os bytes originais — por isso ImageStamp é NÃO-liftável nesta
    /// v1 (só colocar e excluir; mover/editar ficam desabilitados para este Kind, ver CanExecute lá).
    public byte[]? ImageBytes { get; init; }

    /// FreeText (caixa de texto) — formatação. `null`/default: 12pt, não-negrito, não-itálico, fonte
    /// sem serifa (Helvetica). Estes campos alimentam a appearance stream `/AP` que o `AddAnnotation`
    /// gera para o texto (sem ela o PDFium não desenha o texto — só o `/DA` não basta). `FontFamily`
    /// aceita "Helvetica"/"Times"/"Courier" (mapeadas para as fontes-base do PDF); valor desconhecido
    /// cai em Helvetica. Só se aplicam a `Kind == FreeText` (ignorados nos demais).
    /// LEITURA (fix round 2 da revisão das páginas giradas): `ReadAnnotations` devolve a formatação do FreeText —
    /// família/negrito/itálico da fonte do /AP (senão do /DA), tamanho do /DA — para o lift do App (mover/colar/
    /// replicar/editar) não voltar a 12 pt Helvetica normal. A cor do texto (`ColorArgb`) vem SEMPRE do /DA (revisão
    /// F1/E4; o /C é o espelho dela ou o fundo, ver `ColorArgb`/`FillArgb`). `FontFamily`
    /// lida é "Helvetica"/"Times"/"Courier"; sem /DA legível (outro programa), os defaults (`null`/false).
    public double? FontSizePt { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public string? FontFamily { get; init; }

    /// ORIENTAÇÃO DO CONTEÚDO na tela (revisão final das páginas giradas): rotação HORÁRIA, em graus (90/180/270),
    /// do conteúdo orientado da anotação em relação a "em pé" no frame EXIBIDO. `null` (ou 0) = em pé. Só vale para
    /// os kinds com conteúdo orientado: FreeText (texto), ImageStamp (imagem), StickyNote (ícone) e
    /// Underline/Strikeout (direção do texto marcado); ignorado nos demais.
    ///
    /// Por que existe: "Girar" a página DEPOIS de anotar gira a anotação JUNTO (como no Acrobat). `ReadAnnotations`
    /// devolve aqui quanto ela girou (lido da /Matrix do /AP — ou do /Rotate da anotação — para FreeText/ImageStamp/
    /// StickyNote; da ordem dos vértices de /QuadPoints para Underline/Strikeout), e `AddAnnotation` redesenha o /AP
    /// com essa MESMA orientação. Assim o lift do App (Remove+Add: mover, redimensionar, mudar estilo) só muda
    /// posição/tamanho, nunca desvira o conteúdo. Anotação nova = `null` = em pé para a rotação atual da página — exceto
    /// Underline/Strikeout novos sobre texto que NÃO está em pé na tela (a página girou depois de o texto existir): o
    /// App grava aqui a direção dos glifos sob a seleção (`IPdfEditor.DirecaoDoTexto`, revisão F2/A1), para o traço
    /// seguir o texto.
    /// /AP de outro programa com /Matrix que não é rotação pura, ou com a flag NoRotate = `null` (em pé).
    /// Valores fora de múltiplos de 90 fazem `AddAnnotation` lançar `ArgumentException`.
    public int? ConteudoRotacaoGraus { get; init; }

    /// FLAGS da anotação (`/F` cru do PDF — bits do spec: 1 Invisible, 2 Hidden, 4 Print, 8 NoZoom, 16 NoRotate,
    /// 32 NoView, 64 ReadOnly, 128 Locked...). Ao LER, o valor gravado (`null` = sem `/F`). Ao CRIAR: não-nulo é
    /// gravado EXATAMENTE (inclusive 0) — o lift do App (Remove+Add) preserva as flags de outros programas (revisão
    /// F1/E5: a nota do Acrobat tem /F 28 = Print|NoZoom|NoRotate; perder o NoRotate fazia o ícone pular em página
    /// girada; um /F sem Print é uma anotação que o autor quis não-imprimível). `null` com `Id` nulo (anotação nova) ou
    /// com `Id` na forma do mPDF (GUID "N"/"D" em minúsculas — inclusive a relida de um mPDF até a v2.23, que não gravava
    /// `/F`) = `/F 4` (Print): sem ele Acrobat e cia. mostram a anotação na tela e a pulam na impressão (PDF 32000
    /// §12.5.3). `null` com outro `Id` (anotação de outro programa sem `/F`) = continua sem `/F`. A MESMA regra de Id de
    /// `IPdfEditor.RepararImpressaoDasAnotacoes`.
    /// NoRotate em página GIRADA (FreeText/ImageStamp/StickyNote): o PDFium desenha o /AP em pé girando-o em torno
    /// do canto sup.-esq. do /Rect (espaço do usuário), então o bbox do contrato é ONDE ELE APARECE (não o /Rect
    /// girado) — `AddAnnotation` faz a conta inversa para gravar o /Rect. Nos demais kinds a flag só é preservada.
    public int? Flags { get; init; }

    /// CAIXA DE TEXTO que ALARGA para caber a linha (pedido do usuário: "a caixa de texto está quebrando linha, ela
    /// deveria me permitir digitar a linha do tamanho da página"). Só um PEDIDO para `AddAnnotation` — nunca gravado
    /// no PDF, `ReadAnnotations` devolve sempre `false`. Com `true` (FreeText): se a linha mais longa do texto (as
    /// quebras explícitas valem) não cabe na largura atual, a caixa cresce na LARGURA primeiro — na direção da
    /// leitura no frame EXIBIDO (para a direita na tela; em conteúdo girado, a direção do texto) — até a borda da
    /// página exibida menos 18 pt; só o texto que passa disso quebra e cresce a altura (como antes). Nunca estreita.
    /// DECISÃO (revisão N1): o App liga isto ao CRIAR, e ao EDITAR o texto/formatação SÓ quando a caixa NÃO estava
    /// quebrando linha antes da edição (a linha mais longa do texto antigo, na formatação antiga —
    /// `IPdfEditor.LarguraDaLinhaMaisLonga` — + 1 pt cabia na largura atual). Uma coluna que já quebrava (estreitada à
    /// mão) mantém a largura em qualquer edição (letra a mais, negrito, fonte); mover/colar/replicar relêem a anotação
    /// (`false`) e também a mantêm. Ignorado nos demais kinds e em FreeText com NoRotate numa página girada.
    public bool AjustarLarguraAoTexto { get; init; }

    /// Caixa de texto (v2.23): ALINHAMENTO do texto dentro da caixa — gravado como `/Q` (0/1/2, PDF 32000 §12.5.6.6;
    /// Esquerda = sem `/Q`, o padrão do spec) e desenhado no /AP em todos os ramos (legado, NoRotate, girado). Ao LER,
    /// o `/Q` da anotação (ausente ou inválido = Esquerda) — caixa de outro programa com /Q 2 chega como Direita e o
    /// lift a mantém. Também ancora o alargamento da edição (`AjustarLarguraAoTexto`): Esquerda cresce no sentido da
    /// leitura, Direita no sentido contrário (fim da linha fixo), Centro para os dois lados. Só FreeText.
    public AlinhamentoTexto Alinhamento { get; init; }

    /// CAIXA DE TEXTO NOVA que ABRAÇA o texto (v2.23) — só um PEDIDO para `AddAnnotation`, nunca gravado
    /// (`ReadAnnotations` devolve `false`). Com `true` (FreeText): a caixa fica do tamanho do texto — largura = a linha
    /// mais longa (`LarguraDaLinhaMaisLonga`) + 1 pt de folga, até a borda da página exibida − 18 pt no sentido da
    /// leitura (acima disso a linha quebra); altura = a do texto quebrado nessa largura. Pode ENCOLHER a caixa pedida.
    /// O canto superior-esquerdo DO CONTEÚDO (o clique) fica parado — exceto perto da borda: um texto que cabe numa linha
    /// dentro das margens da página recua para dentro em vez de quebrar (texto que quebra de qualquer jeito usa ao menos
    /// metade da largura útil); se a caixa não couber até o rodapé, sobe. Largura mínima SEMPRE: a de um "W" na
    /// formatação + padding + 1 pt; texto vazio/só espaços = largura mínima × uma linha. Em conteúdo girado, nas direções
    /// do conteúdo. Ignorado nos demais kinds e em FreeText com NoRotate numa página girada.
    public bool EncaixarNoTexto { get; init; }

    /// ALTURA EXATA DO TEXTO (v2.23, alça de largura da caixa de texto) — só um PEDIDO, nunca gravado. Com `true`
    /// (FreeText): a altura (do conteúdo) passa a ser exatamente a do texto quebrado na largura atual — pode crescer E
    /// encolher —, com o topo do conteúdo parado; se não couber até o rodapé da página exibida, a caixa sobe. A largura
    /// não muda. Texto vazio = uma linha. Vale também para FreeText com NoRotate numa página girada (frame exibido).
    public bool AjustarAlturaAoTexto { get; init; }
}

/// Alinhamento do texto da caixa de texto (`AnnotationData.Alinhamento`) — os valores são os do `/Q` do PDF.
/// Justificado não existe no `/Q`, por isso fica fora.
public enum AlinhamentoTexto
{
    Esquerda = 0,
    Centro = 1,
    Direita = 2,
}

/// Tipo de campo de formulário (AcroForm), Task 1 do Plano 3c — neutro, nenhum tipo iText
/// (PdfFormField/PdfTextFormField/PdfButtonFormField/PdfChoiceFormField, etc.) atravessa esta
/// fronteira, mesmo espírito de AnnotationKind acima. `Other` cobre botão de ação (push button, que
/// também é um `/Btn` no spec — distinto de checkbox/radio por flag, mas sem uso de "definir valor"
/// para este contrato) e campo de assinatura (`/Sig`) — nenhum dos 2 é lido/escrito por
/// SetFormFields/FlattenForm nesta v1, só aparecem em ReadFormFields pra não quebrar a leitura de um
/// PDF que os contenha.
public enum FormFieldType { Text, Checkbox, Radio, Combo, ListBox, Other }

/// Representação neutra de 1 campo de formulário — nenhum tipo do iText (PdfFormField, PdfAcroForm,
/// etc.) aparece nesta assinatura pública (mesmo espírito de AnnotationData acima).
/// `Options`: SEMPRE não-nulo (lista vazia quando não se aplica) — dispensa checagem de nulidade em
/// quem consome, mesmo padrão de `OutlineNode.Children`. Para Combo/ListBox são os valores do menu
/// (na ordem do PDF); para Checkbox/Radio são os "estados on" possíveis (nome do estado /AS que
/// representa "marcado" — ex.: `["Yes"]` pra um checkbox simples, `["M","F"]` pro grupo de radio),
/// SEM incluir "Off" (que não é uma opção "marcável", é a ausência de marcação); para Text/Other,
/// vazia.
/// `Value`: string devolvida por `PdfFormField.GetValueAsString()` — pra Checkbox/Radio é o nome do
/// estado ATUALMENTE selecionado ("Off" quando nada está marcado, nunca `null`); pra Combo/ListBox é
/// o valor selecionado; pra Text é o conteúdo digitado.
/// `WidgetRect`: retângulo do PRIMEIRO widget do campo (`PdfFormField.GetWidgets()[0]`). Fica no frame
/// EXIBIDO da página: relativo à origem da CropBox e já girado por `/Rotate` (a mesma conversão de
/// `AnnotationData`, via `DisplayFrame` — plano páginas-giradas, Task 3). O `/Rect` gravado no PDF continua
/// no espaço do usuário e não muda quando a página gira; é a leitura que o leva ao frame em que o App
/// desenha o destaque.
/// DECISÃO DE CONTRATO: um campo Radio tem >=1 widget (1 por opção,
/// potencialmente em páginas diferentes), mas este contrato expõe só 1 `FormFieldData` por CAMPO
/// (não por widget) — o retângulo/página do PRIMEIRO widget (ordem de `GetWidgets()`, que reflete a
/// ordem de `AddKid` na criação) representam o campo como um todo; um consumidor que precise da
/// posição de CADA botão de rádio individualmente não é um caso de uso desta v1. `null` só no caso
/// residual de um campo sem nenhum widget associado (não deveria ocorrer em um PDF bem formado, mas
/// `ReadFormFields` nunca lança por causa disso).
public sealed record FormFieldData(string Name, FormFieldType Type, string? Value,
    IReadOnlyList<string> Options, int PageIndex, PdfQuad? WidgetRect, bool IsReadOnly);

/// Camada de texto invisível de OCR (Task 3, Plano 15) — tipo NEUTRO de ENTRADA de
/// `IPdfEditor.ApplyOcrTextLayer`. Nenhum tipo do Tesseract (`OcrWord`/`OcrEngineResult` de
/// `mPdf.Ocr`) nem do iText atravessa esta fronteira: é puro dado. O App (Task 4) é quem mapeia o
/// `OcrEngineResult` do motor para estes tipos, preenchendo `PageIndex` e as dimensões-fonte.
///
/// `PageIndex` 0-based (convenção do resto do contrato — ver `AnnotationData.PageIndex`).
/// `SourceWidthPx`/`SourceHeightPx`: dimensões, EM PIXELS, do bitmap que gerou este OCR — na
/// orientação EXIBIDA/rasterizada da página (o `PdfDocumentRenderer` de `mPdf.Rendering` já aplica
/// `/Rotate` ao rasterizar, então para uma página com `/Rotate` 90/270 estas dimensões vêm
/// TROCADAS em relação ao `MediaBox` não-rotacionado — `ApplyOcrTextLayer` reconcilia isso). As
/// caixas de `Boxes` estão no MESMO espaço de pixels (origem TOPO-esquerda) que estas dimensões.
public sealed record OcrTextLayer(int PageIndex, int SourceWidthPx, int SourceHeightPx,
    IReadOnlyList<OcrTextBox> Boxes);

/// Uma palavra/caixa reconhecida pelo OCR, em PIXELS na origem TOPO-ESQUERDA (x cresce à direita,
/// y cresce para BAIXO), na resolução/orientação do bitmap declarado em `OcrTextLayer.Source*Px`.
/// `ApplyOcrTextLayer` mapeia px→pt (fator = dimensão-exibida_pt / dimensão-fonte_px), converte a
/// origem topo-esquerda (px) para a origem inferior-esquerda do PDF (pt) e aplica a transformação
/// de `/Rotate` para gravar o texto no frame NÃO-rotacionado do `MediaBox`. Texto vazio/só-espaços
/// é IGNORADO (nenhum operador de texto é gravado para ele).
public sealed record OcrTextBox(string Text, double LeftPx, double TopPx, double WidthPx, double HeightPx);

/// Família de fonte do "Corrigir texto" — mapeada para as fontes padrão-14 (Times/Helvetica/Courier).
public enum TextFontFamily { Serif, SansSerif, Monospace }

/// FRAME DE COORDENADAS do "Corrigir texto" (revisão final 2026-10-09): todas as coordenadas de
/// `TextStyleProbe`, `TextCorrection` e do `areaPt` de `ProbeTextStyle` estão em PONTOS, relativas à
/// origem (canto inferior-esquerdo) da CropBox da página — a página EXIBIDA, o mesmo frame das caixas
/// de caractere do PDFium/Docnet que o App usa —, com orientação PDF (y para cima). Em página girada
/// (/Rotate 90/180/270) é o frame EXIBIDO, já girado (o que o usuário vê na tela). O motor converte
/// para o espaço do usuário antes de rodar o pdfSweep/escrever — rotação + origem da CropBox, pela
/// conversão única `DisplayFrame` (`PageFrame.Frame`; em rotação 0 é só somar a origem) — e converte de
/// volta no resultado do probe. Sem /CropBox, vale a MediaBox; a CropBox é recortada pela MediaBox como
/// no PDFium (ver `PageFrame`).
///
/// Estilo do texto encontrado numa área (frame acima).
/// `TokenText`/`TokenAreaPt` (rodada 2, só para texto INVISÍVEL — camada OCR; null no texto visível):
/// os tokens OCR INTEIROS tocados pela área — cada glifo tocado puxa a sequência sem espaço do mesmo
/// operador de texto, com a pontuação colada (ex.: "NOVEMBRO,") — unidos por espaço, e a área que eles
/// ocupam (da linha de descida à de subida da fonte invisível). O App encaixa a seleção nesses tokens:
/// as caixas de caractere do PDFium não separam tokens OCR colados (sem espaço sintetizado entre eles).
/// Rodada 5 (só texto invisível): `NextTokenLeftPt` = início do próximo token OCR da MESMA linha (= borda
/// esquerda da caixa OCR dele; null se a palavra é a última da linha) — a borda direita estrutural da área a
/// limpar; `NeighbourBoxesPt` = caixas OCR dos tokens das linhas VIZINHAS que tocam a faixa vertical da
/// palavra ([início, início do próximo token da linha dele] x [base, base + tamanho]) — pixels dentro delas
/// pertencem à outra linha e não devem ser limpos.
public sealed record TextStyleProbe(string Text, TextFontFamily Family, bool Bold, bool Italic,
    double SizePt, uint ColorArgb, double BaselineYPt, double LeftXPt, double RightXPt, bool Invisible,
    string? TokenText = null, PdfQuad? TokenAreaPt = null,
    double? NextTokenLeftPt = null, IReadOnlyList<PdfQuad>? NeighbourBoxesPt = null);

/// Pedido de correção (frame acima): remove tudo dentro de AreaPt (glifos, inclusive invisíveis de OCR, e pixels de
/// imagem pintados com BackgroundArgb) e escreve NewText visível a partir de (LeftXPt, BaselineYPt).
/// `MinOverlapRatio` (revisão final, rodada 2): null = qualquer glifo que TOQUE a área é removido (texto
/// digital — comportamento original). Com valor (0..1), só sai o glifo cuja caixa fica pelo menos essa
/// fração dentro da área (`CleanUpProperties.SetOverlapRatio` do pdfSweep) — usado na camada OCR, onde a
/// descida da Helvetica invisível da linha vizinha invade a área e não pode ser apagada.
/// `AreasPt` (rodada 5): quando não-nulo, a limpeza usa ESTES retângulos (ex.: a área menos as caixas OCR das
/// linhas vizinhas, mais uma faixa no miolo da palavra para os glifos invisíveis dela) em vez de `AreaPt`;
/// `AreaPt` continua sendo a área total (validada e usada como referência).
public sealed record TextCorrection(int PageIndex, PdfQuad AreaPt, string NewText, TextFontFamily Family,
    bool Bold, bool Italic, double SizePt, uint ColorArgb, double BaselineYPt, double LeftXPt, uint BackgroundArgb,
    double? MinOverlapRatio = null, IReadOnlyList<PdfQuad>? AreasPt = null);

/// Nível de conformidade PDF/A oferecido pela conversão "Salvar como PDF/A". Só os níveis "b"
/// (fidelidade visual, sem exigência de estrutura/tags) — os "a" (acessíveis/marcados) não são
/// fabricáveis a partir de uma página rasterizada.
public enum PdfANivel { A1B, A2B, A3B }

/// Uma página a compor no PDF/A: a imagem RGB (JPEG, sem alfa), o tamanho da página em PONTOS, a
/// resolução do bitmap de origem (para mapear px->pt do texto invisível) e, opcional, as caixas de
/// texto do OCR (px, topo-esquerda — mesma convenção de `OcrTextBox`). `Texto` null/vazio = página
/// sem camada pesquisável.
public sealed record PdfAPaginaImagem(
    byte[] JpegRgb, double LarguraPt, double AlturaPt,
    int FonteLarguraPx, int FonteAlturaPx,
    IReadOnlyList<OcrTextBox>? Texto);

/// Metadados do documento PDF/A (title/author entram no XMP e no DocumentInfo — o PdfADocument os
/// sincroniza). Campos null viram vazio.
public sealed record PdfAMetadados(string? Titulo, string? Autor);

/// Fronteira ÚNICA por onde iText pode ser referenciado (via a implementação interna) — ver
/// AgplGuardTests. Consumido pelo App só através desta interface e dos tipos neutros acima.
///
/// PRECONDIÇÃO DE ASSINATURA (revisão pós-M11, defesa em profundidade — a Task 5 vai adicionar o
/// mesmo gate na camada de App, mas o módulo de edição não pode CONFIAR que o chamador sempre checa
/// antes): `AddAnnotation` e `RemoveAnnotation` recusam qualquer PDF que já tenha assinatura(s)
/// (`HasSignatures` internamente) com `PdfSignedDocumentException` — editar um documento assinado
/// invalidaria a assinatura (spec ICP-Brasil §5.2); o fluxo correto é "Editar uma cópia" (sem
/// assinaturas), nunca editar o assinado. Exceção TIPADA (revisão pós-M11, rodada 2) justamente para
/// a Task 5 poder capturá-la e oferecer "Editar uma cópia" sem precisar inspecionar mensagem.
public interface IPdfEditor
{
    byte[] AddAnnotation(byte[] pdf, AnnotationData annotation);
    /// Remove EXATAMENTE 1 anotação — a primeira encontrada (páginas em ordem, depois ordem da lista
    /// de anotações da página) cujo `/NM` bate com `annotationId`. `AddAnnotation` garante Id único
    /// por construção (ver `AnnotationData.Id`), então duplicidade nunca nasce por este módulo; mas
    /// um PDF de origem EXTERNA pode chegar com `/NM` duplicado — nesse caso residual, "remover 1 e
    /// parar" é o comportamento previsível (nunca remover todas de uma vez por engano).
    byte[] RemoveAnnotation(byte[] pdf, string annotationId);
    /// Revisão F1 (E9): dá appearance stream (/AP /N) às Linhas/Setas (`/Line`) que NÃO têm — as gravadas até a v2.16
    /// (o iText não gera /AP para /Line e o PDFium não sintetiza: ficavam INVISÍVEIS na tela e na impressão do mPDF).
    /// Mesmo desenho que `AddAnnotation` grava hoje (cor /C, espessura /Border, ponta /OpenArrow na Seta; o /Rect
    /// ganha a margem da espessura/ponta). `ReadAnnotations` devolve exatamente o mesmo antes e depois (o bbox vem do
    /// /L). Devolve `null` quando não há nada a fazer — nenhuma /Line sem /AP (idempotente), /L ilegível — ou quando
    /// o documento tem ASSINATURA (reescrever invalidaria a assinatura; as linhas seguem invisíveis). Feito para o App
    /// chamar AO ABRIR e trocar os bytes da sessão SEM marcar o documento como modificado (a mudança só vai para o
    /// disco se o usuário salvar). PDF com senha: `PdfPasswordRequiredException`, como as demais operações.
    byte[]? RegenerarAparenciasAusentes(byte[] pdf);
    /// Anotações que IMPRIMEM: até a v2.23 o mPDF não gravava `/F` nas anotações que criava, então a flag Print (bit
    /// 3, valor 4) ficava desligada e o Acrobat e a maioria dos leitores as mostravam na tela mas as PULAVAM na
    /// impressão (PDF 32000 §12.5.3) — a caixa branca de cobrir sumia do papel. Liga `/F 4` nas anotações que (a) NÃO
    /// têm `/F`, (b) têm `/NM` no formato que o mPDF grava — GUID em minúsculas "N" (32 hexadecimais, o Id gerado
    /// pelo editor) ou "D" (com hífens, o Id dos carimbos/imagens e do colar/replicar do App) — e (c) são de um subtipo
    /// que o mPDF cria (Highlight/Underline/StrikeOut/Text/FreeText/Ink/Square/Line/Stamp). Nunca toca `/F`
    /// existente (inclusive 0: outro programa a fez não-imprimível de propósito), `/NM` de outro formato nem anotação
    /// sem `/NM`. Devolve `null` quando não há nada a fazer (idempotente), quando o documento tem ASSINATURA ou `/Perms`
    /// no catálogo (UR/UR3/DocMDP — a reescrita os invalidaria; o mPDF nunca grava revisão incremental de anotações), ou
    /// quando a conferência do resultado falha (reaberto pelo iText, o número de páginas tem de bater) — `null` = use os
    /// bytes originais. O App chama AO ABRIR (troca os bytes da sessão sem marcar modificado, como
    /// `RegenerarAparenciasAusentes`) e nos arquivos novos que grava a partir do disco (juntar, dividir, extrair,
    /// cópia editável, assinar em lote). Fora o `/F`, `ReadAnnotations` devolve o mesmo antes e depois. PDF com senha:
    /// `PdfPasswordRequiredException`. Limites conhecidos da regra de Id: ver `PdfEditor.PareceIdDoMpdf`.
    byte[]? RepararImpressaoDasAnotacoes(byte[] pdf);
    /// Revisão F2 (A3): leva a geometria de `a` — no frame EXIBIDO da página `a.PageIndex` de `pdfOrigem` — para o
    /// frame EXIBIDO da MESMA página em `pdfDestino` (outra versão do mesmo documento: a página pode ter sido girada
    /// ou recortada entre as duas). Passa pelo espaço do usuário (exibido antigo → usuário → exibido novo), o mesmo
    /// caminho que a anotação já gravada percorre quando a página gira com ela; `ConteudoRotacaoGraus` acompanha a
    /// diferença de rotação (exceto com a flag NoRotate). Frames iguais, página ausente numa das versões, ou OUTRA
    /// página no índice `a.PageIndex` (Fix round 1: a página é identificada pelo objeto do PDF — número + geração da
    /// referência indireta, que as operações do mPDF preservam; mover/excluir/inserir páginas antes dela troca o
    /// objeto do índice) → devolve `a` intacta. Leitura pura (nenhum PDF é escrito), sem gate de assinatura. Feito para o colar do App:
    /// o clipboard guarda a anotação no frame da hora da CÓPIA. Senha: `PdfPasswordRequiredException`.
    AnnotationData MapearParaOutraVersao(byte[] pdfOrigem, byte[] pdfDestino, AnnotationData a);
    /// Revisão F2 (A9): `true` se o documento tem conteúdo INTERATIVO que `ImporEmFolhas` (CopyAsFormXObject, só o
    /// conteúdo da página) NÃO leva para o PDF imposto: QUALQUER anotação em /Annots — inclusive widgets (campos de
    /// formulário, preenchidos ou não, e o carimbo visível da assinatura) e os subtypes que `ReadAnnotations` não
    /// mapeia (Circle, Squiggly, Polygon, Caret, FileAttachment...) — ou assinatura digital. DECISÃO: `/Link` e
    /// `/Popup` NÃO contam — o link também se perde, mas é só navegação (o conteúdo visível vai), e o Popup é o
    /// balão de uma anotação-mãe que já conta sozinha. Leitura pura e barata (só os dicionários de /Annots, sem
    /// conteúdo de página), sem gate de assinatura. Senha: `PdfPasswordRequiredException`.
    bool TemConteudoInterativo(byte[] pdf);
    /// Revisão F2, fix round 1 (A1): DIREÇÃO do texto da página `pageIndex` que cai dentro de `quads` (frame EXIBIDO —
    /// os retângulos da seleção de texto), como `AnnotationData.ConteudoRotacaoGraus`: 90 = os glifos avançam para
    /// baixo na tela, 180 = para a esquerda (de ponta-cabeça), 270 = para cima; `null` = em pé, nenhum glifo nos
    /// quads, ou glifos fora dos eixos. Lida da ORIENTAÇÃO dos glifos (eixo x de TextMatrix × CTM levado ao frame
    /// exibido), nunca da ordem dos caracteres — texto da direita para a esquerda (hebraico, árabe) em pé dá `null`.
    /// Maioria dos glifos. Leitura pura, sem gate de assinatura. Senha: `PdfPasswordRequiredException`.
    int? DirecaoDoTexto(byte[] pdf, int pageIndex, IReadOnlyList<PdfQuad> quads);
    /// Revisão I3: largura (pt) da linha mais longa do texto de uma caixa de texto (`Content`, quebras explícitas valem,
    /// espaços no fim da linha não contam), na formatação dela (`FontSizePt`/`Bold`/`Italic`/`FontFamily`) — a mesma
    /// medida que `AddAnnotation` usa para alargar a caixa (`AjustarLarguraAoTexto`). Texto vazio = 0. Cálculo puro.
    double LarguraDaLinhaMaisLonga(AnnotationData caixa);
    /// Anotações de USUÁRIO apenas — widgets (campos de formulário/assinatura) são EXCLUÍDOS por
    /// decisão de design: um widget não é uma anotação que o usuário adicionou, é a materialização
    /// visual de um campo (assinatura, texto, etc.). Ver PdfEditor.ReadAnnotations.
    IReadOnlyList<AnnotationData> ReadAnnotations(byte[] pdf);
    /// Leitura pura, sem gate. SEGURO EM XFA (Important 2, revisão do Task 2/Plano 3c — diferente de
    /// `ReadFormFields`/`SetFormFields`/`FlattenForm`, que continuam lançando `PdfEditingException` em
    /// documento XFA, contrato pinado no Task 1 fix): documento com `/XFA` nunca instancia
    /// `PdfAcroForm`/`SignatureUtil` internamente — usa uma varredura crua do dicionário `/AcroForm/
    /// Fields` por `/FT /Sig` com `/V` presente. Um doc XFA-E-assinado devolve `true` normalmente.
    bool HasSignatures(byte[] pdf);
    /// Remove os CAMPOS de assinatura (e os widgets visuais correspondentes) do PDF — a base de
    /// "Editar uma cópia" (Plano 3a, Task 5): a precondição acima recusa editar um documento assinado,
    /// então o único jeito de editar é sobre uma CÓPIA sem assinatura nenhuma. Ao contrário de
    /// AddAnnotation/RemoveAnnotation, NÃO recusa doc assinado — é o oposto, EXISTE justamente para
    /// produzir um doc que deixa de ser assinado. Doc sem nenhuma assinatura: no-op (devolve um PDF
    /// equivalente, sem lançar) — chamar isto num doc já editável não é um erro. Páginas e contagem são
    /// preservadas; conteúdo não-assinatura não é alterado pela remoção dos campos (fix pós-revisão,
    /// M: a formulação anterior enumerava "anotações de usuário, texto, imagens" — mais forte do que os
    /// testes atuais provam; StripSignatures só é testado quanto a PageCount/HasSignatures).
    byte[] StripSignatures(byte[] pdf);

    // --- Task 2 (Plano 3b): motor de organização de páginas ------------------------------------
    //
    // DECISÃO DE CONTRATO (extensão de IPdfEditor vs interface nova `IPageEditor` — brief oferecia
    // as duas opções): ESTENDER IPdfEditor, não criar uma 2ª interface. Rationale: 1 editor, 1
    // factory (`PdfEditorFactory.Create()`) — introduzir `IPageEditor` obrigaria (a) uma 2ª factory
    // OU um construtor que devolve as duas interfaces da mesma instância (acoplamento sem benefício:
    // as page-ops abrem o MESMO `PdfDocument` da MESMA classe `PdfEditor`, reusam OS MESMOS helpers
    // privados — `GuardAgainstSignedDocument`/`ValidatePageIndex`/`WrapPassword`/`WrapGeneric` — não
    // há fronteira arquitetural real entre "editar anotações" e "editar páginas", as duas são
    // "edição segura de PDF" pelo mesmo pipeline `ApplyEdit`); (b) o App precisaria injetar/resolver
    // 2 interfaces em vez de 1 em cada ViewModel que precisar de ambas as capacidades (o organizador,
    // Task 3/4 do Plano 3b, PRECISA de anotações E páginas na mesma sessão de edição). Nenhuma das
    // 7 operações novas quebra a fronteira neutra existente (nenhum tipo iText atravessa a
    // assinatura pública) — o único motivo master para separar interfaces (Segregation) seria um
    // consumidor que só precisa de uma metade, e não existe tal consumidor neste codebase.
    //
    // ÍNDICES: 0-based em TODA a superfície nova (pageIndexes, fromIndex/toIndex, atIndex, ranges) —
    // mesma convenção de `AnnotationData.PageIndex` (já 0-based) e do resto do contrato neutro; a UI
    // (Organizador, Task 3/4) converte para 1-based só na apresentação ao usuário, nunca no contrato.
    //
    // GATE DE ASSINATURA (GuardAgainstSignedDocument) — decisão por operação, registrada aqui para
    // o revisor validar (self-review do plano exige isto explicitamente). REVISADO (Opus review,
    // pós-Task 2 — adjudicação de um Important levantado no próprio relatório da task): a 1ª versão
    // desta doc dava gate a ExtractPages com uma justificativa de "pluralidade de entradas" que era
    // FACTUALMENTE ERRADA — SplitByRanges também recebe UM ÚNICO `pdf` de entrada (não uma lista) e
    // continua sendo, na prática, "extrair N vezes" da mesma fonte; não havia diferença estrutural
    // real entre Extract e Split que justificasse gates diferentes. Corrigido abaixo.
    //   - RotatePages/DeletePages/MovePage/InsertPages: GATE SIM. Todas mutam o `pdf` recebido como
    //     PARÂMETRO ALVO (o documento que o usuário está editando no organizador) — mesmo raciocínio
    //     de defesa em profundidade de AddAnnotation/RemoveAnnotation: o módulo não confia que todo
    //     chamador presente e futuro sempre checa antes. Para InsertPages, o gate é SÓ no alvo
    //     (`pdf`) — a ORIGEM (`source`) pode estar assinada sem problema (inserir páginas de um PDF
    //     assinado é uma LEITURA da origem, nunca uma edição dela; só o documento que seria
    //     RESSALVO precisa estar livre de assinatura — ver PdfEditor.InsertPages; o invariante
    //     `HasSignatures(resultado) == false` é ASSERTADO por teste, não só presumido — confirmado
    //     empiricamente que `CopyPagesTo` já não carrega o AcroForm da origem para o alvo).
    //   - ExtractPages/MergeDocuments/SplitByRanges: SEM GATE — POLÍTICA ÚNICA para as 3 (revisor
    //     DEVE validar): nenhuma das 3 EDITA/reescreve uma entrada sobre si mesma — cada uma LÊ 1+
    //     fontes e produz 1+ documentos NOVOS. ExtractPages e SplitByRanges são a MESMA operação sob
    //     duas formas (recorte de páginas de UMA fonte em N saídas — Split é literalmente "Extract
    //     repetido por intervalo"); MergeDocuments é a operação inversa (N fontes em 1 saída). A
    //     inviolabilidade de um PDF assinado (spec §5.2) protege contra EDITAR o documento assinado,
    //     não contra LÊ-LO para compor/recortar outra coisa — aceitam fontes assinadas DE PROPÓSITO.
    //     Em troca da ausência de gate, a HIGIENE DE ASSINATURA DA SAÍDA é um INVARIANTE ASSERTADO
    //     POR TESTE nas 3 (não só presumido): `HasSignatures(saída) == false` sempre, mesmo quando a
    //     entrada estava assinada. Empírico (probe project isolado, ver task-2-report.md, seção
    //     "## Fix"): tanto `PdfMerger.Merge` quanto `PdfDocument.CopyPagesTo` (os 2 mecanismos do
    //     iText usados pelas 3 operações) já NÃO carregam o AcroForm/campo de assinatura da fonte —
    //     `SignatureUtil` vê 0 assinaturas na saída sem nenhum passo extra, nas 3 operações. Mesmo
    //     assim, as 3 passam o resultado por `StripSignatures` como REDE DE SEGURANÇA defensiva antes
    //     de retornar (custa pouco, confirmado no-op hoje) — garante o invariante mesmo se uma versão
    //     futura do iText passar a preservar o AcroForm em algum desses caminhos.
    byte[] RotatePages(byte[] pdf, IReadOnlyList<int> pageIndexes, int degreesClockwise);
    /// Recusa excluir TODAS as páginas do documento (`ArgumentException` pt-BR) — um PDF sem
    /// nenhuma página não é um documento válido; o organizador (Task 3, Plano 3b) nunca deve deixar
    /// o usuário chegar a este estado.
    byte[] DeletePages(byte[] pdf, IReadOnlyList<int> pageIndexes);
    byte[] MovePage(byte[] pdf, int fromIndex, int toIndex);
    /// Novo documento contendo SÓ as páginas pedidas, NA ORDEM dada por `pageIndexes` (não
    /// necessariamente crescente — o chamador pode reordenar ao extrair). O documento original
    /// (`pdf`) nunca é alterado, mesmo se estiver assinado (sem gate — ver bloco de decisão acima);
    /// `HasSignatures(resultado) == false` é um invariante assertado por teste. `pageIndexes` vazio
    /// -> `ArgumentException` pt-BR, antes de abrir o PDF.
    byte[] ExtractPages(byte[] pdf, IReadOnlyList<int> pageIndexes);
    /// TODAS as páginas de `source`, na ORDEM em que aparecem nele, inseridas em `pdf` a partir de
    /// `atIndex` (0-based; `atIndex == pageCount(pdf)` insere no FIM). Gate de assinatura só em
    /// `pdf` — `source` pode estar assinado (ver bloco de decisão acima); `HasSignatures(resultado)
    /// == false` mesmo com `source` assinado é um invariante assertado por teste.
    byte[] InsertPages(byte[] pdf, byte[] source, int atIndex);
    /// Concatena os documentos NA ORDEM da lista, produzindo 1 documento novo. Aceita fontes
    /// assinadas (sem gate — ver bloco de decisão acima); `HasSignatures(resultado) == false` é um
    /// invariante assertado por teste. Lista vazia -> `ArgumentException` pt-BR, antes de abrir
    /// qualquer PDF.
    byte[] MergeDocuments(IReadOnlyList<byte[]> pdfs);
    /// 1 documento novo por intervalo de `ranges` — cada `(from, to)` é 0-based INCLUSIVO nos dois
    /// extremos (ex.: `(0, 2)` = as 3 primeiras páginas). Sem gate — leitura pura, `pdf` nunca é
    /// alterado, mesmo se estiver assinado; `HasSignatures` de CADA saída `== false` é um invariante
    /// assertado por teste. TODOS os ranges são validados (índices + `to >= from`) ANTES de
    /// construir qualquer saída — um range inválido no meio da lista nunca deixa resultados
    /// parciais no `IReadOnlyList` devolvido.
    IReadOnlyList<byte[]> SplitByRanges(byte[] pdf, IReadOnlyList<(int from, int to)> ranges);

    /// Plano 25 (IMPOSIÇÃO): produz um PDF NOVO onde cada FOLHA (0..maxFolha das `colocacoes`) é uma
    /// página de `folhaLarguraPt`×`folhaAlturaPt`, com as páginas de `pdf` posicionadas segundo
    /// `colocacoes` (retângulo destino + rotação; proporção já preservada por quem calculou os
    /// retângulos). Cada página-fonte entra como XObject. Leitura pura de `pdf` (nunca alterado);
    /// `HasSignatures(resultado) == false`. `colocacoes` vazia, folha/tamanho inválidos, ou
    /// `PaginaFonte` fora do documento -> `ArgumentException` pt-BR antes de compor.
    byte[] ImporEmFolhas(byte[] pdf, IReadOnlyList<ColocacaoFolha> colocacoes, double folhaLarguraPt, double folhaAlturaPt);

    // --- Rotação de página (/Rotate) ------------------------------------------------------------------
    //
    // Não há leitura de rotação no contrato: todas as coordenadas (AnnotationData, PdfQuad, WidgetRect, StampRect,
    // Corrigir texto) estão no frame EXIBIDO (o do PDFium, já girado) e o motor faz a conversão exibido<->usuário
    // pela regra única `PageFrame`/`DisplayFrame` (rotação normalizada como o PDFium). O antigo `GetPageRotations`
    // (Plano 3b) existia só para o App recusar interação em página girada; o plano páginas-giradas removeu esse
    // gate e o método (sem consumidor de produção). Testes que precisam da rotação leem o /Rotate direto.

    // --- Task 5 (Plano 3b): sumário (bookmarks) -------------------------------------------------
    //
    // GATE DE ASSINATURA: SEM gate — mesma política de ReadAnnotations/HasSignatures
    // acima (leitura pura, `pdf` nunca é escrito). A precondição de assinatura (GuardAgainstSignedDocument)
    // só se aplica a operações que MUTAM o `pdf` recebido — ver bloco de decisão de gate no topo desta
    // interface. Confirmado por teste: `ReadOutline` lê `fixture-carimbo.pdf` (documento assinado) sem
    // lançar, mesmo padrão de `ReadAnnotations`/`HasSignatures` contra a mesma fixture.
    //
    // HIPÓTESE + RESOLUÇÃO DE DESTINO (reconciliado por reflection sobre itext.kernel.dll 9.7.0 + sonda
    // empírica num probe do PoC — ver task-5-report.md, seção "Reconciliação"):
    //   - `PdfDocument.GetOutlines(false)` devolve a raiz virtual da árvore (nunca ela mesma faz parte
    //     do resultado — só `GetAllChildren()` dela, recursivamente, vira `IReadOnlyList<OutlineNode>`),
    //     OU `null` quando o documento não tem NENHUM `/Outlines` — achado empírico (não documentado
    //     claramente na API): `ReadOutline` trata `null` como lista vazia.
    //   - `PdfOutline.GetDestination()` devolve `PdfDestination` (namespace `iText.Kernel.Pdf.Navigation`)
    //     ou `null` (nó sem `/Dest` nem `/A` — organizacional puro) -> `PageIndex = null` direto, sem
    //     tentar resolver nada.
    //   - `PdfDestination.GetDestinationPage(IPdfNameTreeAccess names)` resolve QUALQUER subtipo de
    //     destino pro `PdfObject` da página-alvo — inclusive destino NOMEADO (`PdfNamedDestination`/
    //     `PdfStringDestination`, via a árvore `/Dests` do catálogo): `names` vem de
    //     `doc.GetCatalog().GetNameTree(PdfName.Dests)`, CHEAP (mesmo `PdfDocument` já aberto pela
    //     leitura, sem I/O nem parse extra) — não havia motivo pra pular a resolução nomeada como o
    //     brief cogitava como alternativa ("else null + document"). Se o `PdfObject` resolvido não for
    //     um `PdfDictionary` que `doc.GetPage(dict)` reconhece, `PageIndex` fica `null` (destino
    //     quebrado/inesperado tratado como "sem página", nunca derruba a leitura da árvore inteira).
    //
    // ACHADO EMPÍRICO (sonda, task-5-report.md): página-alvo de um bookmark REMOVIDA via `DeletePages`
    // (que chama `doc.RemovePage` em modo stamping, reader+writer) — o PRÓPRIO iText já PODA da árvore,
    // na hora da remoção, o nó de outline cujo destino apontava pra aquela página; o nó inteiro
    // desaparece (não sobra com `PageIndex = null`). `ReadOutline` não precisa de nenhum tratamento
    // especial pra esse caso — a árvore que ele lê de um PDF pós-`DeletePages` já vem consistente por
    // conta do próprio iText, nunca com uma referência pendurada pra uma página que não existe mais.
    //
    // ACHADO EMPÍRICO 2 (revisão pós-Task 5, item Important — task-5-report.md, seção "## Fix"):
    // página-alvo de um bookmark MOVIDA via `MovePage` (que chama `doc.MovePage`, reordena a árvore de
    // páginas SEM remover/recriar o dicionário da página) — o destino sobrevive normalmente (o
    // `PdfDictionary` da página é o MESMO objeto, só reordenado; `GetPageNumber` reflete a posição
    // NOVA). `PageIndex` do nó movido passa a refletir o índice de destino de `MovePage`, e os DEMAIS
    // bookmarks deslocam pela mesma semântica de "list splice" já provada pro conteúdo de página em
    // `MovePage_BranchAndBoundaryCoverage_...` (Editing.Tests) — ver
    // `ReadOutline_MovePageRelocatesBookmarkTarget_IndexesShiftConsistently`.
    //
    // LIMITE DE PROFUNDIDADE (revisão pós-Task 5, item Important — defesa em profundidade): PDFs de
    // origem EXTERNA podem ter um `/Outlines` malformado (cíclico, ou simplesmente aninhado ALÉM do
    // razoável) — `ReadOutline` para de descender além de 64 níveis (`PdfEditor.MaxOutlineDepth`),
    // devolvendo o nó no limite com `Children` vazio em vez de recursar infinitamente
    // (`StackOverflowException` não é capturável em .NET — derrubaria o processo). 64 é generoso pra
    // qualquer sumário real; nenhum documento de uso comum passa de uma dezena de níveis.
    IReadOnlyList<OutlineNode> ReadOutline(byte[] pdf);

    // --- Task 1 (Plano 3c): motor de formulários AcroForm --------------------------------------
    //
    // GATE DE ASSINATURA: `ReadFormFields`/`HasXfa` SEM gate — leitura pura, mesma política uniforme
    // de `ReadAnnotations`/`HasSignatures`/`ReadOutline` acima (`pdf` nunca é
    // escrito). `SetFormFields`/`FlattenForm` COM gate (`GuardAgainstSignedDocument`) — mutam o `pdf`
    // recebido como parâmetro alvo, mesmo raciocínio de defesa em profundidade de
    // AddAnnotation/RotatePages/etc.: editar valores ou achatar campos de um documento assinado
    // invalidaria a assinatura (spec ICP-Brasil §5.2). Assinatura digital em si é um CAMPO de
    // formulário (`/FT /Sig`) — por isso este bloco vem depois de `HasSignatures`/`StripSignatures`
    // acima, que já tratam esse caso especial; preencher/achatar um documento assinado fica DEFERIDO
    // ao Plano 4 (decisão de escopo registrada no brief desta task) — o gate aqui é só a recusa +
    // mensagem pt-BR, não uma tentativa de suportar o caso.
    //
    // HIPÓTESE + RECONCILIAÇÃO (reflexão sobre itext.forms.dll 9.7.0 do cache NuGet + sonda ao vivo —
    // ver task-1-report.md):
    //   - `PdfAcroForm.GetAcroForm(doc, false)` -> `null` quando o documento não tem NENHUM AcroForm
    //     (confirmado empiricamente) -> `ReadFormFields` trata como lista vazia, mesmo padrão de
    //     `ReadOutline`/`GetOutlines(false)` nulo.
    //   - `GetAllFormFields()` devolve `IDictionary<string, PdfFormField>` (`LinkedDictionary`,
    //     ordem de inserção preservada) — cada valor é a subclasse concreta real
    //     (`PdfTextFormField`/`PdfButtonFormField`/`PdfChoiceFormField`/`PdfSignatureFormField`).
    //     Checkbox E radio são AMBOS `PdfButtonFormField` (`/FT /Btn`) — distinguidos por
    //     `IsRadio()`/`IsPushButton()` (nenhum dos 2 -> Checkbox); Combo/ListBox são AMBOS
    //     `PdfChoiceFormField` (`/FT /Ch`) — distinguidos por `IsCombo()`.
    //   - Nome do estado "on" do checkbox: NÃO é uma constante fixa ("Yes") — é o que quer que
    //     `SetValue` grave (sonda ao vivo: `SetValue("Yes")` produziu `/AP/N` com chaves
    //     `[Off, Yes]`, e `GetAppearanceStates()` devolve exatamente isso). `ReadFormFields` lê o
    //     nome real via `GetAppearanceStates()`, nunca assume "Yes".
    //   - Export values do radio: `GetAppearanceStates()` no campo PAI (grupo, não cada kid)
    //     devolve a UNIÃO dos estados de TODOS os widgets-filho (sonda ao vivo, grupo com kids "M"/
    //     "F": `[M, Off, F]`) — não precisa iterar `GetKids()` manualmente para montar `Options`.
    //   - `SetValue(string)` de 1 argumento REGENERA a aparência por DEFAULT (sonda ao vivo:
    //     `/AP`/`/AP/N` presentes após `SetValue` sem o 2º argumento `generateAppearance`) — ao
    //     contrário do que o brief cogitava como precisando de um `SetGenerateAppearance` explícito;
    //     `SetFormFields` não liga nada explicitamente, confia no default.
    //   - `FlattenFields()` (sem argumentos) remove o AcroForm inteiro quando não sobra nenhum campo
    //     (sonda ao vivo: `PdfAcroForm.GetAcroForm(doc, false)` pós-flatten devolve `null`) E remove
    //     o(s) widget(s) da(s) página(s) (contagem de anotações da página cai a 0) — `ReadFormFields`
    //     pós-flatten fica vazia por CONSTRUÇÃO (mesmo caminho "AcroForm nulo -> lista vazia" acima),
    //     não por um caso especial.
    //   - Detecção XFA: **NÃO** usa `PdfAcroForm.GetXfaForm()`/`HasXfaForm()`/`XfaForm.IsXfaPresent()`
    //     — ACHADO EMPÍRICO (surpresa, sonda ao vivo): `PdfAcroForm.GetAcroForm(doc, false)` relendo
    //     um documento cujo AcroForm já tem QUALQUER valor sob `/XFA` (mesmo um array vazio, dummy)
    //     LANÇA `PdfException` ("Root element is missing") — o construtor de `PdfAcroForm` tenta
    //     parsear `/XFA` como XML incondicionalmente sempre que a chave existe, então até `HasXfa`
    //     ficaria inutilizável para o próprio caso que deveria detectar (um PDF com XFA malformado/
    //     incompleto, que é exatamente o tipo de arquivo real que existe por aí). `HasXfa` inspeciona
    //     o dicionário CRU (`doc.GetCatalog().GetPdfObject().GetAsDictionary(PdfName.AcroForm)?.
    //     ContainsKey(PdfName.XFA)`), nunca instancia `PdfAcroForm` — detector puro de PRESENÇA da
    //     chave, sem depender do conteúdo ser XML válido.
    //   - Validação de valor (combo/radio): iText NÃO valida — `SetValue`/`SetListSelected` aceitam
    //     qualquer string, mesmo fora das opções definidas (sonda ao vivo, confirmado para os 2
    //     caminhos) — a checagem "`ArgumentException` pt-BR pra valor fora das opções" em
    //     `SetFormFields` é responsabilidade DESTE módulo, não algo que o iText garante de graça.
    //
    // ÍNDICES: `PageIndex` 0-based, mesma convenção do resto do contrato.
    //
    // REVIEW (Task 1 fix) — CONTRATO XFA PINADO nos 3 métodos abaixo que NÃO são o detector: um
    // documento com formulário XFA (`HasXfa` verdadeiro) faz `ReadFormFields`/`SetFormFields`/
    // `FlattenForm` lançarem `PdfEditingException` — achado empírico (não uma decisão deliberada de
    // design nova, mas um comportamento REAL que precisa estar documentado e testado, não só
    // incidental): os 3 chamam `PdfAcroForm.GetAcroForm(doc, false)` internamente, que LANÇA
    // `PdfException` ao tentar parsear `/XFA` como XML (ver HIPÓTESE de `HasXfa` acima) — capturado
    // pelo `catch (ITextException)` genérico de cada método e envolvido em `PdfEditingException`
    // (mesmo canal neutro de qualquer outra falha do iText, `WrapGeneric`). Chame `HasXfa` ANTES de
    // qualquer um dos 3 pra decidir se o documento é editável por este módulo (formulário XFA nunca
    // é — só o AcroForm tradicional).
    /// Leitura pura de TODOS os campos de formulário (AcroForm) do documento, sem gate de assinatura
    /// (política uniforme — ver bloco de decisão acima). Documento sem NENHUM AcroForm -> lista
    /// vazia (nunca `null`). Documento XFA (`HasXfa` verdadeiro) -> `PdfEditingException` (ver bloco
    /// XFA acima) — chame `HasXfa` antes.
    IReadOnlyList<FormFieldData> ReadFormFields(byte[] pdf);
    /// `true` quando o AcroForm do documento tem uma entrada `/XFA` (formulário dinâmico XFA,
    /// incompatível com o preenchimento AcroForm tradicional que este módulo escreve) — detector de
    /// PRESENÇA da chave, não de validade do conteúdo (ver HIPÓTESE acima). Leitura pura, sem gate.
    /// Único dos 4 métodos desta seção que NUNCA lança por causa de XFA (é o próprio detector — ver
    /// bloco XFA acima).
    bool HasXfa(byte[] pdf);
    /// Define o valor de 1+ campos pelo nome (`values`: nome -> valor). GATE de assinatura. Campo
    /// citado em `values` que não existe no documento -> `ArgumentException` pt-BR NOMEANDO o campo;
    /// campo `IsReadOnly` -> `ArgumentException` pt-BR recusando NOMEANDO o campo; campo
    /// `FormFieldType.Other` (push button ou campo de assinatura) -> `ArgumentException` pt-BR
    /// NOMEANDO o campo (review, Task 1 fix: nenhum dos 2 é preenchível por este contrato — sem esta
    /// recusa, `SetValue` num push button descarta o valor SILENCIOSAMENTE, e num campo de assinatura
    /// grava a string crua em `/V`, um risco real porque o Plano 4 vai assinar esses mesmos
    /// placeholders); valor fora das opções válidas de um campo Radio/Combo/ListBox ->
    /// `ArgumentException` pt-BR (Checkbox/Text não são validados contra `Options` — ver XML doc de
    /// `FormFieldData.Options`, que para Checkbox exclui "Off" de propósito, e "Off" continua sendo
    /// um valor legítimo de desmarcar). TODAS as entradas de `values` são validadas (existência +
    /// readonly + tipo preenchível + opção) ANTES de escrever QUALQUER campo — mesmo espírito de
    /// `RotatePages`/`DeletePages`/`SplitByRanges` (nunca aplica metade de um pedido e falha na
    /// outra metade). Documento XFA (`HasXfa` verdadeiro) -> `PdfEditingException` (ver bloco XFA
    /// acima) — chame `HasXfa` antes.
    byte[] SetFormFields(byte[] pdf, IReadOnlyDictionary<string, string> values);
    /// Achata (flatten) todos os campos de formulário do documento — os campos deixam de ser
    /// editáveis, seus valores viram conteúdo estático da página (mesma aparência visual — appearance
    /// stream do widget "impressa" na página), e os widgets/o AcroForm são removidos
    /// (`ReadFormFields` pós-flatten devolve lista vazia). GATE de assinatura. Documento sem NENHUM
    /// AcroForm -> no-op (mesmo espírito de `StripSignatures`), nunca lança. Documento XFA (`HasXfa`
    /// verdadeiro) -> `PdfEditingException` (ver bloco XFA acima) — chame `HasXfa` antes.
    byte[] FlattenForm(byte[] pdf);

    // --- Task 1 (Plano 7): motor ImageToPdf ------------------------------------------------------
    //
    // ARQUITETURA (decisão de vínculo, brief do Plano 7): imagens convertem pra PDF NA FRONTEIRA —
    // este método é a ÚNICA costura de conversão do app; tudo rio abaixo (visualizador/sessão/gates)
    // só enxerga PDFs depois disso. iText confinado aqui, mesma fronteira AGPL de sempre (AgplGuardTests).
    //
    // HIPÓTESE + RECONCILIAÇÃO EMPÍRICA (probe project isolado — mesmo método das Tasks 8/9 do Plano
    // 3a — ver task-1-report.md, Plano 7, para o trilho completo):
    //   - EXIF Orientation: `ImageDataFactory.Create` NÃO honra o tag Orientation — achado empírico:
    //     uma fixture com Orientation=6 (pixels pré-rotacionados 90° CCW) reportou W=150/H=200 (os
    //     pixels CRUS armazenados), NUNCA W=200/H=150 (que seria "já corrigido"). `ImageToPdf` lê o
    //     tag Orientation com um parser compacto de APP1/TIFF (sem pacote novo — só bytes crus) e
    //     aplica a correção via MATRIZ DE TRANSFORMAÇÃO no desenho da imagem (`PdfCanvas.ConcatMatrix`
    //     — ver `PdfEditor.ComputeRotationMatrix`), NUNCA via `PdfPage.SetRotation`. REVISÃO PRÉ-MERGE
    //     (I3, "o /Rotate collision"): a 1ª versão usava `SetRotation`, que fazia CADA foto convertida
    //     com EXIF != 1 nascer como "página girada" — na época isso bloqueava anotação/assinatura (o gate
    //     de rotação do Plano 3b, REMOVIDO depois pelo plano páginas-giradas). Fix por construção, mantido:
    //     a página nasce DIRETO no tamanho CORRIGIDO (upright) com `/Rotate` SEMPRE 0 — a foto convertida é
    //     uma página comum, sem rotação para o usuário "desgirar" no Organizar nem para a imposição/OCR
    //     compensarem. `/Rotate` 0 no resultado é invariante assertado por teste, MESMO com EXIF Orientation=6. Confirmado empiricamente (render via
    //     PDFium, motor independente do iText que escreveu) que a matriz produz cores de canto
    //     IDÊNTICAS ao render da MESMA foto sem EXIF nenhum — a correção visual continua funcionando,
    //     só o MECANISMO mudou.
    //   - DPI: `ImageData.GetDpiX()/GetDpiY()` devolvem 0 quando o arquivo não tem segmento de
    //     densidade (JFIF APP0 pro JPEG) — confirmado removendo o APP0 de um JPEG real. Fallback pra
    //     96 quando <= 0 (ausente ou explicitamente zero).
    //   - PNG com canal alpha: `ImageDataFactory.Create` + `PdfCanvas.AddImageFittedIntoRectangle`
    //     gera `/SMask` automaticamente no XObject de imagem resultante (confirmado inspecionando o
    //     dicionário cru) — PDFium compõe o SMask corretamente: região TOTALMENTE transparente
    //     (alpha=0, mesmo sobre RGB preto de propósito) renderiza BRANCA (fundo da página), nunca preta.
    //   - JPEG CMYK: não construível sinteticamente sem pacote novo (o encoder JPEG do GDI+/System.
    //     Drawing só escreve YCbCr/RGB). Reflexão sobre itext.io.dll 9.7.0 mostra que `JpegImageData`
    //     TEM campos internos de suporte a CMYK (`colorEncodingComponentsNumber`, `colorTransform`,
    //     `inverted`, `decode`) — sugere que o caminho de EMBUTIR provavelmente funciona — mas a
    //     RENDERIZAÇÃO via PDFium/Docnet de um `/DeviceCMYK`+`/Decode` embutido num JPEG é INTESTÁVEL
    //     sem essa fixture real. Decisão FAIL-CLOSED (brief): `ImageToPdf` detecta JPEG CMYK por
    //     varredura CRUA do marcador SOF (nº de componentes de cor == 4), independente do iText, e
    //     RECUSA tipado — nunca arrisca produzir um PDF que renderize errado silenciosamente.
    //
    /// Converte 1 imagem (JPG ou PNG) num PDF de 1 página do TAMANHO DA IMAGEM
    /// (pt = px × 72 / DPI; DPI ausente/zero no metadado → fallback 96, com um PISO mínimo de tamanho
    /// de página — ver `PdfEditor` — pra imagens degeneradas tipo 1x1px). Foto JPEG com EXIF
    /// Orientation != 1 é corrigida via MATRIZ DE TRANSFORMAÇÃO no desenho da imagem (ver bloco acima)
    /// — abre UPRIGHT, e a página resultante NUNCA gira (`/Rotate` sempre 0, mesmo para fotos com EXIF
    /// Orientation != 1: a foto vira uma página comum, ver bloco acima). PNG com canal alpha preserva
    /// transparência (SMask). `bytes` que não é JPEG/PNG por magic bytes, corrompido (magic bytes ok
    /// mas iText não decodifica), JPEG CMYK, ou imagem além do teto de pixels suportado (ver
    /// `PdfEditor.MaxImagePixels` — decidido por varredura de HEADER, ANTES de decodificar, pra nunca
    /// pagar o custo do decode numa imagem que vai ser recusada) → `PdfEditingException` pt-BR
    /// nomeando o motivo — a mensagem de "não é JPG/PNG válido" sempre NOMEIA os formatos suportados.
    byte[] ImageToPdf(byte[] image);

    /// Abrir imagens (Task 1, 2026-10-17): N imagens JPG/PNG -> 1 PDF com 1 página POR IMAGEM, na ordem
    /// da sequência (consumida UMA vez, página a página — o chamador pode produzir as imagens sob demanda) — cada página com exatamente as regras de `ImageToPdf` (tamanho pela DPI, piso, EXIF por
    /// matriz, `/Rotate` 0, SMask, CMYK/teto de pixels recusados). Usado pelo App para TIFF de várias
    /// páginas (cada quadro decodificado via WIC vira um PNG) e pelos demais formatos decodificados no App.
    /// Nula -> `ArgumentNullException`; vazia -> `ArgumentException`; QUALQUER imagem inválida ->
    /// `PdfEditingException` (mesmas mensagens de `ImageToPdf`); exceção lançada pela PRÓPRIA sequência sai
    /// intacta. Em todos os casos nenhum PDF parcial é devolvido.
    byte[] ImagesToPdf(IEnumerable<byte[]> images);

    /// Abrir imagens (Task 2, 2026-10-17): SVG -> PDF VETORIAL de 1 página (formas e texto continuam vetor; o
    /// texto é extraível). Tamanho da página: `width`/`height` absolutos do SVG (px a 96 dpi = 0,75 pt; pt, mm,
    /// cm, in, pc, em); só um deles + `viewBox` -> o outro pela proporção do `viewBox`; só `viewBox` -> o
    /// `viewBox` em px; nada disso (ou percentuais) -> A4 retrato. Página fora de 1..14.400 pt (o limite do
    /// PDF, 200 polegadas) -> `PdfEditingException` pt-BR. SEGURANÇA: nenhum recurso externo é lido — nem
    /// rede, nem arquivo local (imagens, CSS, fontes por URL); só `data:` URIs embutidas no próprio SVG; DTD
    /// e entidades externas não são expandidas. Fontes: as 14 fontes-base do PDF (acentos pt-BR via
    /// WinAnsi). Aceita .svgz (gzip) e a codificação da declaração XML (UTF-8/16, ISO-8859-1, windows-1252).
    /// LIMITES (recusa pt-BR antes de converter): 20 MB (também depois de descompactar), 256 níveis de
    /// aninhamento (contando os saltos de `<use>`), 200.000 elementos, 100.000 cópias por `<use>`, `<use>`
    /// circular. Nulo -> `ArgumentNullException`; SVG inválido -> `PdfEditingException` pt-BR.
    byte[] SvgToPdf(byte[] svg);

    /// Abrir textos (Task 3, 2026-10-17): texto simples (já decodificado — ver `mPdf.Documents.DecodificacaoDeTexto`)
    /// -> PDF A4 retrato, margens de 2 cm, DejaVu Sans Mono 10 pt EMBUTIDA (subconjunto; acentos pt-BR, €, –, “”),
    /// 80 colunas x 60 linhas por página. Tabs expandidas até a próxima coluna múltipla de 8; linhas longas quebradas
    /// por caractere na margem; `\f` (form feed) começa nova página (um `\f` no fim não gera página em branco);
    /// CRLF/CR aceitos. Caracteres de controle e de formatação invisíveis são descartados; caracteres fora da fonte
    /// viram U+FFFD (nunca exceção). O texto é extraível (cópia devolve o texto original, com as quebras de linha da
    /// página). Texto vazio -> 1 página em branco. Mais de `LimitesDeTexto.MaxPaginasTexto` páginas ->
    /// `PdfEditingException` pt-BR ANTES de desenhar. Nulo -> `ArgumentNullException`.
    byte[] TextoParaPdf(string texto);

    /// Abrir textos (Task 3, 2026-10-17): linhas de CSV (já lidas — ver `mPdf.Documents.LeitorCsv`) -> PDF com uma
    /// TABELA: bordas finas, DejaVu Sans Mono (negrito no cabeçalho), cabeçalho (`temCabecalho`: a 1ª linha) repetido
    /// em toda página. Largura das colunas pelo conteúdo (teto de 40 caracteres); cabe em A4 retrato a 9 pt -> retrato;
    /// senão paisagem, reduzindo a fonte até 6 pt; ainda assim larga demais -> colunas proporcionais e o texto da célula
    /// quebra. Larga demais até para o mínimo legível (8 caracteres por coluna a 6 pt) -> FAIXAS de colunas: a tabela é
    /// desenhada por grupos de colunas consecutivas, a 1ª coluna repetida em toda faixa e o rótulo "Colunas 1–12 de 40
    /// (faixa 1 de 4)" no topo de cada página. Colunas vazias no fim de todas as linhas são ignoradas. `preambulo`:
    /// linhas de título do CSV (antes do cabeçalho), desenhadas acima da tabela só na 1ª página. Números no formato pt-BR (1.234,56; -5,00; (1.234,56); R$ 10,00; 12,5%) alinhados à direita (o
    /// cabeçalho também, se a coluna toda é numérica). Linhas irregulares completadas. Desenho direto página a página (cada página é
    /// descarregada; 50.000 linhas em ~2 s). Sem linhas (ou só linhas vazias) ->
    /// `PdfEditingException` "o arquivo está vazio" (decisão: erro, não página de aviso). Acima de
    /// `LimitesDeTexto.MaxLinhasCsv`/`MaxColunasCsv`/`MaxCaracteresPorCelulaCsv`/`MaxPaginasCsv` -> `PdfEditingException`
    /// pt-BR. Nulo -> `ArgumentNullException`.
    byte[] CsvParaPdf(IReadOnlyList<IReadOnlyList<string>> linhas, bool temCabecalho, IReadOnlyList<string>? preambulo = null);

    /// Abrir textos (Task 4, 2026-10-17): documento formatado NEUTRO (o App o monta a partir do RTF) -> PDF por iText
    /// Layout (parágrafos fluindo pelas páginas). Página = `documento.Pagina` (A4 com margens de 2,5 cm por padrão;
    /// valores absurdos viram o limite). Fontes EMBUTIDAS (subconjunto, texto extraível): a família do trecho é só uma
    /// dica, mapeada para DejaVu Sans / DejaVu Serif / DejaVu Sans Mono (ver `DocumentoFormatadoConversion`), com as
    /// variantes REAIS de negrito e itálico; caractere fora da fonte escolhida usa a DejaVu Sans e, fora dela também,
    /// o U+FFFD da fonte. Negrito, itálico, sublinhado, tachado, tamanho, cor, alinhamento, recuos, espaço antes/depois,
    /// marcador de lista (recuo pendente), `\t` (tabulação) e `\n` (quebra de linha) dentro do trecho, quebra de página
    /// antes do parágrafo. Documento sem parágrafos -> 1 página em branco. Acima de
    /// `LimitesDeDocumentoFormatado` -> `PdfEditingException` pt-BR ("Não foi possível converter o documento: motivo";
    /// parágrafos/caracteres conferidos ANTES de desenhar, páginas durante a paginação). Nulo -> `ArgumentNullException`.
    byte[] DocumentoFormatadoParaPdf(DocumentoFormatado documento);

    /// Sniff por magic bytes (JPEG: `FF D8`; PNG: `89 50 4E 47`) — SEM decodificar a imagem, sem
    /// tocar iText — usado pela camada de App (Tasks 2-4 do Plano 7) pra filtrar/validar seleção de
    /// arquivo sem enxergar iText (mesmo espírito de `HasXfa`: detector de PRESENÇA da assinatura de
    /// formato, não de validade do conteúdo — um JPEG corrompido ainda começa com `FF D8` e volta
    /// `true` aqui; só `ImageToPdf` decodifica de verdade e pode recusar por corrupção). `false` pra
    /// bytes nulos/vazios/curtos demais ou qualquer assinatura que não seja JPEG/PNG.
    bool IsSupportedImage(byte[]? bytes);

    // --- Task 3 (Plano 7): imagem-como-anotação ("🖼 Imagem" — click-to-place sobre a página) --------
    //
    // ACHADO (brief desta task): o caminho AddAnnotation/AnnotationKind.ImageStamp (Task 9, Plano 3a —
    // consumido por DocumentViewModel.PlaceStampAtAsync, o MESMO mecanismo que "🖼 Imagem" reusa) foi
    // implementado ANTES do teto de pixels e da correção de EXIF existirem (Task 1, Plano 7,
    // `ImageToPdf`) — nunca ganhou nenhum dos dois retroativamente. Os 2 métodos abaixo expõem, pro
    // App decidir ANTES do modo de colocação, exatamente a MESMA lógica que `ImageToPdf` já usa
    // internamente — sem duplicar os parsers (JPEG SOF/PNG IHDR resilientes a overflow; TIFF/IFD0 de
    // EXIF) numa 2ª cópia do lado do App, que divergiria silenciosamente na 1ª correção futura de
    // qualquer um dos dois.

    /// `true` quando `bytes` está DENTRO do mesmo teto de pixels que `ImageToPdf` aplica
    /// (`PdfEditor.MaxImagePixels`, 50MP) — decidido por VARREDURA DE HEADER (JPEG: marcador SOF; PNG:
    /// IHDR), sem decodificar a imagem, mesma técnica/mesmos parsers do teto de `ImageToPdf` (nunca
    /// reimplementados aqui — reusados). Usado pela camada de App (Task 3, Plano 7 — "🖼 Imagem") pra
    /// recusar uma imagem grande demais ANTES do modo de colocação, sem pagar o custo de decodificar
    /// (WPF, do lado do App) uma imagem que vai ser recusada de qualquer forma. FAIL-OPEN: bytes nulos/
    /// vazios/com header ilegível ou truncado (não dá pra ler dimensões com confiança) -> `true` — este
    /// método só existe pra pegar "grande demais SABIDO"; um formato desconhecido ou corrompido é
    /// responsabilidade de `IsSupportedImage`/do decode real, não deste teto.
    bool IsWithinImagePixelLimit(byte[] bytes);

    /// Rotação EXIF (tag Orientation, 0x0112) de um JPEG, em graus HORÁRIOS normalizados (0/90/180/270)
    /// — mesmo parser puro (sem iText, sem decodificar pixels) que `ImageToPdf` já usa internamente pra
    /// corrigir fotos de celular via matriz de transformação (nunca reimplementado aqui). Exposto pro
    /// App (Task 3, Plano 7 — "🖼 Imagem") pré-normalizar os PIXELS de uma foto ANTES de embutir como
    /// anotação: `AddAnnotation`/`AnnotationKind.ImageStamp` nunca aplicou nenhuma correção de EXIF
    /// (diferente de `ImageToPdf`) — a correção de pixels em si é 100% App-side (WPF, que não pode
    /// entrar em `mPdf.Editing` — ver `AgplGuardTests`/`mPdf.Editing.csproj`); este método só expõe a
    /// LEITURA do ângulo. PNG (sem EXIF), JPEG com Orientation 1/ausente, ou `bytes` nulo/curto/
    /// malformado demais pra ler com confiança -> `0` (nunca lança — mesma defesa em profundidade do
    /// parser interno). 2/4/5/7 (espelhamento) -> `0`, mesmo escopo v1 de `ImageToPdf`.
    int ReadJpegExifOrientation(byte[] image);

    /// FIX (revisão pós-merge da Task 3, Plano 7 — "🖼 Imagem"): `true` quando `bytes` é um JPEG com 4
    /// componentes de cor no marcador SOF (CMYK/YCCK) — mesmo detector que `ImageToPdf` já aplica
    /// inline (varredura de SOF, decisão fail-closed do Task 1: render CMYK embutido via PDFium é
    /// intestável sem fixture real), agora exposto pro App recusar ANTES do modo de colocação no
    /// caminho `AddAnnotation`/`AnnotationKind.ImageStamp` — esse caminho (Task 9, Plano 3a, reusado
    /// por `DocumentViewModel.ToggleStampTool`/`ToggleImageTool`) nunca teve recusa de CMYK nenhuma
    /// (implementado ANTES do detector existir, nunca retrofitado — mesma lacuna histórica do teto de
    /// pixels, ver `IsWithinImagePixelLimit`). Varredura de HEADER pura (mesmo parser
    /// `TryReadJpegSofInfo`, nunca reimplementado aqui), sem decodificar nada. `bytes` que não é JPEG
    /// por magic bytes, nulo/curto demais, ou com SOF ilegível/truncado -> `false` (sem opinião — nunca
    /// "detecta" CMYK sem confiança nenhuma sobre o header). ACEITO (revisão): a GALERIA de carimbos
    /// (`ToggleStampTool`, Task 9/Plano 3a) continua sem este gate — só `ToggleImageTool` (Task 3,
    /// Plano 7) o consulta; a mesma correção pra galeria fica ledgerada, não implementada aqui.
    bool IsCmykJpeg(byte[] bytes);

    // --- Task 3 (Plano 15): camada de texto invisível de OCR ------------------------------------
    //
    // GATE DE ASSINATURA: COM gate (`GuardAgainstSignedDocument`) — grava conteúdo novo em páginas
    // do `pdf` recebido como alvo, mesmo raciocínio de defesa em profundidade de
    // AddAnnotation/RotatePages/SetFormFields (editar um documento assinado invalidaria a assinatura,
    // spec ICP-Brasil §5.2); o App (Task 4) captura `PdfSignedDocumentException` e oferece o mesmo
    // fluxo "cópia não-assinada" das outras edições.
    //
    // MAPEAMENTO px→pt + ROTAÇÃO (mesma disciplina de frame do carimbo do Plano 3b/4 —
    // `/Rotate` é atributo de EXIBIÇÃO, o conteúdo é gravado no frame NÃO-rotacionado do MediaBox;
    // ver `PdfEditor.ApplyOcrTextLayer`/`DisplayFrame.TextMatrix`): o bitmap de OCR foi rasterizado NA
    // orientação exibida (o `PdfDocumentRenderer`/PDFium já aplica `/Rotate`), então para uma página
    // com `/Rotate` 90/270 a largura-fonte px corresponde à ALTURA do MediaBox e vice-versa. Cada
    // caixa (px, topo-esquerda) é convertida para um ponto do MediaBox (pt, inferior-esquerda) e o
    // texto é gravado com uma matriz de texto que aplica a rotação INVERSA (-`/Rotate`) — assim,
    // quando o leitor exibe a página girada, o texto aparece alinhado sobre a imagem original.
    //
    // INVISÍVEL: cada palavra é gravada com `PdfCanvas.BeginText()` +
    // `SetTextRenderingMode(TextRenderMode.INVISIBLE)` (render mode 3 — não pinta tinta nenhuma),
    // fonte padrão Helvetica, tamanho ajustado à ALTURA da caixa em pt. Extraível (busca/cópia/
    // Ctrl+F) mas invisível no render (diff de pixel ~zero — provado por teste).
    /// Grava uma camada de texto INVISÍVEL (render mode 3) por página a partir de `layers`, tornando
    /// um PDF-imagem pesquisável/copiável SEM alterar sua aparência. Caixa de texto vazio/só-espaços
    /// é ignorada. `layers` vazio -> devolve um PDF equivalente (reprocessado, nunca os bytes
    /// originais intocados), sem lançar. `PageIndex` fora do intervalo -> `ArgumentOutOfRangeException`
    /// pt-BR (mesma disciplina de `ValidatePageIndex`), antes de gravar qualquer coisa. Documento
    /// assinado -> `PdfSignedDocumentException` (ver bloco acima).
    byte[] ApplyOcrTextLayer(byte[] pdf, IReadOnlyList<OcrTextLayer> layers);

    // --- Task 2 (SDD "Salvar como PDF/A"): contrato neutro de fabricação de PDF/A --------------

    /// Cria um PDF/A NOVO (níveis "b") compondo uma imagem por página + OutputIntent sRGB + XMP de
    /// conformidade. Cada página recebe a imagem ocupando a página inteira; se `PdfAPaginaImagem.Texto`
    /// tiver caixas, desenha texto INVISÍVEL (render mode 3) por cima com a fonte embutida
    /// `fonteInvisivelTtf` (reusa a matemática px->pt de `ApplyOcrTextLayer` — `DisplayFrame.TextMatrix`, rotação 0). O
    /// `PdfADocument` do iText RECUSA gerar fora das regras do PDF/A — se retorna bytes, o documento é
    /// válido por construção. PRECONDIÇÃO: se alguma página traz `Texto` não-vazio, `fonteInvisivelTtf`
    /// (TTF embutível) é obrigatório; caso contrário pode ser null.
    byte[] CriarPdfADeImagens(
        IReadOnlyList<PdfAPaginaImagem> paginas, PdfANivel nivel, PdfAMetadados metadados,
        byte[]? fonteInvisivelTtf);

    // --- Corrigir texto (2026-10-09): remoção real (pdfSweep) + texto novo ------------------------

    /// Estilo do texto encontrado em `areaPt` (pontos, relativos à origem da CropBox — ver o bloco
    /// "FRAME DE COORDENADAS" acima de `TextStyleProbe`) na página `pageIndex` (0-based);
    /// null se não houver texto na área. LANÇA `PdfEditingException` ("Corrigir texto funciona só em texto na
    /// horizontal.") quando a área só tem texto fora da horizontal NA TELA (inclinado além de ~30°, vertical,
    /// de cabeça para baixo) — em qualquer página, girada ou não —, e `PdfEditingException` "Não foi possível
    /// processar o PDF." para conteúdo malformado. Quem chama tem de tratar as duas saídas (null e exceção).
    TextStyleProbe? ProbeTextStyle(byte[] pdf, int pageIndex, PdfQuad areaPt);

    /// Remove DE VERDADE tudo dentro de `correction.AreaPt` (glifos — inclusive invisíveis de OCR — e
    /// pixels de imagem, pintados com `BackgroundArgb`) e escreve `NewText` visível com fonte padrão-14.
    /// Coordenadas relativas à origem da CropBox (ver `TextStyleProbe`). Anotações da página são
    /// preservadas (o pdfSweep roda com `processAnnotations=false`).
    /// Documento assinado -> `PdfSignedDocumentException`; página inválida ->
    /// `ArgumentOutOfRangeException` pt-BR (mesma disciplina de `ApplyOcrTextLayer`).
    /// Exceções: `ArgumentException` (área inválida), `PdfEditingException` (caracteres não suportados
    /// pela fonte / falha de processamento), `PdfSignedDocumentException`, `PdfPasswordRequiredException`.
    byte[] ApplyTextCorrection(byte[] pdf, TextCorrection correction);

    /// Largura em pontos de `text` na fonte padrão-14 equivalente a (família, negrito, itálico, tamanho).
    double MeasureTextWidth(TextFontFamily family, bool bold, bool italic, double sizePt, string text);
}

public static class PdfEditorFactory
{
    public static IPdfEditor Create() => new PdfEditor();
}

/// Abrir textos (Task 3): limites de `TextoParaPdf`/`CsvParaPdf`. Os de CSV são os MESMOS números do leitor
/// (`mPdf.Documents.LeitorCsv`), conferidos por teste no App.
public static class LimitesDeTexto
{
    public const int MaxPaginasTexto = 5_000;
    public const int MaxLinhasCsv = 100_000;
    /// Revisão final M6: era 50. Acima do que cabe legível na paisagem, o CSV é paginado em FAIXAS de colunas.
    public const int MaxColunasCsv = 200;
    /// Revisão final M7: teto de páginas do PDF de um CSV (como o do TXT).
    public const int MaxPaginasCsv = 5_000;
    public const int MaxCaracteresPorCelulaCsv = 5_000;
}

// ---- Abrir textos, Task 4 (2026-10-17): documento formatado neutro (RTF -> PDF) ---------------------------------------

public enum AlinhamentoDoParagrafo { Esquerda, Centro, Direita, Justificado }

/// Trecho de texto com a mesma formatação. `Texto` pode ter `\t` (tabulação) e `\n` (quebra de linha sem novo
/// parágrafo). `Familia` é o nome da fonte do documento de origem, só como DICA (o motor escolhe uma fonte embutida).
/// `CorArgb`: 0xAARRGGBB (o alfa é ignorado).
public sealed record TrechoFormatado(string Texto)
{
    public bool Negrito { get; init; }
    public bool Italico { get; init; }
    public bool Sublinhado { get; init; }
    public bool Tachado { get; init; }
    public float TamanhoPt { get; init; } = 12f;
    public uint CorArgb { get; init; } = 0xFF000000;
    public string? Familia { get; init; }
}

/// Parágrafo. Recuos e espaços em pontos. `Marcador` (lista: "•", "1.", "a.") é desenhado antes do texto com recuo
/// pendente. `TamanhoPadraoPt` dá a altura de um parágrafo vazio. `QuebraDePaginaAntes`: começa numa página nova.
public sealed record ParagrafoFormatado(IReadOnlyList<TrechoFormatado> Trechos)
{
    public AlinhamentoDoParagrafo Alinhamento { get; init; }
    public float RecuoEsquerdoPt { get; init; }
    public float RecuoDireitoPt { get; init; }
    public float RecuoPrimeiraLinhaPt { get; init; }
    public float EspacoAntesPt { get; init; }
    public float EspacoDepoisPt { get; init; }
    public string? Marcador { get; init; }
    public bool QuebraDePaginaAntes { get; init; }
    public float TamanhoPadraoPt { get; init; } = 12f;
}

/// Página e margens, em pontos.
public sealed record PaginaFormatada(
    float LarguraPt, float AlturaPt, float MargemEsquerdaPt, float MargemDireitaPt, float MargemSuperiorPt, float MargemInferiorPt)
{
    /// A4 retrato com margens de 2,5 cm — o padrão quando o documento de origem não diz.
    public static PaginaFormatada A4 { get; } = new(595.28f, 841.89f, 70.87f, 70.87f, 70.87f, 70.87f);
}

/// Documento formatado. `ElementosDescartados` (imagens, objetos) e `TabelasAchatadas` são informativos — o que a
/// leitura deixou de fora ou simplificou; o motor não os usa.
public sealed record DocumentoFormatado(IReadOnlyList<ParagrafoFormatado> Paragrafos)
{
    public PaginaFormatada Pagina { get; init; } = PaginaFormatada.A4;
    public int ElementosDescartados { get; init; }
    public int TabelasAchatadas { get; init; }
}

/// Limites de `DocumentoFormatadoParaPdf` (o leitor de RTF do App para nos mesmos números de parágrafos/caracteres).
public static class LimitesDeDocumentoFormatado
{
    public const int MaxParagrafos = 200_000;
    public const int MaxCaracteres = 5_000_000;
    public const int MaxPaginas = 3_000;
}

/// Canal de erro NEUTRO (revisão pós-M11): qualquer falha do iText ao processar o PDF (arquivo
/// corrompido, xref inválido, etc.) chega ao chamador como uma exceção deste namespace — nunca como
/// um tipo `iText.*` cru, que quebraria a fronteira neutra do contrato tão quanto um `using iText`
/// vazando para o App. A exceção original do iText é preservada em `InnerException`.
public class PdfEditingException : Exception
{
    public PdfEditingException(string message, Exception? inner = null) : base(message, inner) { }
}

/// PDF protegido por senha — caso mais específico e mais ACIONÁVEL de `PdfEditingException` (o
/// chamador pode pedir a senha ao usuário em vez de só reportar falha genérica).
public sealed class PdfPasswordRequiredException : PdfEditingException
{
    public PdfPasswordRequiredException(string message, Exception? inner = null) : base(message, inner) { }
}

/// Documento já contém assinatura(s) — `AddAnnotation`/`RemoveAnnotation` recusam editar (ver
/// precondição documentada em `IPdfEditor`). Tipada (revisão pós-M11, rodada 2) para a Task 5
/// capturar especificamente e oferecer "Editar uma cópia", sem precisar inspecionar a mensagem de
/// uma `InvalidOperationException` genérica (que outras falhas também poderiam lançar).
public sealed class PdfSignedDocumentException : PdfEditingException
{
    public PdfSignedDocumentException(string message, Exception? inner = null) : base(message, inner) { }
}
