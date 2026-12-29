using System;
using System.Collections.Generic;

namespace mPdf.App.Icons;

/// Plano 14 (Task 1) - mapa NOME->GLIFO dos icones Phosphor usados no redesenho. Um icone e renderizado
/// como texto (TextBlock/Run) com FontFamily = {DynamicResource Fonte.Phosphor} (ou .PhosphorFill/
/// .PhosphorBold) e Text = o caractere aqui. As 3 variantes (regular/fill/bold) compartilham o MESMO
/// code point por nome - a VARIANTE e escolhida pela FAMILIA da fonte, nao por um glifo diferente; por
/// isso um unico mapa nome->glifo basta (ver Assets/Fonts + as familias Fonte.* em mPdfTheme.xaml).
///
/// Fonte da verdade: docs/redesign-ref/fonts/codepoints-{regular,fill,bold}.txt (os ~65 icones do
/// mockup; uniao de nomes distintos = 55). Os valores sao code points da Private Use Area (U+Exxx),
/// escritos como escapes uXXXX. Consumido em XAML via a MarkupExtension {icons:PhosphorIcon folder-open}
/// (ver PhosphorIconExtension) ou em code-behind via Ph.Glyph("folder-open").
public static class Ph
{
    /// Nome do icone (kebab-case) -> o caractere do code point na fonte.
    public static readonly IReadOnlyDictionary<string, string> Glifos = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["folder-open"] = "\uE256",
        ["floppy-disk"] = "\uE248",
        ["arrow-counter-clockwise"] = "\uE038",
        ["arrow-clockwise"] = "\uE036",
        ["printer"] = "\uE3DC",
        ["export"] = "\uEAF0",
        ["grid-nine"] = "\uEC8C",
        ["arrows-merge"] = "\uED3E",
        ["scissors"] = "\uEAE0",
        ["stack"] = "\uE466",
        ["magnifying-glass"] = "\uE30C",
        ["clock-counter-clockwise"] = "\uE1A0",
        ["info"] = "\uE2CE",
        ["file-text"] = "\uE23A",
        ["x"] = "\uE4F6",
        ["plus"] = "\uE3D4",
        ["minus"] = "\uE32A",
        ["square"] = "\uE45E",
        ["check"] = "\uE182",
        ["check-circle"] = "\uE184",
        ["shield-check"] = "\uE40C",
        ["trash"] = "\uE4A6",
        ["caret-left"] = "\uE138",
        ["caret-right"] = "\uE13A",
        ["caret-up"] = "\uE13C",
        ["caret-down"] = "\uE136",
        ["eye-slash"] = "\uE224",
        ["seal"] = "\uE604",
        ["dots-six-vertical"] = "\uEAE2",
        ["arrow-up"] = "\uE08E",
        ["arrow-down"] = "\uE03E",
        ["image"] = "\uE2CA",
        ["stamp"] = "\uEA48",
        ["gear-six"] = "\uE272",
        ["arrows-horizontal"] = "\uEB06",
        ["corners-out"] = "\uE1D0",
        ["file-arrow-up"] = "\uE61E",
        ["highlighter"] = "\uEC76",
        ["note"] = "\uE348",
        ["textbox"] = "\uEB0A",
        ["line-segment"] = "\uE6D2",
        ["rectangle"] = "\uE3F0",
        ["scribble-loop"] = "\uE662",
        ["text-t"] = "\uE48A",
        ["text-underline"] = "\uE5C4",
        ["text-strikethrough"] = "\uE5C2",
        ["list-bullets"] = "\uE2F2",
        ["squares-four"] = "\uE464",
        ["book-open"] = "\uE0E6",
        ["prohibit"] = "\uE3DE",
        ["arrow-up-right"] = "\uE092",
        ["pen-nib"] = "\uE3AC",
        ["seal-check"] = "\uE606",
        ["user"] = "\uE4C2",
        ["buildings"] = "\uE102",
        // Plano 23: alternancia de tema na barra superior (sol = claro, lua = escuro). Code points do
        // Phosphor 2.1 (a versao embarcada -- Assets/Fonts/Phosphor.ttf), validados contra o cmap da fonte.
        ["sun"] = "\uE472",
        ["moon"] = "\uE330",
        // Icone do OCR (reconhecer texto) na barra de comandos. Antes usava "text-t" (um "T"), igual a
        // ferramenta de caixa de texto -> confundia. "scan" (moldura de digitalizacao) e a metafora padrao
        // de OCR/escanear. Code point do Phosphor 2.1, validado contra o cmap de Phosphor{,-Bold,-Fill}.ttf.
        ["scan"] = "\uEBB6",
        // Digitalizar (Tarefa 4): dialogo de digitalizacao (camera, aviso, recorte, mover/girar pagina). Code points
        // do Phosphor 2.1 lidos de docs/redesign-ref/fonts/style-regular.css e validados no cmap das 3 fontes.
        ["camera"] = "\uE10E",
        ["warning"] = "\uE4E0",
        ["crop"] = "\uE1D4",
        ["arrow-left"] = "\uE058",
        ["arrow-right"] = "\uE06C",
        ["arrows-clockwise"] = "\uE094",
        // Refazer captura (revisao M9): camera com setas, distinta do Girar (arrow-clockwise) ao lado na faixa.
        // Code point do Phosphor 2.1 (style-regular/bold.css: \e7a4), validado no cmap das 3 fontes (glifo com contornos).
        ["camera-rotate"] = "\uE7A4",
        // Ir para a pagina: primeira/ultima pagina (|< e >|) ao lado do campo de pagina na barra superior. Code
        // points do Phosphor 2.1 (style-regular.css: \e132 / \e130), validados no cmap das fontes pelo teste.
        ["caret-line-left"] = "\uE132",
        ["caret-line-right"] = "\uE130",
        // Caixa de texto (v2.23): alinhar a esquerda/centralizar/alinhar a direita no dialogo. Code points do
        // Phosphor 2.1 (style-regular.css: \e484 / \e480 / \e486), validados no cmap das fontes pelo teste.
        ["text-align-left"] = "\uE484",
        ["text-align-center"] = "\uE480",
        ["text-align-right"] = "\uE486",
        // PDF com senha (v2.24): cadeado do dialogo. Phosphor 2.1 (style-regular.css: \e2fa).
        ["lock"] = "\uE2FA",
    };

    /// Glifo do icone nome. Lanca KeyNotFoundException (com o nome) se o icone nao esta no mapa - falha
    /// ALTA/cedo (um nome digitado errado no XAML vira erro claro, nao um quadrado tofu silencioso em
    /// runtime). Nomes novos: adicione aqui a partir dos codepoints-*.txt.
    public static string Glyph(string nome) =>
        Glifos.TryGetValue(nome, out var g)
            ? g
            : throw new KeyNotFoundException($"Icone Phosphor '{nome}' nao esta no mapa (Icons/Ph.cs). Adicione-o a partir de docs/redesign-ref/fonts/codepoints-*.txt.");
}
