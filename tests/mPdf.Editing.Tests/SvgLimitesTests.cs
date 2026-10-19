using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace mPdf.Editing.Tests;

/// Abrir imagens, Task 2 (revisão C1/I2): limites de recursos ANTES da conversão (bytes, profundidade, nº de
/// elementos, expansão de `<use>`), codificação, entradas malformadas (fuzz rápido), caminhos UNC/`file://host` e
/// referências externas a arquivos locais. Mesma classe (partial) de `SvgToPdfTests` — reusa fixtures e oráculos.
public partial class SvgToPdfTests
{
    private static string Aninhado(int niveis, string miolo)
    {
        // Profundidade = elementos no caminho, contando a folha: <svg> + (niveis-2) <g> + o elemento do miolo.
        var sb = new StringBuilder($"<svg {Ns} width='100' height='100'>");
        for (int i = 2; i < niveis; i++) sb.Append("<g>");
        sb.Append(miolo);
        for (int i = 2; i < niveis; i++) sb.Append("</g>");
        return sb.Append("</svg>").ToString();
    }

    private static PdfEditingException Recusa(byte[] svg, out TimeSpan tempo)
    {
        var sw = Stopwatch.StartNew();
        var ex = Assert.Throws<PdfEditingException>(() => new PdfEditor().SvgToPdf(svg));
        tempo = sw.Elapsed;
        return ex;
    }

    // ---- Limites ------------------------------------------------------------------------------------------------

    [Fact]
    public void ArquivoAcimaDe20MB_Recusado()
    {
        var svg = Utf8($"<svg {Ns} width='10' height='10'><!--" + new string(' ', 20 * 1024 * 1024) + "--></svg>");
        var ex = Recusa(svg, out _);
        Assert.Contains("20 MB", ex.Message);
    }

    [Fact] // controle positivo do teto de profundidade: exatamente 256 níveis convertem e desenham
    public void Profundidade256_Aceita()
    {
        var pdf = _editor.SvgToPdf(Utf8(Aninhado(256, "<rect width='100' height='100' fill='#ff0000'/>")));
        AssertCor((255, 0, 0), Cor(pdf, 37, 37));
    }

    [Fact]
    public void Profundidade257_Recusada()
    {
        var ex = Recusa(Utf8(Aninhado(257, "<rect width='1' height='1'/>")), out _);
        Assert.Contains("aninhados demais", ex.Message);
    }

    [Fact] // fechamentos soltos (`</zz>` sem abertura) o Jsoup ignora — não podem "baixar" a profundidade contada
    public void FechamentosSoltos_NaoEscondemProfundidade()
    {
        var sb = new StringBuilder($"<svg {Ns} width='10' height='10'>");
        for (int i = 0; i < 300; i++) sb.Append("<g></zz>");
        var ex = Recusa(Utf8(sb.Append("</svg>").ToString()), out _);
        Assert.Contains("aninhados demais", ex.Message);
    }

    [Fact] // milhares de níveis (o caminho que estouraria a pilha) — recusado rápido, sem derrubar o processo
    public void ProfundidadeEnorme_RecusadaRapido()
    {
        var ex = Recusa(Utf8(Aninhado(100_000, "")), out var tempo);
        Assert.Contains("aninhados demais", ex.Message);
        Assert.True(tempo < TimeSpan.FromSeconds(5), $"levou {tempo}");
    }

    [Fact]
    public void ElementosDemais_Recusado()
    {
        var sb = new StringBuilder($"<svg {Ns} width='10' height='10'>");
        for (int i = 0; i < 200_001; i++) sb.Append("<g/>");
        var ex = Recusa(Utf8(sb.Append("</svg>").ToString()), out var tempo);
        Assert.Contains("elementos demais", ex.Message);
        Assert.True(tempo < TimeSpan.FromSeconds(5), $"levou {tempo}");
    }

    [Fact] // "use bomb": 9 níveis de 10 <use> cada -> 10^9 cópias; recusado rápido, antes de desenhar
    public void UseBomb_RecusadaRapido()
    {
        var sb = new StringBuilder($"<svg {Ns} width='10' height='10'><defs><g id='a0'><rect width='1' height='1'/></g>");
        for (int n = 1; n <= 9; n++)
        {
            sb.Append($"<g id='a{n}'>");
            for (int k = 0; k < 10; k++) sb.Append($"<use xlink:href='#a{n - 1}'/>");
            sb.Append("</g>");
        }
        sb.Append("</defs><use href='#a9'/></svg>");
        var ex = Recusa(Utf8(sb.ToString()), out var tempo);
        Assert.Contains("<use>", ex.Message);
        Assert.True(tempo < TimeSpan.FromSeconds(5), $"levou {tempo}");
    }

    [Fact]
    public void UseCircular_Recusada()
    {
        var svg = $"<svg {Ns} width='10' height='10'><g id='a'><use href='#b'/></g><g id='b'><use href='#a'/></g></svg>";
        var ex = Recusa(Utf8(svg), out _);
        Assert.Contains("circular", ex.Message);
    }

