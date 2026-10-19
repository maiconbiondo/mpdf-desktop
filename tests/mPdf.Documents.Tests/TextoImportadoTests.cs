using System.Text;
using mPdf.Documents;

namespace mPdf.Documents.Tests;

/// Abrir imagens e textos, Task 3 (2026-10-17): decodificação de TXT/CSV (BOM -> UTF-8 estrito -> windows-1252) e
/// leitura de CSV (separador detectado, aspas RFC 4180, `sep=`, linhas irregulares) — helper NEUTRO (sem iText) que
/// o App usa antes de entregar texto/linhas ao motor. Fixtures sintéticas.
public class DecodificacaoDeTextoTests
{
    private static readonly Encoding Win1252 = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    private const string Amostra = "ação é Ç — “aspas” €";

    private static byte[] ComBom(Encoding e, string s) => e.GetPreamble().Concat(e.GetBytes(s)).ToArray();

    [Fact]
    public void Utf8ComBom_RemoveBom()
    {
        var bytes = ComBom(new UTF8Encoding(true), Amostra);
        Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(bytes));
        Assert.Equal(Encoding.UTF8.WebName, DecodificacaoDeTexto.DetectarCodificacao(bytes, out int bom).WebName);
        Assert.Equal(3, bom);
    }

    [Fact]
    public void Utf16LeComBom() => Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(ComBom(new UnicodeEncoding(false, true), Amostra)));

    [Fact]
    public void Utf16BeComBom() => Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(ComBom(new UnicodeEncoding(true, true), Amostra)));

    [Fact] // a BOM do UTF-32 LE começa com a do UTF-16 LE (FF FE) — tem que ser testada ANTES
    public void Utf32LeComBom() => Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(ComBom(new UTF32Encoding(false, true), Amostra)));

    [Fact]
    public void Utf32BeComBom() => Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(ComBom(new UTF32Encoding(true, true), Amostra)));

    [Fact]
    public void Utf8SemBom_Valido() => Assert.Equal(Amostra, DecodificacaoDeTexto.Decodificar(Encoding.UTF8.GetBytes(Amostra)));

    [Fact] // "ação" em 1252 é UTF-8 INVÁLIDO (E7 E3 isolados) -> cai para windows-1252
    public void Utf8Invalido_CaiParaWindows1252()
    {
        var bytes = Win1252.GetBytes("ação é Ç €");
        Assert.Equal("ação é Ç €", DecodificacaoDeTexto.Decodificar(bytes));
        Assert.Equal(1252, DecodificacaoDeTexto.DetectarCodificacao(bytes, out _).CodePage);
    }

    [Fact] // € é 0x80 no 1252 (no Latin-1 seria um controle C1) — prova que é 1252 de verdade
    public void Windows1252_EuroE_AspasCurvas() =>
        Assert.Equal("€ “x” – ok", DecodificacaoDeTexto.Decodificar(new byte[] { 0x80, 0x20, 0x93, 0x78, 0x94, 0x20, 0x96, 0x20, 0x6F, 0x6B }));

    [Fact]
    public void AsciiPuro_EhUtf8() => Assert.Equal("abc", DecodificacaoDeTexto.Decodificar("abc"u8.ToArray()));

    [Fact]
    public void Vazio_TextoVazio() => Assert.Equal("", DecodificacaoDeTexto.Decodificar([]));

    [Fact]
    public void SoBom_TextoVazio() => Assert.Equal("", DecodificacaoDeTexto.Decodificar(new byte[] { 0xEF, 0xBB, 0xBF }));

    [Theory]
    [InlineData("a\r\nb\r\nc", "a\nb\nc")]
    [InlineData("a\rb\rc", "a\nb\nc")]
    [InlineData("a\r\n\r\nb\n\rc", "a\n\nb\n\nc")]
    [InlineData("fim\r", "fim\n")]
    public void QuebrasDeLinha_Normalizadas(string entrada, string esperado) =>
        Assert.Equal(esperado, DecodificacaoDeTexto.Decodificar(Encoding.UTF8.GetBytes(entrada)));

    [Fact]
    public void NaoRegistraProvedorGlobal()
    {
        DecodificacaoDeTexto.Decodificar(Win1252.GetBytes("ação"));
        // Sem RegisterProvider o .NET não conhece 1252 por nome (só o provedor consultado direto conhece).
        Assert.Throws<NotSupportedException>(() => Encoding.GetEncoding(1252));
    }

    [Fact]
    public void AcimaDoTeto_Recusa()
    {
        var ex = Assert.Throws<ArquivoDeTextoException>(() => DecodificacaoDeTexto.Decodificar(new byte[DecodificacaoDeTexto.MaxBytes + 1]));
        Assert.Contains("grande demais", ex.Message);
        Assert.Contains("50 MB", ex.Message);
    }

    [Fact]
    public void LerArquivo_AcimaDoTeto_RecusaSemLer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mpdf-txt-{Guid.NewGuid():N}.txt");
        try
        {
            using (var fs = File.Create(path)) fs.SetLength(DecodificacaoDeTexto.MaxBytes + 1); // esparso: nada é escrito
            var ex = Assert.Throws<ArquivoDeTextoException>(() => DecodificacaoDeTexto.LerArquivo(path));
            Assert.Contains("grande demais", ex.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LerArquivo_RoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mpdf-txt-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllBytes(path, Win1252.GetBytes("ação\r\n€"));
            Assert.Equal("ação\n€", DecodificacaoDeTexto.LerArquivo(path));
        }
        finally { File.Delete(path); }
    }
}

