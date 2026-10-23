using System.Linq;
using mPdf.App.Services;
using Xunit;

namespace mPdf.App.Tests;

// feat/impressao-paginas: seleção de páginas da Impressão avançada — parser da lista ("1, 3, 5-8"),
// mensagens pt-BR, Página atual, Ímpares/Pares, pré-preenchimento pela seleção do organizador e o resumo.
// Tudo PURO (sem WPF): a UI só lê os controles e chama estas funções.
public class SelecaoPaginasTests
{
    private static string Uma(IReadOnlyList<int> zeroBased) => string.Join(",", zeroBased.Select(i => i + 1)); // 1-based p/ ler fácil

    // ---- parser da lista ----
    [Theory]
    [InlineData("1, 3, 5-8", 10, "1,3,5,6,7,8")]
    [InlineData("1,3,5-8", 10, "1,3,5,6,7,8")]          // espaços opcionais
    [InlineData(" 1 ,3 , 5 - 8 ", 10, "1,3,5,6,7,8")]
    [InlineData("5–8", 10, "5,6,7,8")]                  // travessão (en dash) aceito
    [InlineData("5—8", 10, "5,6,7,8")]                  // em dash também
    [InlineData("5−8", 10, "5,6,7,8")]             // sinal de menos (Excel, PDFs)
    [InlineData("5‐8", 10, "5,6,7,8")]             // hífen Unicode
    [InlineData("5‑8", 10, "5,6,7,8")]             // hífen inseparável (Word)
    [InlineData("8-5", 10, "8,7,6,5")]                  // invertido = ordem inversa (decisão: a ordem digitada vale)
    [InlineData("7, 2-4", 10, "7,2,3,4")]               // ordem digitada preservada (não reordena)
    [InlineData("1-3, 2, 3-5", 10, "1,2,3,4,5")]        // duplicadas removidas, 1ª ocorrência fica
    [InlineData("1;3", 10, "1,3")]                      // ';' como separador
    [InlineData("1,,3,", 10, "1,3")]                    // vírgula sobrando é ruído
    [InlineData("10", 10, "10")]                        // limite exato
    public void ParseLista_Validas(string texto, int total, string esperado)
        => Assert.Equal(esperado, Uma(PageRangeParser.ParseLista(texto, total)));