    [Fact] // cadeia linear de <use> (sem multiplicar) — a profundidade EFETIVA (aninhamento + saltos) passa de 256
    public void CadeiaDeUseProfunda_Recusada()
    {
        var sb = new StringBuilder($"<svg {Ns} width='10' height='10'><defs><g id='a0'><rect width='1' height='1'/></g>");
        for (int n = 1; n <= 300; n++) sb.Append($"<g id='a{n}'><use href='#a{n - 1}'/></g>");
        sb.Append("</defs><use href='#a300'/></svg>");
        var ex = Recusa(Utf8(sb.ToString()), out _);
        Assert.Contains("aninhados demais", ex.Message);
    }

    [Fact] // controle positivo: <use> comum continua funcionando (o desenho referenciado aparece deslocado)
    public void UseComum_Desenha()
    {
        var svg = $"<svg {Ns} width='200' height='100'><defs><rect id='q' width='100' height='100' fill='#0000ff'/></defs>" +
                  "<use href='#q'/><use xlink:href='#q' x='100' fill='#ff0000'/></svg>";
        var pdf = _editor.SvgToPdf(Utf8(svg));
        AssertCor((0, 0, 255), Cor(pdf, 37, 37));
        AssertCor((0, 0, 255), Cor(pdf, 112, 37));
    }

    // ---- Codificação ------------------------------------------------------------------------------------------

    [Fact] // windows-1252 declarado (Ç, ã e o € em 0x80) — decodificado com a página de código certa
    public void DeclaracaoWindows1252_AcentosCorretos()
    {
        var cp1252 = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        var svg = "<?xml version='1.0' encoding='windows-1252'?><svg " + Ns + " width='200' height='100'>" +
                  "<text x='5' y='20'>Ação €#</text></svg>";
        var bytes = cp1252.GetBytes(svg);
        Assert.Equal(0x80, bytes[Array.IndexOf(bytes, (byte)'#') - 1]); // controle: o € é mesmo o byte 0x80
        var texto = Texto(_editor.SvgToPdf(bytes));
        Assert.Contains("Ação", texto);
        Assert.Contains("€", texto);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Utf16ComBom_Converte(bool bigEndian)
    {
        var enc = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        var bytes = enc.GetPreamble().Concat(enc.GetBytes($"<svg {Ns} width='20' height='10'><text y='9'>Ação</text></svg>")).ToArray();
        Assert.Contains("Ação", Texto(_editor.SvgToPdf(bytes)));
    }

    // ---- Fuzz rápido: nunca outra exceção que não PdfEditingException pt-BR -------------------------------------

    private static byte[] Gzip(byte[] dados)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(dados);
        return ms.ToArray();
    }

    [Fact] // .svgz (SVG compactado com gzip) converte como o SVG
    public void Svgz_Converte()
    {
        var pdf = _editor.SvgToPdf(Gzip(Utf8(Desenho)));
        Assert.Contains("Ação é Ç", Texto(pdf));
        Assert.Equal(0, Imagens(pdf));
    }

    [Fact]
    public void SvgzCorrompido_PtBr()
    {
        var gz = Gzip(Utf8(Desenho));
        var quebrado = gz.Take(12).Concat(new byte[64]).ToArray();
        var ex = Assert.Throws<PdfEditingException>(() => _editor.SvgToPdf(quebrado));
        Assert.Equal(MensagemInvalido, ex.Message);
    }

    [Fact] // bomba de descompressão: 30 MB de espaços cabem em ~30 KB de gzip — recusada sem descompactar tudo
    public void SvgzBomba_Recusada()
    {
        var gz = Gzip(Utf8($"<svg {Ns} width='10' height='10'><!--" + new string(' ', 30 * 1024 * 1024) + "--></svg>"));
        Assert.True(gz.Length < 1024 * 1024);
        var ex = Recusa(gz, out var tempo);
        Assert.Contains("20 MB", ex.Message);
        Assert.True(tempo < TimeSpan.FromSeconds(5), $"levou {tempo}");
    }

    [Fact]
    public void Fuzz_Truncado_SoPdfOuPdfEditingException()
    {
        var inteiro = Utf8(Desenho);
        for (int n = 0; n < inteiro.Length; n += 7)
        {
            try { _editor.SvgToPdf(inteiro.Take(n).ToArray()); }
            catch (PdfEditingException ex) { Assert.StartsWith("Não foi possível converter o SVG", ex.Message); }
        }
    }

    [Fact]
    public void Fuzz_BytesAleatorios_SoPdfEditingException()
    {
        var rnd = new Random(7);
        for (int i = 0; i < 40; i++)
        {
            var lixo = new byte[rnd.Next(0, 4096)];
            rnd.NextBytes(lixo);
            if (i % 4 == 0 && lixo.Length > 2) { lixo[0] = 0x1F; lixo[1] = 0x8B; }  // finge gzip
            if (i % 4 == 1 && lixo.Length > 2) { lixo[0] = 0xFF; lixo[1] = 0xFE; }  // finge UTF-16
            try { _editor.SvgToPdf(lixo); }
            catch (PdfEditingException ex) { Assert.StartsWith("Não foi possível converter o SVG", ex.Message); }
        }
    }

