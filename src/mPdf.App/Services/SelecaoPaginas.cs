namespace mPdf.App.Services;

/// Bloco "Páginas" da Impressão avançada: Todas / Página atual / Personalizado.
public enum ModoPaginas { Todas, Atual, Personalizado }

/// Filtro aplicado DEPOIS da seleção, pelo NÚMERO REAL da página (como o Adobe): "Ímpares" sobre a
/// seleção 2-6 dá 3 e 5 — não a 1ª/3ª/5ª página da seleção.
public enum Paridade { Ambas, Impares, Pares }

/// Resultado da seleção: índices 0-based na ordem de impressão, ou a mensagem pt-BR do que está errado
/// (aí `Paginas` vem vazia e o diálogo desabilita Imprimir/Salvar PDF).
public sealed record ResultadoSelecao(IReadOnlyList<int> Paginas, string? Erro)
{
    public bool Valido => Erro is null;
}

/// feat/impressao-paginas: lógica PURA da seleção de páginas da impressão (sem WPF) — o diálogo só lê
/// os controles e chama estas funções; os testes cobrem tudo sem janela.
public static class SelecaoPaginas
{
    public static ResultadoSelecao Resolver(ModoPaginas modo, string? texto, Paridade paridade, int totalPaginas, int paginaAtual)
    {
        if (totalPaginas <= 0) return new([], "O documento não tem páginas.");

        IReadOnlyList<int> paginas;
        switch (modo)
        {
            case ModoPaginas.Atual:
                paginas = [Math.Clamp(paginaAtual, 0, totalPaginas - 1)];
                break;
            case ModoPaginas.Personalizado:
                try { paginas = PageRangeParser.ParseLista(texto, totalPaginas); }
                catch (ArgumentException ex) { return new([], ex.Message); }
                break;
            default:
                paginas = Enumerable.Range(0, totalPaginas).ToArray();
                break;
        }

        if (paridade != Paridade.Ambas)
        {
            // índice 0-based i é a página i+1: ímpar quando i é PAR.
            bool querImpar = paridade == Paridade.Impares;
            paginas = paginas.Where(i => (i % 2 == 0) == querImpar).ToArray();
            if (paginas.Count == 0)
                return new([], querImpar ? "Nenhuma página ímpar na seleção." : "Nenhuma página par na seleção.");
        }
        return new(paginas, null);
    }

    /// Índices 0-based -> texto 1-based em intervalos ("2-4, 7"), ordenado e sem repetição — é o que o
    /// Personalizado recebe ao abrir com páginas selecionadas no organizador.
    public static string Comprimir(IEnumerable<int> paginas)
    {
        var ord = paginas.Distinct().Order().ToList();
        var partes = new List<string>();
        for (int i = 0; i < ord.Count;)
        {
            int j = i;
            while (j + 1 < ord.Count && ord[j + 1] == ord[j] + 1) j++;
            partes.Add(j > i ? $"{ord[i] + 1}-{ord[j] + 1}" : $"{ord[i] + 1}");
            i = j + 1;
        }
        return string.Join(", ", partes);
    }

    /// Texto do Personalizado a partir da seleção do organizador, ou `null` (fica "Todas").
    /// DECISÃO: UMA página selecionada NÃO pré-preenche — no organizador um clique simples já deixa uma
    /// página selecionada (é o "foco" de quem só olhou), então tratá-la como "imprima só esta" surpreenderia
    /// quem abriu Imprimir querendo o documento. Essa página vira a "Página atual" do diálogo
    /// (`PrintService.ContextoDe`), a um clique de distância.
    public static string? TextoDaSelecao(IReadOnlyList<int>? selecionadas) =>
        selecionadas is { Count: >= 2 } && selecionadas.Distinct().Count() >= 2 ? Comprimir(selecionadas) : null;

    /// Linha de resumo sob o bloco Páginas: "6 páginas", "6 páginas → 3 folhas" (várias por folha).
    /// LIVRETO (revisão M-1): `folhas` do paginador são LADOS impressos; o papel é metade disso (frente e
    /// verso) — "8 páginas → 2 folhas de papel (4 lados)". Com cópias, a conta é POR CÓPIA ("… por cópia ·
    /// 2 cópias") — não multiplica: agrupar, frente e verso e o próprio driver mudam o total físico.
    public static string Resumo(int paginas, int folhas, bool variasPorFolha, int copias, bool livreto = false)
    {
        if (paginas <= 0) return "Nenhuma página";
        string s = Plural(paginas, "página", "páginas");
        if (livreto)
            s += " → " + Plural((folhas + 1) / 2, "folha de papel", "folhas de papel") + $" ({Plural(folhas, "lado", "lados")})";
        else if (variasPorFolha) s += " → " + Plural(folhas, "folha", "folhas");
        if (copias > 1) s += $" por cópia · {copias} cópias";
        return s;
    }

    private static string Plural(int n, string um, string varios) => $"{n} {(n == 1 ? um : varios)}";
}