public class LeitorCsvTests
{
    private static IReadOnlyList<IReadOnlyList<string>> Ler(string s) => LeitorCsv.Ler(s);

    private static void Igual(string[][] esperado, IReadOnlyList<IReadOnlyList<string>> real)
    {
        Assert.Equal(esperado.Length, real.Count);
        for (int i = 0; i < esperado.Length; i++) Assert.Equal(esperado[i], real[i]);
    }

    [Fact]
    public void PontoEVirgula_ExcelBrasileiro() =>
        Igual([["nome", "valor"], ["João", "1,50"], ["Ana", "2.345,67"]], Ler("nome;valor\nJoão;1,50\nAna;2.345,67\n"));

    [Fact]
    public void Virgula() => Igual([["a", "b", "c"], ["1", "2", "3"]], Ler("a,b,c\n1,2,3"));

    [Fact]
    public void Tab() => Igual([["a", "b"], ["1,5", "x;y"]], Ler("a\tb\n1,5\tx;y"));

    [Fact] // empate de consistência (as duas dão 2 colunas em todas as linhas) -> ';' (Excel pt-BR)
    public void Empate_EscolhePontoEVirgula()
    {
        Assert.Equal(';', LeitorCsv.DetectarSeparador("1,5;2,5\n3,5;4,5"));
        Igual([["1,5", "2,5"], ["3,5", "4,5"]], Ler("1,5;2,5\n3,5;4,5"));
    }

    [Fact] // coluna única com decimais: a vírgula "daria" 2 colunas nos dados, mas o cabeçalho tem 1 -> não é separador
    public void ColunaUnicaComDecimais_NaoQuebraNaVirgula() =>
        Igual([["valor"], ["1,5"], ["2,5"]], Ler("valor\n1,5\n2,5"));

    [Fact] // separador dentro de aspas não conta na detecção
    public void Deteccao_IgnoraAspas() =>
        Assert.Equal(',', LeitorCsv.DetectarSeparador("a,b\n\"x;y;z\",2\n\"p;q\",3"));

    [Fact]
    public void Aspas_ComSeparadorEAspasEscapadas() =>
        Igual([["a", "b"], ["x;y", "diz \"oi\""]], Ler("a;b\n\"x;y\";\"diz \"\"oi\"\"\""));

    [Fact]
    public void Aspas_QuebraDeLinhaDentro() =>
        Igual([["a", "b"], ["linha 1\nlinha 2", "z"]], Ler("a;b\n\"linha 1\nlinha 2\";z"));

    [Fact]
    public void Aspas_QuebraDeLinhaDentro_ComCrLf() =>
        Igual([["a", "b"], ["l1\nl2", "z"]], Ler("a;b\r\n\"l1\r\nl2\";z\r\n"));

    [Fact] // aspa no MEIO de campo sem aspas é literal (leniente, como o Excel)
    public void AspaNoMeio_Literal() => Igual([["a", "b"], ["5\" pol", "x"]], Ler("a;b\n5\" pol;x"));

    [Fact] // aspas não fechadas até o fim: o resto vira o campo (nunca exceção)
    public void AspasNaoFechadas_Leniente() => Igual([["a", "b"], ["1", "resto\nfim"]], Ler("a;b\n1;\"resto\nfim"));

    [Fact]
    public void LinhaVaziaNoFim_Ignorada() => Igual([["a", "b"], ["1", "2"]], Ler("a;b\n1;2\n\n\n"));