    [Theory]
    [InlineData("12", 10, "A página 12 não existe — o documento tem 10 páginas.")]
    [InlineData("5-12", 10, "A página 12 não existe — o documento tem 10 páginas.")]
    [InlineData("3", 1, "A página 3 não existe — o documento tem 1 página.")]
    [InlineData("0", 10, "A página 0 não existe — a numeração começa em 1.")]
    [InlineData("0-3", 10, "A página 0 não existe — a numeração começa em 1.")]
    [InlineData("abc", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("1 3", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("5-", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("-5", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("1--5", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("1-2-3", 10, "Use números e intervalos, como 1, 3, 5-8.")]
    [InlineData("", 10, "Digite as páginas, como 1, 3, 5-8.")]
    [InlineData("  ", 10, "Digite as páginas, como 1, 3, 5-8.")]
    [InlineData(",,", 10, "Digite as páginas, como 1, 3, 5-8.")]
    public void ParseLista_Invalidas_MensagemPtBr(string texto, int total, string mensagem)
    {
        var ex = Assert.Throws<ArgumentException>(() => PageRangeParser.ParseLista(texto, total));
        Assert.Equal(mensagem, ex.Message);
    }

    [Fact] // número gigante não estoura int: vira "não existe", não "use números"
    public void ParseLista_NumeroEnorme_NaoExiste()
    {
        var ex = Assert.Throws<ArgumentException>(() => PageRangeParser.ParseLista("99999999999", 10));
        Assert.StartsWith("A página 99999999999 não existe", ex.Message);
    }

    [Fact] // o Dividir (Parse) ganha o travessão de graça — mesmo tokenizador
    public void Parse_Dividir_AceitaTravessao()
    {
        var r = PageRangeParser.Parse("1–3", 10);
        Assert.Equal((0, 2), r.Single());
    }

    // ---- Resolver: modo + paridade ----
    [Fact]
    public void Todas_DevolveTodasEmOrdem()
    {
        var r = SelecaoPaginas.Resolver(ModoPaginas.Todas, "lixo ignorado", Paridade.Ambas, 5, 0);
        Assert.True(r.Valido);
        Assert.Equal("1,2,3,4,5", Uma(r.Paginas));
    }

    [Theory]
    [InlineData(0, "1")]
    [InlineData(6, "7")]
    [InlineData(99, "10")]  // fora do documento: prende na última
    [InlineData(-3, "1")]
    public void PaginaAtual_DevolveSoElaFixada(int atual0, string esperado)
    {
        var r = SelecaoPaginas.Resolver(ModoPaginas.Atual, null, Paridade.Ambas, 10, atual0);
        Assert.True(r.Valido);
        Assert.Equal(esperado, Uma(r.Paginas));
    }

    [Fact]
    public void Personalizado_UsaOTexto()
    {
        var r = SelecaoPaginas.Resolver(ModoPaginas.Personalizado, "2-4, 9", Paridade.Ambas, 10, 0);
        Assert.True(r.Valido);
        Assert.Equal("2,3,4,9", Uma(r.Paginas));
    }

    [Fact]
    public void Personalizado_Invalido_DevolveErroESemPaginas()
    {
        var r = SelecaoPaginas.Resolver(ModoPaginas.Personalizado, "12", Paridade.Ambas, 10, 0);
        Assert.False(r.Valido);
        Assert.Empty(r.Paginas);
        Assert.Equal("A página 12 não existe — o documento tem 10 páginas.", r.Erro);
    }

    [Theory] // paridade pelo NÚMERO REAL da página (como o Adobe), aplicada DEPOIS da seleção
    [InlineData(ModoPaginas.Todas, "", Paridade.Impares, "1,3,5,7,9")]
    [InlineData(ModoPaginas.Todas, "", Paridade.Pares, "2,4,6,8,10")]
    [InlineData(ModoPaginas.Personalizado, "2-6", Paridade.Impares, "3,5")]          // 3 e 5, não a 1ª/3ª/5ª da seleção
    [InlineData(ModoPaginas.Personalizado, "2-6", Paridade.Pares, "2,4,6")]
    [InlineData(ModoPaginas.Personalizado, "9, 4, 7, 2", Paridade.Pares, "4,2")]     // ordem digitada mantida
    [InlineData(ModoPaginas.Personalizado, "9, 4, 7, 2", Paridade.Ambas, "9,4,7,2")]
    public void Paridade_PeloNumeroReal(ModoPaginas modo, string texto, Paridade par, string esperado)
    {
        var r = SelecaoPaginas.Resolver(modo, texto, par, 10, 0);
        Assert.True(r.Valido);
        Assert.Equal(esperado, Uma(r.Paginas));
    }

    [Fact]
    public void Paridade_QueEsvazia_EhErro()
    {
        var r = SelecaoPaginas.Resolver(ModoPaginas.Atual, null, Paridade.Pares, 10, 2); // página 3, só pares
        Assert.False(r.Valido);
        Assert.Equal("Nenhuma página par na seleção.", r.Erro);
        var r2 = SelecaoPaginas.Resolver(ModoPaginas.Personalizado, "2, 4", Paridade.Impares, 10, 0);
        Assert.Equal("Nenhuma página ímpar na seleção.", r2.Erro);
    }

    // ---- pré-preenchimento pela seleção do organizador ----
    [Theory]
    [InlineData(new[] { 1, 2, 3, 6 }, "2-4, 7")]
    [InlineData(new[] { 0, 1 }, "1-2")]
    [InlineData(new[] { 0, 2, 4 }, "1, 3, 5")]
    [InlineData(new[] { 6, 1, 3, 2 }, "2-4, 7")]       // chega fora de ordem: ordena
    [InlineData(new[] { 1, 1, 2 }, "2-3")]             // duplicada some
    public void Comprimir_EmIntervalos(int[] zeroBased, string esperado)
        => Assert.Equal(esperado, SelecaoPaginas.Comprimir(zeroBased));

    [Fact]
    public void PreencherDaSelecao_DuasOuMais_DevolveTexto_UmaOuNenhuma_Null()
    {
        Assert.Equal("2-4, 7", SelecaoPaginas.TextoDaSelecao([1, 2, 3, 6]));
        Assert.Null(SelecaoPaginas.TextoDaSelecao([5]));   // decisão: 1 página selecionada NÃO pré-preenche
        Assert.Null(SelecaoPaginas.TextoDaSelecao([]));
        Assert.Null(SelecaoPaginas.TextoDaSelecao(null));
    }

    [Fact] // o texto comprimido volta a dar exatamente a seleção (ida e volta pelo parser)
    public void Comprimir_IdaEVolta()
    {
        int[] sel = [0, 1, 2, 5, 7, 8, 9, 14];
        Assert.Equal(sel, PageRangeParser.ParseLista(SelecaoPaginas.Comprimir(sel), 15));
    }

    // ---- resumo ----
    [Theory]
    [InlineData(6, 6, false, 1, "6 páginas")]
    [InlineData(1, 1, false, 1, "1 página")]
    [InlineData(6, 3, true, 1, "6 páginas → 3 folhas")]
    [InlineData(5, 1, true, 1, "5 páginas → 1 folha")]
    [InlineData(6, 6, false, 2, "6 páginas por cópia · 2 cópias")]
    [InlineData(6, 3, true, 3, "6 páginas → 3 folhas por cópia · 3 cópias")]
    [InlineData(0, 0, false, 1, "Nenhuma página")]
    public void Resumo_Texto(int paginas, int folhas, bool variasPorFolha, int copias, string esperado)
        => Assert.Equal(esperado, SelecaoPaginas.Resumo(paginas, folhas, variasPorFolha, copias));

    // Revisão M-1: no livreto, "folhas" do paginador são LADOS (frente e verso de cada folha de papel).
    [Theory]
    [InlineData(8, 4, 1, "8 páginas → 2 folhas de papel (4 lados)")]
    [InlineData(3, 2, 1, "3 páginas → 1 folha de papel (2 lados)")]
    [InlineData(5, 4, 1, "5 páginas → 2 folhas de papel (4 lados)")]
    [InlineData(8, 4, 2, "8 páginas → 2 folhas de papel (4 lados) por cópia · 2 cópias")]
    public void Resumo_Livreto_FolhasDePapelELados(int paginas, int lados, int copias, string esperado)
        => Assert.Equal(esperado, SelecaoPaginas.Resumo(paginas, lados, variasPorFolha: true, copias, livreto: true));
}
