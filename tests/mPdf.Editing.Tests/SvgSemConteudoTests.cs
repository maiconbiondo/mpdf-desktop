using System.Text;

namespace mPdf.Editing.Tests;

/// Validação no app real (6b): `quebrado.svg` (`<svg><rect></svg`, gerado por `abrir-validacao-amostras.py`) abria
/// como uma página A4 em BRANCO. Regra (`SvgConversion.ConferirConteudo`):
/// - raiz do documento que não é `<svg>` -> recusa;
/// - nada desenhado (nenhum traço, preenchimento, texto ou imagem na página) -> recusa, EXCETO quando o SVG é XML
///   bem formado E declara o próprio tamanho (width+height absolutos ou viewBox): aí é um desenho vazio legítimo
///   (página em branco do tamanho pedido);
/// - SVG malformado (o Jsoup recupera) com conteúdo desenhado continua aceito.
public partial class SvgToPdfTests
{
    /// Conteúdo EXATO de `quebrado.svg` na geradora de amostras da validação.
    private const string QuebradoDaGeradora = "<svg><rect></svg";

    [Theory]
    [InlineData(QuebradoDaGeradora)]
    [InlineData("<svg></svg>")]                                                         // sem tamanho e vazio
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><rect></rect></svg>")]       // retângulo sem medidas
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><defs><rect id='a' width='5' height='5'/></defs></svg>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><rect></svg")] // malformado + vazio
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 40 30'><g>")]   // malformado + vazio
    [InlineData("<foo><svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'><rect width='5' height='5'/></svg></foo>")]
    [InlineData("<html><svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'><rect width='5' height='5'/></svg></html>")]
    [InlineData("<rect width='5' height='5'/>")]                                        // fragmento sem <svg>
    public void SemSvgOuSemConteudo_Recusado(string svg)
    {
        var ex = Assert.Throws<PdfEditingException>(() => _editor.SvgToPdf(Utf8(svg)));
        Assert.Equal(MensagemInvalido, ex.Message);
        Assert.Contains("não é um SVG válido", ex.Message);
    }

    [Theory] // desenho vazio LEGÍTIMO: bem formado e com tamanho declarado -> página em branco do tamanho pedido
    [InlineData("width='100' height='100'", 75, 75)]
    [InlineData("viewBox='0 0 40 30'", 30, 22.5)]
    [InlineData("width='2cm' height='1cm'", 56.69, 28.35)]
    public void VazioBemFormadoComTamanho_PaginaEmBranco(string atributos, double w, double h)
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns} {atributos}></svg>"));
        var (pw, ph) = Tamanho(pdf);
        Assert.Equal(w, pw, 0.1);
        Assert.Equal(h, ph, 0.1);
        AssertCor((255, 255, 255), Cor(pdf, pw / 2, ph / 2));
    }

    [Theory] // tolerância: malformado mas com desenho (o Jsoup recupera) continua aceito
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><rect width='50' height='50' fill='#ff0000'/>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><rect width='50' height='50' fill='#ff0000'/></sv")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><g><rect width='50' height='50' fill='#ff0000'/><circle cx='5")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'><rect width='50' height='50' fill='#ff0000'/>")] // sem tamanho -> A4
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><rect width='50' height='50' fill='#ff0000'></svg>")]
    public void MalformadoComDesenho_Aceito(string svg)
    {
        var pdf = _editor.SvgToPdf(Utf8(svg));
        AssertCor((255, 0, 0), Cor(pdf, 20, 20));
    }

    [Fact] // declaração XML, comentário e DOCTYPE antes da raiz não contam como "raiz que não é <svg>"
    public void PrologoAntesDaRaiz_Aceito()
    {
        var svg = "<?xml version='1.0' encoding='UTF-8'?><!-- gerado por editor -->" +
                  "<!DOCTYPE svg PUBLIC '-//W3C//DTD SVG 1.1//EN' 'http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd'>\n" +
                  $"<svg {Ns} width='100' height='100'><rect width='50' height='50' fill='#ff0000'/></svg>";
        AssertCor((255, 0, 0), Cor(_editor.SvgToPdf(Utf8(svg)), 20, 20));
    }

    [Fact] // só texto (sem formas), sem tamanho declarado: tem conteúdo -> A4 com o texto
    public void SoTexto_SemTamanho_Aceito()
    {
        var pdf = _editor.SvgToPdf(Utf8($"<svg {Ns}><text x='10' y='20' font-size='12'>Olá</text></svg>"));
        Assert.Contains("Olá", Texto(pdf));
    }

    [Fact] // só imagem data: (sem formas nem texto), sem tamanho declarado: tem conteúdo -> aceito
    public void SoImagemDataUri_SemTamanho_Aceito()
    {
        string b64 = Convert.ToBase64String(PngVermelho);
        var pdf = _editor.SvgToPdf(Utf8(
            $"<svg {Ns}><image x='0' y='0' width='50' height='50' xlink:href='data:image/png;base64,{b64}'/></svg>"));
        Assert.Equal(1, Imagens(pdf));
    }

    [Fact] // gradiente (preenchimento por padrão de sombreamento) conta como desenho
    public void Gradiente_SemTamanho_Aceito()
    {
        var svg = $"<svg {Ns}><defs><linearGradient id='g'><stop offset='0' stop-color='#ff0000'/>" +
                  "<stop offset='1' stop-color='#ff0000'/></linearGradient></defs>" +
                  "<rect width='50' height='50' fill='url(#g)'/></svg>";
        AssertCor((255, 0, 0), Cor(_editor.SvgToPdf(Utf8(svg)), 20, 20));
    }
}