    [Fact]
    public void CamposVazios() => Igual([["a", "b", "c"], ["", "", ""], ["1", "", "3"]], Ler("a;b;c\n;;\n1;;3"));

    [Fact] // linhas irregulares completadas com "" até o nº de colunas da linha mais larga
    public void LinhasIrregulares_Completadas() =>
        Igual([["a", "b", "c"], ["1", "", ""], ["1", "2", "3"]], Ler("a;b;c\n1\n1;2;3"));

    [Fact]
    public void LinhaMaisLargaQueCabecalho_TodasCompletadas() =>
        Igual([["a", "b", ""], ["1", "2", "3"]], Ler("a;b\n1;2;3\n"));

    [Theory]
    [InlineData("sep=,\na;b,c\n1;2,3", ',')]
    [InlineData("sep=;\r\na,b;c\r\n1,2;3", ';')]
    [InlineData("\"sep=,\"\na;b,c\n1;2,3", ',')]
    [InlineData("sep=\t\na;b\tc\n1;2\t3", '\t')]
    public void SepNaPrimeiraLinha_Respeitado_ELinhaRemovida(string csv, char sep)
    {
        var linhas = Ler(csv);
        Assert.Equal(2, linhas.Count);
        Assert.Equal(sep == ';' ? ["a,b", "c"] : ["a;b", "c"], linhas[0]);
        Assert.Equal(sep, LeitorCsv.DetectarSeparador(csv));
    }

    [Fact]
    public void Vazio_SemLinhas() { Assert.Empty(Ler("")); Assert.Empty(Ler("\n\n")); }

    [Fact]
    public void SoCabecalho() => Igual([["a", "b"]], Ler("a;b"));

    [Fact]
    public void Acentos_Preservados() => Igual([["Descrição", "Município"], ["ação", "São Paulo"]], Ler("Descrição;Município\nação;São Paulo"));

    [Fact]
    public void Deteccao_UsaSoPrimeirasLinhas()
    {
        // 20 linhas ';' consistentes e depois lixo com vírgulas -> ';'
        var sb = new StringBuilder("a;b\n");
        for (int i = 0; i < 30; i++) sb.Append("1;2\n");
        for (int i = 0; i < 1000; i++) sb.Append("x,y,z,w\n");
        Assert.Equal(';', LeitorCsv.DetectarSeparador(sb.ToString()));
    }

    [Fact]
    public void LinhasDemais_Recusa()
    {
        var sb = new StringBuilder();
        for (int i = 0; i <= LeitorCsv.MaxLinhas; i++) sb.Append("1;2\n");
        var ex = Assert.Throws<ArquivoDeTextoException>(() => Ler(sb.ToString()));
        Assert.Contains("linhas", ex.Message);
        Assert.Contains(LeitorCsv.MaxLinhas.ToString("N0", new System.Globalization.CultureInfo("pt-BR")), ex.Message);
    }

