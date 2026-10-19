using System.Diagnostics;
using System.Text;
using mPdf.Documents;

namespace mPdf.Documents.Tests;

/// Abrir textos, Task 4 (2026-10-17): saneamento do RTF ANTES do leitor do WPF — tira imagens/objetos/instruções de
/// campo (nada externo é buscado, imagem malformada não derruba o documento), marca as quebras de página que o WPF
/// descarta, lê o tamanho da página e recusa aninhamento absurdo. Fixtures sintéticas (strings).
public class SaneadorRtfTests
{
    private const string Cabecalho = @"{\rtf1\ansi\ansicpg1252\deff0\nouicompat\deflang1046{\fonttbl{\f0\fnil\fcharset0 Calibri;}}" + "\r\n" +
                                     @"{\*\generator Riched20 10.0.22621}\viewkind4\uc1 " + "\r\n";

    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);
    private static string S(byte[] b) => Encoding.Latin1.GetString(b);
    private static string Doc(string corpo) => Cabecalho + corpo + "}";

    [Theory]
    [InlineData(@"{\rtf1 a}", true)]
    [InlineData("  \r\n{\\rtf1 a}", true)]
    [InlineData("\uFEFF{\\rtf1 a}", true)] // BOM UTF-8 (como Latin-1: EF BB BF)
    [InlineData(@"{\RTF1 a}", false)]
    [InlineData("texto qualquer", false)]
    [InlineData("", false)]
    [InlineData(@"{\rt", false)]
    [InlineData(@"<html>{\rtf1}</html>", false)]
    public void PareceRtf(string conteudo, bool esperado)
    {
        var bytes = conteudo.StartsWith('\uFEFF') ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B(conteudo[1..])).ToArray() : B(conteudo);
        Assert.Equal(esperado, SaneadorRtf.PareceRtf(bytes));
    }

    [Fact]
    public void NaoRtf_Recusado()
    {
        var ex = Assert.Throws<ArquivoDeTextoException>(() => SaneadorRtf.Sanear(B("não sou RTF")));
        Assert.Equal("o arquivo não é um documento RTF válido.", ex.Message);
    }

    [Fact]
    public void TextoComum_PassaIntacto()
    {
        var rtf = Doc(@"\pard\sa200\b negrito\b0  \'e7\u227?o \{chave\} \\barra\par" + "\r\n");
        var s = SaneadorRtf.Sanear(B(rtf));
        Assert.Equal(rtf, S(s.Bytes));
        Assert.Equal(0, s.ElementosDescartados);
    }

    [Fact]
    public void Imagem_Removida_EContada()
    {
        var rtf = Doc(@"antes {\pict\pngblip\picw10\pich10 89504e470d0a1a0a{\*\blipuid 0123}} depois\par");
        var s = SaneadorRtf.Sanear(B(rtf));
        var saida = S(s.Bytes);
        Assert.DoesNotContain("pict", saida);
        Assert.DoesNotContain("89504e47", saida);
        Assert.Contains("antes {} depois", saida); // revisão M11: "{}" no lugar do grupo encerra um \ucN pendente
        Assert.Equal(1, s.ElementosDescartados);
    }

    [Fact] // Word grava a imagem 2x (shppict + nonshppict, a alternativa para leitores antigos): conta 1
    public void ImagemDoWord_ShppictENonshppict_ContaUma()
    {
        var rtf = Doc(@"x{\*\shppict{\pict\pngblip 89504e47}}{\nonshppict{\pict\wmetafile8 0100}}y\par");
        var s = SaneadorRtf.Sanear(B(rtf));
        Assert.Contains("x{}{}y", S(s.Bytes));
        Assert.Equal(1, s.ElementosDescartados);
    }

    [Fact]
    public void ObjetoOle_Removido_EContado()
    {
        var rtf = Doc(@"a{\object\objemb{\*\objclass Package}{\*\objdata 01050000}{\result{\pict\wmetafile8 01}}}b\par");
        var s = SaneadorRtf.Sanear(B(rtf));
        var saida = S(s.Bytes);
        Assert.DoesNotContain("objdata", saida);
        Assert.DoesNotContain("Package", saida);
        Assert.Contains("a{}b", saida);
        Assert.Equal(1, s.ElementosDescartados);
    }

    [Fact] // \binN: N bytes CRUS (podem conter chaves) — pulados sem interpretar
    public void Bin_DentroDaImagem_PuladoPelosBytes()
    {
        // 6 bytes crus "}}}}}}" e só então a "}" que fecha a imagem; sem honrar o \bin, a 1ª "}" crua fecharia a
        // imagem e as outras fechariam o documento.
        var rtf = Doc(@"a{\pict\pngblip\bin6 }}}}}}}b\par");
        var s = SaneadorRtf.Sanear(B(rtf));
        Assert.EndsWith(@"a{}b\par}", S(s.Bytes));
        Assert.Equal(1, s.ElementosDescartados);
    }

    [Fact] // instrução de campo nunca chega ao WPF: HYPERLINK/INCLUDEPICTURE/INCLUDETEXT viram só o resultado em texto
    public void InstrucaoDeCampo_Removida_ResultadoFica()
    {
        var rtf = Doc(@"{\field{\*\fldinst{HYPERLINK ""http://exemplo.invalid/""}}{\fldrslt{\ul link}}}" +
                      @"{\field{\*\fldinst INCLUDEPICTURE ""C:\\\\x.png"" \\d}{\fldrslt pic}}" +
                      @"{\field{\*\fldinst INCLUDETEXT ""C:\\\\x.txt""}{\fldrslt inc}}\par");
        var saida = S(SaneadorRtf.Sanear(B(rtf)).Bytes);
        Assert.DoesNotContain("fldinst", saida);
        Assert.DoesNotContain("HYPERLINK", saida);
        Assert.DoesNotContain("INCLUDE", saida);
        Assert.DoesNotContain("exemplo.invalid", saida);
        Assert.Contains("link", saida);
        Assert.Contains("pic", saida);
        Assert.Contains("inc", saida);
    }

    [Theory] // \page e \pagebb (o WPF descarta os dois) viram a marca (uso privado) num grupo próprio
    [InlineData(@"antes\page depois\par")]
    [InlineData(@"antes\par\pard\pagebb depois\par")]
    public void QuebraDePagina_Marcada(string corpo)
    {
        var s = SaneadorRtf.Sanear(B(Doc(corpo)));
        var saida = S(s.Bytes);
        Assert.Equal('\uF8E0', s.MarcaDeQuebraDePagina); // 1ª candidata: o documento não usa nenhuma
        Assert.Contains(@"{\uc1\u-1824?}", saida);
        Assert.DoesNotContain(@"\page ", saida);
        Assert.DoesNotContain(@"\pagebb", saida);
    }

    [Fact] // \pagebb de um estilo (\stylesheet) não é quebra no texto; \pagenN/\pagewN não são \page
    public void QuebraDePagina_ForaDoTexto_OuOutraPalavra_NaoMarca()
    {
        var rtf = @"{\rtf1\ansi{\stylesheet{\s1\pagebb Titulo;}}\pgnstart1\pagew100 a\par}";
        var saida = S(SaneadorRtf.Sanear(B(rtf)).Bytes);
        Assert.DoesNotContain(@"\u-1824", saida);
    }

    [Fact]
    public void ConfiguracaoDaPagina_EmTwips_ViraPontos()
    {
        var rtf = @"{\rtf1\ansi\paperw12240\paperh15840\margl1440\margr720\margt1080\margb2160 a\par}";
        var p = SaneadorRtf.Sanear(B(rtf)).Pagina;
        Assert.Equal(612f, p.LarguraPt);
        Assert.Equal(792f, p.AlturaPt);
        Assert.Equal(72f, p.MargemEsquerdaPt);
        Assert.Equal(36f, p.MargemDireitaPt);
        Assert.Equal(54f, p.MargemSuperiorPt);
        Assert.Equal(108f, p.MargemInferiorPt);
    }

    [Fact]
    public void ConfiguracaoDaPagina_Ausente_FicaNula()
    {
        var p = SaneadorRtf.Sanear(B(@"{\rtf1\ansi a\par}")).Pagina;
        Assert.Null(p.LarguraPt);
        Assert.Null(p.AlturaPt);
        Assert.Null(p.MargemEsquerdaPt);
    }

    [Fact] // valores absurdos/negativos não viram página: ficam nulos (o motor usa o padrão)
    public void ConfiguracaoDaPagina_Invalida_Ignorada()
    {
        var p = SaneadorRtf.Sanear(B(@"{\rtf1\ansi\paperw0\paperh-5\margl-1440 a\par}")).Pagina;
        Assert.Null(p.LarguraPt);
        Assert.Null(p.AlturaPt);
        Assert.Null(p.MargemEsquerdaPt);
    }

    [Fact]
    public void Aninhamento_NoLimite_Aceito()
    {
        int n = SaneadorRtf.MaxProfundidade - 1; // + o grupo raiz
        var rtf = @"{\rtf1 " + new string('{', n) + "x" + new string('}', n) + "}";
        Assert.Equal(rtf, S(SaneadorRtf.Sanear(B(rtf)).Bytes));
    }

    [Theory] // bomba de aninhamento: recusada na hora, inclusive escondida dentro de uma imagem (grupo pulado)
    [InlineData(false)]
    [InlineData(true)]
    public void BombaDeAninhamento_RecusadaRapido(bool dentroDaImagem)
    {
        int n = 2_000_000;
        var miolo = new string('{', n) + "x" + new string('}', n);
        var rtf = dentroDaImagem ? @"{\rtf1 {\pict " + miolo + "}}" : @"{\rtf1 " + miolo + "}";
        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<ArquivoDeTextoException>(() => SaneadorRtf.Sanear(B(rtf)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"{sw.Elapsed}");
        Assert.Contains("aninhados demais", ex.Message);
    }

    [Fact]
    public void LerArquivo_AcimaDoTeto_RecusadoSemLer()
    {
        var p = Path.Combine(Path.GetTempPath(), $"mpdf-rtf-{Guid.NewGuid():N}.rtf");
        try
        {
            using (var f = File.Create(p)) f.SetLength(SaneadorRtf.MaxBytes + 1L);
            var ex = Assert.Throws<ArquivoDeTextoException>(() => SaneadorRtf.LerArquivo(p));
            Assert.Equal("o arquivo é grande demais para converter (o limite é 20 MB).", ex.Message);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public void Sanear_AcimaDoTeto_Recusado() =>
        Assert.Throws<ArquivoDeTextoException>(() => SaneadorRtf.Sanear(new byte[SaneadorRtf.MaxBytes + 1]));

    [Fact] // RTF truncado (grupo sem fechar) não lança aqui — o leitor do WPF decide
    public void Truncado_NaoLanca()
    {
        var rtf = @"{\rtf1\ansi {\b abc";
        Assert.Equal(rtf, S(SaneadorRtf.Sanear(B(rtf)).Bytes));
    }

    [Fact]
    public void Nulo() => Assert.Throws<ArgumentNullException>(() => SaneadorRtf.Sanear(null!));

    // ---- revisão final (2026-10-18), I1: palavra removível em QUALQUER posição do grupo -------------------------------

    /// Palavras cujo grupo ENVOLVENTE some (as de imagem/objeto/campo e os destinos `\*` de dados binários).
    private static readonly string[] Removiveis =
        ["pict", "shppict", "nonshppict", "object", "objdata", "fldinst", "datafield", "datastore", "themedata",
         "colorschememapping", "blipuid"];

    private static readonly System.Text.RegularExpressions.Regex PalavraRemovivel = new(
        @"\\(" + string.Join("|", Removiveis) + @")(?![a-zA-Z])");

    /// Chaves de verdade (fora de `\{`, `\}`, `\\`) equilibradas.
    private static bool Equilibrado(string rtf)
    {
        int d = 0;
        for (int i = 0; i < rtf.Length; i++)
        {
            if (rtf[i] == '\\') { i++; continue; }
            if (rtf[i] == '{') d++;
            else if (rtf[i] == '}' && --d < 0) return false;
        }
        return d == 0;
    }

    [Theory] // sondas da revisão: \pict depois de outra palavra, depois de espaço, dentro de \shppict, \pard antes
    [InlineData(@"A{\b0\pict\pngblip 0102030405}B")]
    [InlineData(@"A{ \pict\pngblip 0102030405}B")]
    [InlineData(@"A{\b0\pict\wmetafile8 0102030405}B")]
    [InlineData(@"A{\b0\pict\emfblip 0102030405}B")]
    [InlineData(@"A{\pard\plain\pict\pngblip 0102030405}B")]
    [InlineData("A{\r\n\\b0\r\n\\pict\\pngblip 0102030405}B")]
    [InlineData(@"A{\b0 \{ \} \'7b\\ \pict\pngblip 0102030405}B")] // escapes antes do \pict não confundem a contagem
    [InlineData(@"A{\fs20\*\shppict{\pict\pngblip 0102030405}}B")]
    [InlineData(@"A{\fs20 {\*\shppict {\pict\pngblip 0102030405}}}B")]
    [InlineData(@"A{\b\object\objemb{\*\objclass Package}{\*\objdata 0105}}B")]
    public void PalavraRemovivel_EmQualquerPosicao_GrupoEnvolventeRemovido(string corpo)
    {
        var s = SaneadorRtf.Sanear(B(Doc(corpo + @"\par")));
        var saida = S(s.Bytes);
        Assert.DoesNotMatch(PalavraRemovivel, saida);
        Assert.DoesNotContain("0102030405", saida);
        Assert.True(Equilibrado(saida), saida);
        Assert.Equal(1, s.ElementosDescartados);
        Assert.Contains("A{", saida);
        Assert.Contains(@"}B\par", saida);
    }

    [Fact] // \binN no meio do grupo (não como 1ª palavra) com chaves cruas nos N bytes
    public void Bin_ComChaves_GrupoRemovidoNaoComeca1aPalavra()
    {
        var rtf = Doc(@"a{\b0\pict\pngblip\bin6 }}{{}}}b\par");
        var s = SaneadorRtf.Sanear(B(rtf));
        Assert.EndsWith(@"a{}b\par}", S(s.Bytes));
        Assert.Equal(1, s.ElementosDescartados);
    }

    [Fact] // \binN ANTES da palavra removível, no mesmo grupo: os N bytes crus não contam como chaves
    public void Bin_AntesDoPict_NoMesmoGrupo()
    {
        var rtf = Doc(@"a{\b0\bin4 {{{{\pict 01}b\par");
        var saida = S(SaneadorRtf.Sanear(B(rtf)).Bytes);
        Assert.EndsWith(@"a{}b\par}", saida);
        Assert.True(Equilibrado(saida), saida);
    }

    [Fact] // instrução de campo com espaço antes do \* (a forma que o saneador antigo deixava passar)
    public void InstrucaoDeCampo_ComEspacoAntes_Removida()
    {
        var saida = S(SaneadorRtf.Sanear(B(Doc(@"{\field{ \*\fldinst HYPERLINK ""http://exemplo.invalid/""}{\fldrslt link}}\par"))).Bytes);
        Assert.DoesNotContain("fldinst", saida);
        Assert.DoesNotContain("exemplo.invalid", saida);
        Assert.Contains("link", saida);
    }

    [Theory] // destinos \* que só carregam dados binários (tema/estilos do Word): fora, sem contar como imagem
    [InlineData(@"{\*\themedata 504b030414000600}")]
    [InlineData(@"{\*\colorschememapping 3c3f786d6c}")]
    [InlineData(@"{\*\datastore 0105000002000000}")]
    public void DestinoBinario_Removido_SemContar(string grupo)
    {
        var s = SaneadorRtf.Sanear(B(Doc("x" + grupo + @"y\par")));
        Assert.Contains("x{}y", S(s.Bytes));
        Assert.Equal(0, s.ElementosDescartados);
    }

    [Fact] // palavra removível direto no grupo raiz: não há grupo próprio para tirar -> recusa (nunca vai ao WPF)
    public void PalavraRemovivel_NoGrupoRaiz_Recusada()
    {
        var ex = Assert.Throws<ArquivoDeTextoException>(() => SaneadorRtf.Sanear(B(@"{\rtf1\ansi a\pict\pngblip 0102 b\par}")));
        Assert.Equal("o arquivo RTF está corrompido ou usa recursos que não são suportados.", ex.Message);
    }

    [Fact] // invariante: nenhuma palavra removível sobrevive, em qualquer combinação de prefixo/posição/aninhamento
    public void Invariante_NenhumaPalavraRemovivelSobrevive()
    {
        string[] prefixos = ["", " ", "\r\n", @"\b0", @"\b0 ", @"\pard\plain ", @"\*", @"\* ", @"\fs20\*", @"x\'e9 ", @"\{ ", @"\uc2\u233??"];
        string[] envolturas = ["{0}", "{{\\b {0}}}", "{{\\*\\shppict {0}}}", "{{\\field{{\\*\\fldinst {0}}}{{\\fldrslt r}}}}"];
        int casos = 0;
        foreach (var palavra in Removiveis)
        foreach (var prefixo in prefixos)
        foreach (var envoltura in envolturas)
        {
            string grupo = "{" + prefixo + "\\" + palavra + @"\pngblip\bin2 }{ 0a0b}";
            string corpo = "A" + string.Format(envoltura, grupo) + @"B\par";
            var saida = S(SaneadorRtf.Sanear(B(Doc(corpo))).Bytes);
            Assert.DoesNotMatch(PalavraRemovivel, saida);
            Assert.True(Equilibrado(saida), saida);
            Assert.Contains("A", saida);
            Assert.Contains(@"B\par", saida);
            casos++;
        }
        Assert.Equal(Removiveis.Length * prefixos.Length * envolturas.Length, casos);
    }

    // ---- revisão M11: \ucN + grupo removido ------------------------------------------------------------------------

    [Fact] // o "{}" no lugar do grupo removido encerra a contagem do \uc2 — o leitor não come "BC" como substituto
    public void UcN_DepoisDeGrupoRemovido_SeparadorNeutro()
    {
        var saida = S(SaneadorRtf.Sanear(B(Doc(@"A\uc2\u233{\b0\pict\pngblip 01}BC\par"))).Bytes);
        Assert.Contains(@"\u233{}BC", saida);
    }

    // ---- revisão M3: marca de quebra de página que o documento não contém ------------------------------------------

    [Fact] // U+E000 legítimo no documento não é mais a marca (a marca nova é U+F8E0..U+F8FE, fora de toda página de código)
    public void Marca_NaoColideComCaractereDoDocumento()
    {
        var s = SaneadorRtf.Sanear(B(Doc(@"A\u57344?B\u-8192?\page C\par")));
        Assert.NotEqual('\uE000', s.MarcaDeQuebraDePagina);
        Assert.InRange(s.MarcaDeQuebraDePagina, '\uF8E0', '\uF8FE');
    }

    [Fact] // o documento já usa a 1ª candidata (nas duas grafias, com e sem sinal) -> a próxima livre
    public void Marca_CandidataUsadaPeloDocumento_PulaParaAProxima()
    {
        var s = SaneadorRtf.Sanear(B(Doc(@"A\u63712?B\u-1823?C\page D\par")));
        Assert.Equal('\uF8E2', s.MarcaDeQuebraDePagina);
        Assert.Contains(@"{\uc1\u-1822?}", S(s.Bytes));
    }
}
