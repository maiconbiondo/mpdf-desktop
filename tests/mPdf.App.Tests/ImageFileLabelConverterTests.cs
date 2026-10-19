using System.Globalization;
using mPdf.App.Views;
using Xunit;

namespace mPdf.App.Tests;

// Task 2 (Plano 7): sufixo "(imagem)" nas linhas de imagem da lista de "Juntar documentos"
// (MergeFilesDialog.xaml). Converter puro (IValueConverter) -- testável direto, sem precisar
// instanciar a Window/ListBox de verdade.
public class ImageFileLabelConverterTests
{
    private readonly ImageFileLabelConverter _converter = new();

    [Theory]
    [InlineData(@"C:\pastas\foto.jpg", @"C:\pastas\foto.jpg (imagem)")]
    [InlineData(@"C:\pastas\FOTO.JPG", @"C:\pastas\FOTO.JPG (imagem)")]
    [InlineData(@"C:\pastas\foto.jpeg", @"C:\pastas\foto.jpeg (imagem)")]
    [InlineData(@"C:\pastas\foto.png", @"C:\pastas\foto.png (imagem)")]
    // Task 5 (plano 2026-10-17): todos os tipos convertidos, pelo classificador único
    [InlineData(@"C:\pastas\scan.TIFF", @"C:\pastas\scan.TIFF (imagem)")]
    [InlineData(@"C:\pastas\foto.heic", @"C:\pastas\foto.heic (imagem)")]
    [InlineData(@"C:\pastas\logo.svg", @"C:\pastas\logo.svg (SVG)")]
    [InlineData(@"C:\pastas\nota.txt", @"C:\pastas\nota.txt (texto)")]
    [InlineData(@"C:\pastas\dados.CSV", @"C:\pastas\dados.CSV (CSV)")]
    [InlineData(@"C:\pastas\carta.rtf", @"C:\pastas\carta.rtf (RTF)")]
    public void Convert_ImagePath_AppendsSuffix(string path, string expected) =>
        Assert.Equal(expected, _converter.Convert(path, typeof(string), null, CultureInfo.InvariantCulture));

    [Fact] // tipo não suportado: sem sufixo (o Juntar recusa nomeando o arquivo)
    public void Convert_UnsupportedPath_ReturnsPathUnchanged() =>
        Assert.Equal(@"C:\x\carta.docx", _converter.Convert(@"C:\x\carta.docx", typeof(string), null, CultureInfo.InvariantCulture));

    [Fact]
    public void Convert_PdfPath_ReturnsPathUnchanged()
    {
        var path = @"C:\pastas\documento.pdf";
        Assert.Equal(path, _converter.Convert(path, typeof(string), null, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Convert_NullValue_ReturnsEmptyString() =>
        Assert.Equal(string.Empty, _converter.Convert(null, typeof(string), null, CultureInfo.InvariantCulture));

    [Fact]
    public void ConvertBack_ThrowsNotSupported() =>
        Assert.Throws<NotSupportedException>(() =>
            _converter.ConvertBack("x", typeof(string), null, CultureInfo.InvariantCulture));

    // Validação 6b: no Juntar o rótulo vinha DEPOIS do caminho inteiro, que era cortado — o rótulo sumia. A linha agora
    // mostra o NOME do arquivo, o rótulo numa coluna própria e a PASTA embaixo; cada parte pelo parâmetro do converter.
    [Theory]
    [InlineData(@"C:\uma pasta\bem longa\carta.rtf", "nome", "carta.rtf")]
    [InlineData(@"C:\uma pasta\bem longa\carta.rtf", "pasta", @"C:\uma pasta\bem longa")]
    [InlineData(@"C:\uma pasta\bem longa\carta.rtf", "rotulo", "(RTF)")]
    [InlineData(@"C:\x\paginas.tif", "rotulo", "(imagem)")]
    [InlineData(@"C:\x\documento.pdf", "rotulo", "")]
    [InlineData(@"C:\x\documento.pdf", "nome", "documento.pdf")]
    [InlineData(@"\\servidor\docs\a.svg", "pasta", @"\\servidor\docs")]
    [InlineData(null, "nome", "")]
    [InlineData(null, "pasta", "")]
    [InlineData(null, "rotulo", "")]
    public void Convert_PorParte(string? path, string parte, string esperado) =>
        Assert.Equal(esperado, _converter.Convert(path, typeof(string), parte, CultureInfo.InvariantCulture));
}