    [Fact]
    public void LinhasNoLimite_Aceita()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < LeitorCsv.MaxLinhas; i++) sb.Append("1;2\n");
        Assert.Equal(LeitorCsv.MaxLinhas, Ler(sb.ToString()).Count);
    }

    [Fact]
    public void ColunasDemais_Recusa()
    {
        var linha = string.Join(";", Enumerable.Range(0, LeitorCsv.MaxColunas + 1));
        var ex = Assert.Throws<ArquivoDeTextoException>(() => Ler("a;b\n" + linha));
        Assert.Contains("colunas", ex.Message);
        Assert.Contains(LeitorCsv.MaxColunas.ToString(), ex.Message);
    }

    [Fact]
    public void ColunasNoLimite_Aceita() =>
        Assert.Equal(LeitorCsv.MaxColunas, Ler(string.Join(";", Enumerable.Range(0, LeitorCsv.MaxColunas)))[0].Count);

    [Fact]
    public void CelulaGrandeDemais_Recusa()
    {
        var ex = Assert.Throws<ArquivoDeTextoException>(() => Ler("a;b\n" + new string('x', LeitorCsv.MaxCaracteresPorCelula + 1) + ";1"));
        Assert.Contains("célula", ex.Message);
    }

    [Fact]
    public void CelulaGrandeDemaisEntreAspas_Recusa() =>
        Assert.Throws<ArquivoDeTextoException>(() => Ler("a;b\n\"" + new string('x', LeitorCsv.MaxCaracteresPorCelula + 1) + "\";1"));

    [Fact]
    public void CelulaNoLimite_Aceita() =>
        Assert.Equal(LeitorCsv.MaxCaracteresPorCelula, Ler("a;b\n" + new string('x', LeitorCsv.MaxCaracteresPorCelula) + ";1")[1][0].Length);

    // ---- revisão final I3: separador pela MODA do nº de colunas; título antes do cabeçalho -------------------------

    [Fact] // sonda da revisão: extrato de banco com título que tem vírgula; valores "1.234,56" não podem ser partidos
    public void ExtratoComTitulo_PontoEVirgula_ValoresIntactos()
    {
        const string csv = "Extrato, conta 1234-5\nData;Histórico;Valor\n01/02;PIX;1.234,56\n02/02;TED;-50,00\n03/02;Tarifa;12,90\n";
        Assert.Equal(';', LeitorCsv.DetectarSeparador(csv));
        var lido = LeitorCsv.LerComPreambulo(csv);
        Assert.Equal(["Extrato, conta 1234-5"], lido.Preambulo);
        Igual([["Data", "Histórico", "Valor"], ["01/02", "PIX", "1.234,56"], ["02/02", "TED", "-50,00"], ["03/02", "Tarifa", "12,90"]],
            lido.Linhas);
    }

    [Fact] // título + linha em branco + cabeçalho; uma linha sem decimal (a vírgula perderia uma linha) e duas colunas de valor
    public void ExtratoComTituloEBranco_DuasColunasDeValor()
    {
        const string csv = "Banco X, extrato de fevereiro\n\nData;Débito;Crédito\n01/02;1.234,56;0,00\n02/02;100;7,50\n";
        var lido = LeitorCsv.LerComPreambulo(csv);
        Assert.Equal(["Banco X, extrato de fevereiro"], lido.Preambulo); // a linha vazia não vira preâmbulo
        Igual([["Data", "Débito", "Crédito"], ["01/02", "1.234,56", "0,00"], ["02/02", "100", "7,50"]], lido.Linhas);
    }

    [Fact] // sonda: vírgula com título SEM separador -> antes caía no fallback ';' e virava coluna única
    public void Virgula_ComTituloSemSeparador()
    {
        const string csv = "Sales report\nname,amount\nA,1.5\nB,2.5\nC,3\n";
        Assert.Equal(',', LeitorCsv.DetectarSeparador(csv));
        var lido = LeitorCsv.LerComPreambulo(csv);
        Assert.Equal(["Sales report"], lido.Preambulo);
        Igual([["name", "amount"], ["A", "1.5"], ["B", "2.5"], ["C", "3"]], lido.Linhas);
    }

    [Fact] // sonda: coluna única de valores pt-BR cujo cabeçalho tem vírgula — a vírgula decimal não é separador
    public void ColunaUnicaDeDecimais_CabecalhoComVirgula_NaoParte()
    {
        const string csv = "Valor, em R$\n1,50\n2,75\n3,00\n";
        var lido = LeitorCsv.LerComPreambulo(csv);
        Assert.Empty(lido.Preambulo);
        Igual([["Valor, em R$"], ["1,50"], ["2,75"], ["3,00"]], lido.Linhas);
    }

    [Theory] // controles da sonda: continuam como eram
    [InlineData("a;b;c\n1;2;3\n4;5;6\n", ';', 3)]
    [InlineData("Relatório de vendas\na;b;c\n1;2;3\n", ';', 3)]
    [InlineData("a,b,c\n1,2,3\n4,5,6\n", ',', 3)]
    [InlineData("a\tb\n1\t2\n", '\t', 2)]
    [InlineData("Valor\n1,50\n2,75\n", ';', 1)]
    public void Controles(string csv, char sep, int colunas)
    {
        Assert.Equal(sep, LeitorCsv.DetectarSeparador(csv));
        Assert.All(Ler(csv), l => Assert.Equal(colunas, l.Count));
    }

    [Fact] // o cabeçalho é a 1ª linha com a largura da moda: várias linhas de título
    public void VariasLinhasDeTitulo()
    {
        var lido = LeitorCsv.LerComPreambulo("Empresa X\nRelatório: estoque\nCódigo;Item;Qtd\n1;Parafuso;10\n2;Porca;20\n");
        Assert.Equal(["Empresa X", "Relatório: estoque"], lido.Preambulo);
        Assert.Equal(["Código", "Item", "Qtd"], lido.Linhas[0]);
        Assert.Equal(3, lido.Linhas.Count);
    }

    [Fact] // sem título: preâmbulo vazio, nada muda
    public void SemTitulo_PreambuloVazio() => Assert.Empty(LeitorCsv.LerComPreambulo("a;b\n1;2\n").Preambulo);

    [Fact] // linhas de dados com ';' sobrando no fim não fazem do cabeçalho um "título"
    public void DadosComSeparadorNoFim_CabecalhoContinuaCabecalho()
    {
        var lido = LeitorCsv.LerComPreambulo("a;b\n1;2;\n3;4;\n5;6;\n");
        Assert.Empty(lido.Preambulo);
        Igual([["a", "b"], ["1", "2"], ["3", "4"], ["5", "6"]], lido.Linhas);
    }

    // ---- revisão M5: separador no fim e colunas vazias finais ----------------------------------------------------

    [Fact] // exportação de ERP: toda linha termina com ';' -> a coluna vazia final some (em todas as linhas)
    public void ColunasVaziasFinais_Descartadas() =>
        Igual([["a", "b"], ["1", "2"], ["3", ""]], Ler("a;b;\n1;2;\n3;;\n"));

    [Theory] // MaxColunas colunas + ';' final: com ou sem "\n" no fim, aceito (a coluna extra é vazia)
    [InlineData("\n")]
    [InlineData("")]
    public void NoLimite_ComSeparadorFinal_Aceito(string fim)
    {
        var linha = string.Join(";", Enumerable.Range(0, LeitorCsv.MaxColunas)) + ";";
        var l = Ler(linha + "\n" + linha + fim);
        Assert.All(l, r => Assert.Equal(LeitorCsv.MaxColunas, r.Count));
    }

    [Theory] // MaxColunas+1 colunas com conteúdo + ';' final: recusado pelo LEITOR nos dois casos (mesma mensagem)
    [InlineData("\n")]
    [InlineData("")]
    public void AcimaDoLimite_ComSeparadorFinal_RecusadoPeloLeitor(string fim)
    {
        var linha = string.Join(";", Enumerable.Range(0, LeitorCsv.MaxColunas + 1)) + ";";
        var ex = Assert.Throws<ArquivoDeTextoException>(() => Ler(linha + fim));
        Assert.Equal($"o CSV tem colunas demais para converter em PDF (o limite é {LeitorCsv.MaxColunas} colunas).", ex.Message);
    }

    [Fact] // milhões de ';' vazios no fim de uma linha não viram milhões de células
    public void MuitosSeparadoresVaziosNoFim_Aceito() =>
        Assert.Equal(["a", "b"], Ler("a;b" + new string(';', 1_000_000))[0]);

    [Fact] // revisão M6: o teto subiu para ~200 (acima de ~25 colunas o motor pagina por faixas de colunas)
    public void TetoDeColunas_200() => Assert.Equal(200, LeitorCsv.MaxColunas);
}

