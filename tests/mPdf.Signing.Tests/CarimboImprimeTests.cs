using System.IO;
using System.Linq;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using mPdf.Editing;
using Xunit;

namespace mPdf.Signing.Tests;

/// Anotações que IMPRIMEM: o carimbo visível da assinatura (texto ou rubrica) é um widget que o `PdfPadesSigner` do
/// iText cria — ele já grava a flag Print. Sem ela, Acrobat e cia. mostram o carimbo na tela e o pulam na impressão
/// (PDF 32000 §12.5.3), o mesmo bug que as anotações do mPDF tinham. Este teste fixa o comportamento do iText.
public class CarimboImprimeTests
{
    private static readonly ISigningEngine Engine = SigningEngineFactory.Create();

    private static byte[] Blank()
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms))) doc.AddNewPage(PageSize.A4);
        return ms.ToArray();
    }

    private static int? FlagsDoWidget(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var w = doc.GetPage(1).GetAnnotations().OfType<PdfWidgetAnnotation>().Single();
        return w.GetPdfObject().GetAsNumber(PdfName.F)?.IntValue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarimboVisivel_TemFlagPrint(bool rubrica)
    {
        using var cert = TestCertificateFactory.CreateSelfSigned("Fulano de Tal");
        var stamp = new VisibleStampSpec(0, new PdfQuad(100, 100, 300, 160),
            ImageBytes: rubrica ? PdfA1StampTests.RubricaPngTransparent() : null);
        var signed = Engine.Sign(new SignRequest(Blank(), cert, "Aprovacao", "Local", stamp, null));

        var f = FlagsDoWidget(signed);
        Assert.NotNull(f);
        Assert.NotEqual(0, f!.Value & PdfAnnotation.PRINT);
        Assert.Equal(0, f.Value & (PdfAnnotation.HIDDEN | PdfAnnotation.INVISIBLE | PdfAnnotation.NO_VIEW));
    }
}
