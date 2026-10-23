namespace mPdf.App.Services;

/// Parser PURO (sem WPF, sem IPdfEditor) da string de intervalos digitada no diálogo de Dividir (Task 4,
/// Plano 3b) — ex.: `"1-5, 8, 10-12"`. Convenção de índice: a STRING é 1-based (o que o usuário vê na
/// UI, mesma numeração de `PageCountLabel`/`OrganizerPageViewModel.PageNumber`); o resultado é 0-based
/// INCLUSIVO nos dois extremos, pronto pra alimentar direto `IPdfEditor.SplitByRanges` (mesma convenção
/// de `(from, to)` do motor — ver doc XML lá). Testável sem WPF/PDF real de propósito: toda a lógica de
/// validação vive aqui, não espalhada pelo VM.
public static class PageRangeParser
{
    /// OVERLAPS PERMITIDOS (decisão de design, Task 4): nada no contrato de `SplitByRanges` proíbe a
    /// mesma página aparecer em 2 saídas diferentes, e o caso de uso é legítimo (ex.: repetir a capa em
    /// duas partes) — este parser não detecta nem bloqueia sobreposição entre tokens.
    ///
    /// INTERVALO INVERTIDO ("10-5") É ERRO (não normalizado silenciosamente pra "5-10"): reordenar sem
    /// avisar arriscaria mascarar um erro de digitação real do usuário — mesmo espírito de
    /// `SplitByRanges` já exigir `to &gt;= from` no motor (ver `Contract.cs`), só que aqui a mensagem
    /// nomeia o TOKEN pt-BR antes de qualquer chamada ao motor.
    public static IReadOnlyList<(int from, int to)> Parse(string input, int pageCount)
    {
        if (pageCount <= 0)
            throw new ArgumentException("O documento não tem páginas.", nameof(pageCount));
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Informe ao menos um intervalo de páginas.", nameof(input));

        var result = new List<(int from, int to)>();
        foreach (var rawToken in NormalizarTracos(input).Split(','))
        {
            var token = rawToken.Trim();
            // Vírgula duplicada/sobrando ("1-5,,8" ou um "," no fim) produz um token vazio — tolerado
            // como ruído inofensivo, não um erro (mesmo espírito de tolerar espaços em volta dos números).
            if (token.Length == 0) continue;
            result.Add(ParseToken(token, pageCount));
        }

        if (result.Count == 0)
            throw new ArgumentException("Informe ao menos um intervalo de páginas.", nameof(input));

        return result;
    }

    private static (int from, int to) ParseToken(string token, int pageCount)
    {
        int from1, to1;
        int dashIdx = token.IndexOf('-');
        // dashIdx > 0 (não no início) e não o último caractere: um '-' de verdade separando "N-M", não
        // um número negativo nem um token terminado em '-' sem continuação (ambos caem no ramo de baixo
        // e falham no TryParse de um único inteiro, virando "Intervalo inválido").
        if (dashIdx > 0 && dashIdx < token.Length - 1)
        {
            var left = token[..dashIdx].Trim();
            var right = token[(dashIdx + 1)..].Trim();
            if (!int.TryParse(left, out from1) || !int.TryParse(right, out to1))
                throw new ArgumentException($"Intervalo inválido: '{token}'.", nameof(token));
        }
        else
        {
            if (!int.TryParse(token, out from1))
                throw new ArgumentException($"Intervalo inválido: '{token}'.", nameof(token));
            to1 = from1;
        }

        if (to1 < from1)
            throw new ArgumentException(
                $"Intervalo inválido (início maior que o fim): '{token}'.", nameof(token));

        if (from1 < 1 || to1 > pageCount)
            throw new ArgumentException(
                $"Intervalo fora dos limites do documento (1-{pageCount}): '{token}'.", nameof(token));

        return (from1 - 1, to1 - 1); // 1-based (UI) -> 0-based (motor)
    }