/// Revisão final M8: UTF-8 por MAIORIA — um byte 1252 perdido num arquivo UTF-8 não transforma todos os acentos em "Ã©".
public class DecodificacaoPorMaioriaTests
{
    private static readonly Encoding Win1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    [Fact]
    public void Utf8ComUmByteRuim_ContinuaUtf8_SoOByteViraSubstituto()
    {
        var bytes = Encoding.UTF8.GetBytes("ação, coração, informação, João, São Paulo: ")
            .Concat(new byte[] { 0xE9 }) // "é" do 1252 colado no meio
            .Concat(Encoding.UTF8.GetBytes(" fim, açúcar, maçã"))
            .ToArray();
        var texto = DecodificacaoDeTexto.Decodificar(bytes);
        Assert.Equal("ação, coração, informação, João, São Paulo: � fim, açúcar, maçã", texto);
    }

    [Fact] // 1252 de verdade (nenhuma sequência UTF-8 válida) continua 1252
    public void Windows1252_SemSequenciasValidas_Continua1252() =>
        Assert.Equal("ação é €", DecodificacaoDeTexto.Decodificar(Win1252.GetBytes("ação é €")));

    [Fact] // metade/metade: sem maioria clara -> 1252 (o comportamento antigo)
    public void SemMaioria_1252()
    {
        var bytes = Encoding.UTF8.GetBytes("é").Concat(Win1252.GetBytes(" ç")).ToArray();
        Assert.Equal(Win1252.GetString(bytes), DecodificacaoDeTexto.Decodificar(bytes));
    }
}