    [Fact]
    public void Vazio_PtBr()
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.SvgToPdf([]));
        Assert.Equal(MensagemInvalido, ex.Message);
    }

    // ---- UNC e file://host --------------------------------------------------------------------------------------

    /// `\\127.0.0.1\C$\...` (compartilhamento administrativo da própria máquina): o controle positivo exige que o
    /// arquivo seja legível por esse caminho — sem isso, o teste é pulado (nunca aprovado sem asserção).
    private string Unc(string arquivo, bool comoFileHost)
    {
        string cheio = Path.Combine(_dir, arquivo);
        char bs = (char)92;
        string resto = cheio[0] + "$" + cheio[2..];
        return comoFileHost
            ? "file://127.0.0.1/" + resto.Replace(bs, '/')
            : new string(bs, 2) + "127.0.0.1" + bs + resto;
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImagemPorUncOuFileHost_NaoELida(bool comoFileHost)
    {
        File.WriteAllBytes(Path.Combine(_dir, "unc.png"), PngVermelho);
        Skip.IfNot(File.Exists(Unc("unc.png", false)), "compartilhamento administrativo \\\\127.0.0.1\\C$ indisponível");
        var svg = SvgComImagem(Unc("unc.png", comoFileHost));
        Assert.Equal(1, Imagens(ConverterComPadraoDoIText(svg))); // controle positivo: o iText padrão lê pelo UNC
        Assert.Equal(0, Imagens(_editor.SvgToPdf(Utf8(svg))));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportPorUncOuFileHost_NaoELido(bool comoFileHost)
    {
        File.WriteAllText(Path.Combine(_dir, "unc.css"), "rect { fill: #00ff00; }");
        Skip.IfNot(File.Exists(Unc("unc.css", false)), "compartilhamento administrativo \\\\127.0.0.1\\C$ indisponível");
        var svg = $"<svg {Ns} width='100' height='100'><style>@import url('{Unc("unc.css", comoFileHost)}');</style>" +
                  "<rect width='100' height='100' fill='#0000ff'/></svg>";
        AssertCor((0, 255, 0), Cor(ConverterComPadraoDoIText(svg), 50, 50));
        AssertCor((0, 0, 255), Cor(_editor.SvgToPdf(Utf8(svg)), 50, 50));
    }

    // ---- Referências a documentos locais externos ---------------------------------------------------------------

    /// O iText 9.7 não segue referências a OUTRO documento (medido — células permissivas, sem controle positivo);
    /// fixadas para pegar uma mudança: o arquivo local tem formas vermelhas com esses ids, e nada vermelho aparece.
    [Theory]
    [InlineData("fill")]
    [InlineData("filter")]
    [InlineData("mask")]
    [InlineData("clip-path")]
    [InlineData("marker-end")]
    [InlineData("use")]
    [InlineData("image-svg")]
    public void ReferenciaAArquivoLocal_NaoELida(string porta)
    {
        File.WriteAllText(Path.Combine(_dir, "externo.svg"),
            $"<svg {Ns}><defs><linearGradient id='g'><stop offset='0' stop-color='#ff0000'/></linearGradient>" +
            "<rect id='r' width='100' height='100' fill='#ff0000'/>" +
            "<marker id='k' markerWidth='100' markerHeight='100'><rect width='100' height='100' fill='#ff0000'/></marker></defs>" +
            "<rect width='100' height='100' fill='#ff0000'/></svg>");
        string u = Uri("externo.svg");
        string corpo = porta switch
        {
            "use" => $"<use href='{u}#r'/>",
            "image-svg" => $"<image width='100' height='100' href='{u}'/>",
            "marker-end" => $"<path d='M50 50 L60 60' stroke='#000000' marker-end='url({u}#k)'/>",
            _ => $"<rect width='100' height='100' fill='#ffffff' {porta}='url({u}#{(porta == "fill" ? "g" : "r")})'/>",
        };
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} width='100' height='100'>{corpo}</svg>"));
        var c = Cor(pdf, 30, 30);
        Assert.False(c.R > 200 && c.G < 80 && c.B < 80, $"vermelho do arquivo externo apareceu ({porta})");
    }

    [Fact] // @font-face dentro de um CSS importado de arquivo local: nem o CSS nem a fonte remota são lidos
    public void FontFaceEmCssImportado_NenhumaConexao()
    {
        using var srv = new ServidorQueConta();
        File.WriteAllText(Path.Combine(_dir, "fontes.css"),
            $"@font-face {{ font-family: R; src: url('{srv.Base}/f.ttf'); }} text {{ font-family: R; }}");
        var svg = $"<svg {Ns} width='100' height='100'><style>@import url('{Uri("fontes.css")}');</style><text x='5' y='90'>oi</text></svg>";

        Assert.Contains("oi", Texto(_editor.SvgToPdf(Utf8(svg))));
        Assert.Equal(0, srv.Conexoes);
        try { ConverterComPadraoDoIText(svg); } catch { }
        Assert.True(srv.Conexoes > 0, "controle positivo: o iText padrão importa o CSS e baixa a fonte");
    }
}