    /// Traços que aparecem no lugar do hífen ao colar "5-8" de outro programa viram '-' antes de qualquer
    /// análise (Dividir e Imprimir): hífen Unicode (U+2010), hífen inseparável do Word (U+2011), travessão
    /// (U+2013), travessão longo (U+2014) e sinal de menos do Excel/PDFs (U+2212).
    private static string NormalizarTracos(string s) => s
        .Replace('\u2010', '-').Replace('\u2011', '-').Replace('\u2013', '-').Replace('\u2014', '-').Replace('\u2212', '-');

    private const string MsgFormato = "Use números e intervalos, como 1, 3, 5-8.";
    private const string MsgVazio = "Digite as páginas, como 1, 3, 5-8.";

    private static readonly System.Text.RegularExpressions.Regex TokenLista =
        new(@"^([0-9]+)\s*(?:-\s*([0-9]+))?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// feat/impressao-paginas: lista de páginas da IMPRESSÃO ("1, 3, 5-8") -> índices 0-based NA ORDEM
    /// DIGITADA, sem repetição. Semântica diferente de `Parse` (Dividir) DE PROPÓSITO, por isso um
    /// método à parte em vez de um parâmetro:
    /// - ORDEM DIGITADA VALE (decisão registrada): "7, 2-4" imprime 7,2,3,4 — a prévia mostra a mesma
    ///   ordem. Quem quer a ordem natural digita em ordem; quem quer outra ordem consegue.
    /// - INVERTIDO É ORDEM INVERSA: "8-5" imprime 8,7,6,5 (consequência direta da regra acima; no
    ///   Dividir continua erro porque lá um intervalo vira UM arquivo e a inversão seria um typo).
    /// - DUPLICADAS SAEM, a 1ª ocorrência fica no lugar ("1-3, 2" = 1,2,3): imprimir a mesma página duas
    ///   vezes por engano é o erro comum; cópias existem pra quem quer repetição.
    /// - Separadores ',' e ';', espaços opcionais, '-' / '–' / '—'. Erro = `ArgumentException` com a
    ///   mensagem pt-BR pronta pra UI (a página que não existe, ou o formato esperado).
    public static IReadOnlyList<int> ParseLista(string? input, int pageCount)
    {
        if (pageCount <= 0)
            throw new ArgumentException("O documento não tem páginas.", nameof(pageCount));

        var tokens = NormalizarTracos(input ?? "").Split(',', ';')
            .Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        if (tokens.Count == 0) throw new ArgumentException(MsgVazio);

        var vistos = new HashSet<int>();
        var result = new List<int>();
        foreach (var token in tokens)
        {
            var m = TokenLista.Match(token);
            if (!m.Success) throw new ArgumentException(MsgFormato);
            int a = Pagina(m.Groups[1].Value, pageCount);
            int b = m.Groups[2].Success ? Pagina(m.Groups[2].Value, pageCount) : a;
            int passo = b >= a ? 1 : -1;
            for (int p = a; ; p += passo)
            {
                if (vistos.Add(p - 1)) result.Add(p - 1);
                if (p == b) break;
            }
        }
        return result;
    }

    // Número 1-based digitado -> validado contra o documento (a mensagem nomeia a página que falta).
    private static int Pagina(string digitos, int pageCount)
    {
        // Valor acima de long.MaxValue (19 dígitos significativos; zeros à esquerda não contam) não cabe:
        // com certeza não existe — mostra o que foi digitado.
        bool cabe = long.TryParse(digitos, out long v);
        string mostrado = cabe ? v.ToString() : digitos;
        if (cabe && v == 0)
            throw new ArgumentException("A página 0 não existe — a numeração começa em 1.");
        if (!cabe || v > pageCount)
            throw new ArgumentException(
                $"A página {mostrado} não existe — o documento tem {pageCount} {(pageCount == 1 ? "página" : "páginas")}.");
        return (int)v;
    }
}
