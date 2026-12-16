using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using static mPdf.Editing.Tests.AnnotationRotationRenderTests;

namespace mPdf.Editing.Tests;

/// Anotações que IMPRIMEM (bug de campo): o mPDF não gravava `/F` nas anotações que cria, então a flag Print (bit 3,
/// valor 4) nunca era ligada. Pelo PDF 32000 §12.5.3, Acrobat e a maioria dos leitores MOSTRAM essas anotações na tela
/// e as PULAM na impressão — a caixa branca de cobrir (/Square com /IC branco) sumia do papel e o conteúdo de baixo
/// aparecia. A impressão do próprio mPDF desenha as anotações de qualquer jeito, por isso ninguém percebia nele.
///
/// Regras: (1) sem `Flags`, sai com `/F 4` a anotação NOVA (Id nulo) ou com Id na forma do mPDF (GUID "N"/"D" em
/// minúsculas — inclusive a relida sem `/F` de um mPDF antigo); Id de outra forma (anotação de outro programa sem `/F`)
/// continua sem `/F` depois de mover/editar. `Flags` lido de OUTRO programa (inclusive 0 explícito) é preservado
/// exatamente — nunca força Print numa anotação que outro programa fez não-imprimível. (2) O reparo dos arquivos
/// antigos (`RepararImpressaoDasAnotacoes`, mesma regra de Id) está em `ReparoDaImpressaoTests`.
public class ImpressaoDasAnotacoesTests
{
    private static IPdfEditor Ed => PdfEditorFactory.Create();

    private static PdfDictionary Cru(byte[] pdf, string id)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        for (int p = 1; p <= doc.GetNumberOfPages(); p++)
            foreach (var a in doc.GetPage(p).GetAnnotations())
                if (a.GetName()?.ToUnicodeString() == id)
                {
                    // cópia desligada do documento (que é fechado aqui)
                    var d = new PdfDictionary();
                    if (a.GetPdfObject().GetAsNumber(PdfName.F) is { } f) d.Put(PdfName.F, new PdfNumber(f.IntValue()));
                    return d;
                }
        throw new InvalidOperationException($"anotação '{id}' não encontrada");
    }

    private static int? F(byte[] pdf, string id) => Cru(pdf, id).GetAsNumber(PdfName.F)?.IntValue();

    /// O que um mPDF ANTIGO gravava: a mesma anotação, sem `/F`.
    private static byte[] SemF(byte[] pdf)
    {
        using var o = new MemoryStream();
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(o)))
            for (int p = 1; p <= doc.GetNumberOfPages(); p++)
                foreach (var a in doc.GetPage(p).GetAnnotations())
                    a.GetPdfObject().Remove(PdfName.F);
        return o.ToArray();
    }

    // ---- (1) criação ----------------------------------------------------------------------------------

    public static IEnumerable<object[]> KindsERotacoes() =>
        from rot in new[] { 0, 90 }
        from a in AnnotationRotationPinTests.Kinds()
        select new object[] { a.Id!, rot };

    [Theory, MemberData(nameof(KindsERotacoes))] // os 10 kinds, página normal e girada
    public void AnotacaoNova_SaiComPrint(string id, int rot)
    {
        string guid = Guid.NewGuid().ToString(); // Id que o App dá (carimbo/imagem, colar, replicar)
        var a = AnnotationRotationPinTests.Kinds().Single(k => k.Id == id) with { Id = guid };
        var pdf = Ed.AddAnnotation(Page(rot, false), a);
        Assert.Equal(PdfAnnotation.PRINT, F(pdf, guid));
        Assert.Equal(PdfAnnotation.PRINT, Ed.ReadAnnotations(pdf).Single().Flags);
    }

    [Fact] // Id gerado pelo editor (null) também
    public void AnotacaoNova_SemId_SaiComPrint()
    {
        var pdf = Ed.AddAnnotation(Page(0, false), AnnotationRotationPinTests.Kinds().Single(k => k.Id == "rc") with { Id = null });
        var lida = Ed.ReadAnnotations(pdf).Single();
        Assert.Equal(PdfAnnotation.PRINT, F(pdf, lida.Id!));
    }

    [Theory] // FreeText em página girada com NoRotate (o ramo `noRotate` de AddAnnotation) — /F de outro programa intacto
    [InlineData(PdfAnnotation.PRINT | PdfAnnotation.NO_ZOOM | PdfAnnotation.NO_ROTATE)]
    [InlineData(PdfAnnotation.NO_ROTATE)]
    public void FlagsDeOutroPrograma_NoRotate_Preservadas(int flags)
    {
        var a = AnnotationRotationPinTests.Kinds().Single(k => k.Id == "ft") with { Flags = flags };
        var pdf = Ed.AddAnnotation(Page(90, false), a);
        Assert.Equal(flags, F(pdf, "ft"));
    }

    [Theory] // /F de outro programa: preservado EXATAMENTE — inclusive Hidden e o 0 explícito (não imprimir de propósito)
    [InlineData(0)]
    [InlineData(PdfAnnotation.HIDDEN)]
    [InlineData(PdfAnnotation.PRINT | PdfAnnotation.READ_ONLY)]
    [InlineData(PdfAnnotation.NO_VIEW)]
    public void FlagsExplicitas_Preservadas(int flags)
    {
        var a = AnnotationRotationPinTests.Kinds().Single(k => k.Id == "rc") with { Flags = flags };
        var pdf = Ed.AddAnnotation(Page(0, false), a);
        Assert.Equal(flags, F(pdf, "rc"));
        Assert.Equal(flags, Ed.ReadAnnotations(pdf).Single().Flags);
    }

    [Fact] // Id que não tem a forma do mPDF, sem Flags: nenhum /F (é o caso da anotação de outro programa relida)
    public void IdQueNaoEDoMpdf_SemFlags_SaiSemF()
    {
        var pdf = Ed.AddAnnotation(Page(0, false), AnnotationRotationPinTests.Kinds().Single(k => k.Id == "rc"));
        Assert.Null(F(pdf, "rc"));
    }

    [Theory] // lift (Read -> Remove -> Add) de anotação de um mPDF antigo (sem /F): ganha Print — Id "N" (editor) e "D" (App)
    [InlineData("N")]
    [InlineData("D")]
    public void Lift_DeAnotacaoDoMpdfAntigo_GanhaPrint(string formato)
    {
        string id = Guid.NewGuid().ToString(formato);
        var antigo = SemF(Ed.AddAnnotation(Page(0, false), AnnotationRotationPinTests.Kinds().Single(k => k.Id == "rc") with { Id = id }));
        Assert.Null(F(antigo, id));
        var lida = Ed.ReadAnnotations(antigo).Single();
        Assert.Null(lida.Flags);

        var depois = Ed.AddAnnotation(Ed.RemoveAnnotation(antigo, id), lida with { RightPt = lida.RightPt + 10 });
        Assert.Equal(PdfAnnotation.PRINT, F(depois, id));
    }

    [Fact] // lift de anotação de OUTRO programa sem /F (e /NM que não é GUID): continua sem /F depois de mover
    public void Lift_DeOutroProgramaSemF_ContinuaSemF()
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var sq = new PdfSquareAnnotation(new Rectangle(100, 100, 50, 50));
            sq.SetName(new PdfString("anotacao-de-outro-programa"));
            sq.SetColor(new float[] { 1, 0, 0 });
            doc.AddNewPage(PageSize.A4).AddAnnotation(sq);
        }
        var pdf = ms.ToArray();
        var lida = Ed.ReadAnnotations(pdf).Single();
        Assert.Null(lida.Flags);
        var depois = Ed.AddAnnotation(Ed.RemoveAnnotation(pdf, lida.Id!), lida with { RightPt = lida.RightPt + 10 });
        Assert.Null(F(depois, "anotacao-de-outro-programa"));
    }

    [Fact] // lift de anotação de outro programa com /F 0 explícito: continua /F 0 (não imprime, como o autor quis)
    public void Lift_DeOutroProgramaComF0_ContinuaF0()
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var sq = new PdfSquareAnnotation(new Rectangle(100, 100, 50, 50));
            sq.SetName(new PdfString("de-outro-programa"));
            sq.SetColor(new float[] { 1, 0, 0 });
            sq.SetFlags(0);
            doc.AddNewPage(PageSize.A4).AddAnnotation(sq);
        }
        var pdf = ms.ToArray();
        var lida = Ed.ReadAnnotations(pdf).Single();
        Assert.Equal(0, lida.Flags);
        var depois = Ed.AddAnnotation(Ed.RemoveAnnotation(pdf, lida.Id!), lida);
        Assert.Equal(0, F(depois, "de-outro-programa"));
    }
}
