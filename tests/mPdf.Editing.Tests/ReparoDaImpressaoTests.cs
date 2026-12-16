using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using static mPdf.Editing.Tests.AnnotationRotationRenderTests;

namespace mPdf.Editing.Tests;

/// Reparo dos arquivos editados por um mPDF até a v2.23 (anotações sem `/F` — ver `ImpressaoDasAnotacoesTests`):
/// `IPdfEditor.RepararImpressaoDasAnotacoes`, que o App chama ao gravar (Salvar, Salvar como, assinar). Liga Print só
/// nas anotações SEM `/F` com cara de mPDF (`/NM` = GUID "N" ou "D" em minúsculas, subtipo que o mPDF grava); nunca
/// toca `/F` existente, `/NM` de outro formato, anotação sem `/NM`, nem documento assinado.
public class ReparoDaImpressaoTests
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

    // ---- (2) reparo ao salvar -------------------------------------------------------------------------

    private const string IdN = "0123456789abcdef0123456789abcdef";
    private const string IdD = "01234567-89ab-cdef-0123-456789abcdef";

    /// Página A4 com anotações cruas (como gravadas por um programa qualquer): `(id, subtipo, F)`; id null = sem /NM.
    private static byte[] ComAnotacoes(params (string? Id, PdfName Subtipo, int? F)[] anotacoes)
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var page = doc.AddNewPage(PageSize.A4);
            float y = 50;
            foreach (var (id, subtipo, f) in anotacoes)
            {
                var r = new Rectangle(100, y, 50, 20); y += 30;
                PdfAnnotation a = subtipo.Equals(PdfName.Square) ? new PdfSquareAnnotation(r)
                    : subtipo.Equals(PdfName.FreeText) ? new PdfFreeTextAnnotation(r, new PdfString("x"))
                    : subtipo.Equals(PdfName.Link) ? new PdfLinkAnnotation(r)
                    : subtipo.Equals(PdfName.Text) ? new PdfTextAnnotation(r)
                    : throw new ArgumentException(subtipo.ToString());
                if (id is not null) a.SetName(new PdfString(id));
                if (f is { } v) a.SetFlags(v);
                page.AddAnnotation(a);
            }
        }
        return ms.ToArray();
    }

    [Fact] // o caso de campo: caixas brancas (/Square /IC branco) e FreeText de um mPDF antigo, sem /F
    public void Reparo_AnotacoesDoMpdfAntigo_GanhamPrint_ERestoIgual()
    {
        var pdf = Page(0, false);
        var branca = new AnnotationData
        {
            Kind = AnnotationKind.Rectangle, PageIndex = 0, LeftPt = 100, BottomPt = 100, RightPt = 300, TopPt = 150,
            FillArgb = 0xFFFFFFFF, ColorArgb = null,
        };
        pdf = Ed.AddAnnotation(pdf, branca);                                                    // Id gerado ("N")
        pdf = Ed.AddAnnotation(pdf, branca with { Id = Guid.NewGuid().ToString(), BottomPt = 200, TopPt = 250 }); // colar ("D")
        pdf = Ed.AddAnnotation(pdf, AnnotationRotationPinTests.Kinds().Single(k => k.Id == "ft") with { Id = null });
        var antigo = SemF(pdf);
        Assert.All(Ed.ReadAnnotations(antigo), a => Assert.Null(a.Flags));

        var reparado = Ed.RepararImpressaoDasAnotacoes(antigo);

        Assert.NotNull(reparado);
        var antes = Ed.ReadAnnotations(antigo);
        var depois = Ed.ReadAnnotations(reparado!);
        Assert.Equal(3, depois.Count);
        Assert.All(depois, a => Assert.Equal(PdfAnnotation.PRINT, a.Flags));
        // nada além do /F muda (o que o App lê/seleciona/move)
        Assert.Equal(antes.Select(a => a with { Flags = PdfAnnotation.PRINT, InkStrokes = null, Quads = null }),
            depois.Select(a => a with { InkStrokes = null, Quads = null }));

        Assert.Null(Ed.RepararImpressaoDasAnotacoes(reparado!)); // idempotente
    }

    [Fact] // os 10 kinds criados por um mPDF antigo (sem /F): todos reparados
    public void Reparo_TodosOsKinds()
    {
        var pdf = Page(0, false);
        foreach (var a in AnnotationRotationPinTests.Kinds()) pdf = Ed.AddAnnotation(pdf, a with { Id = null });
        var reparado = Ed.RepararImpressaoDasAnotacoes(SemF(pdf));
        Assert.NotNull(reparado);
        var lidas = Ed.ReadAnnotations(reparado!);
        Assert.Equal(10, lidas.Count);
        Assert.All(lidas, a => Assert.Equal(PdfAnnotation.PRINT, a.Flags));
    }

    [Fact] // nunca toca: /F existente (inclusive 0), /NM de outro formato, sem /NM, subtipo que o mPDF não grava
    public void Reparo_DeixaEmPazOQueNaoEDoMpdfAntigo()
    {
        var pdf = ComAnotacoes(
            (IdN, PdfName.Square, 0),                                       // GUID mas /F 0 explícito
            ("11111111111111111111111111111111", PdfName.Square, PdfAnnotation.HIDDEN), // GUID mas /F de outro
            ("anotacao-de-outro-programa", PdfName.Square, null),           // /NM de outro formato
            ("0123456789ABCDEF0123456789ABCDEF", PdfName.Square, null),     // maiúsculas: o mPDF nunca grava
            ("0123456789abcdef0123456789abcde", PdfName.Square, null),      // 31 dígitos
            ("{01234567-89ab-cdef-0123-456789abcdef}", PdfName.Square, null), // GUID "B"
            (null, PdfName.Square, null),                                   // sem /NM
            ("22222222222222222222222222222222", PdfName.Link, null));      // subtipo que o mPDF não cria
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(pdf));
    }

    [Fact] // só as do mPDF mudam num documento misto; as outras saem como entraram
    public void Reparo_DocumentoMisto_SoAsDoMpdf()
    {
        var pdf = ComAnotacoes(
            (IdN, PdfName.Square, null), (IdD, PdfName.FreeText, null), ("33333333333333333333333333333333", PdfName.Text, null),
            ("outro", PdfName.Square, null), (null, PdfName.Text, null), ("44444444444444444444444444444444", PdfName.Square, 0));
        var reparado = Ed.RepararImpressaoDasAnotacoes(pdf);
        Assert.NotNull(reparado);
        Assert.Equal(PdfAnnotation.PRINT, F(reparado!, IdN));
        Assert.Equal(PdfAnnotation.PRINT, F(reparado!, IdD));
        Assert.Equal(PdfAnnotation.PRINT, F(reparado!, "33333333333333333333333333333333"));
        Assert.Null(F(reparado!, "outro"));
        Assert.Equal(0, F(reparado!, "44444444444444444444444444444444"));
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(reparado!)));
        var semNome = doc.GetPage(1).GetAnnotations().Single(a => a.GetName() is null);
        Assert.Null(semNome.GetPdfObject().GetAsNumber(PdfName.F));
    }

    [Fact] // nada a fazer = null (sem reescrever)
    public void Reparo_NadaAFazer_Null()
    {
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(Page(0, false)));
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(Fixtures.Anotada())); // /NM "anotacao-fixture-1"
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(Ed.AddAnnotation(Page(0, false), Kind("rc")))); // já tem /F 4
    }

    [Fact] // documento ASSINADO: reescrever invalidaria a assinatura — não mexe (null), mesmo com anotação de mPDF antigo
    public void Reparo_DocumentoAssinado_Null()
    {
        using var o = new MemoryStream();
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(Fixtures.Carimbo())), new PdfWriter(o),
                   new StampingProperties().UseAppendMode()))
        {
            var sq = new PdfSquareAnnotation(new Rectangle(100, 100, 100, 50));
            sq.SetName(new PdfString(IdN));
            sq.SetInteriorColor(new float[] { 1, 1, 1 });
            doc.GetPage(1).AddAnnotation(sq);
        }
        Assert.True(Ed.HasSignatures(o.ToArray()));
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(o.ToArray()));
    }

    [Theory] // /Perms no catálogo (direitos de uso UR/UR3, DocMDP): a reescrita os quebraria — não mexe (null)
    [InlineData("UR3")]
    [InlineData("UR")]
    [InlineData("DocMDP")]
    public void Reparo_CatalogoComPerms_Null(string chave)
    {
        var pdf = ComAnotacoes((IdN, PdfName.Square, null));
        Assert.NotNull(Ed.RepararImpressaoDasAnotacoes(pdf)); // controle: sem /Perms seria reparado
        using var o = new MemoryStream();
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(o)))
        {
            var perms = new PdfDictionary();
            perms.Put(new PdfName(chave), new PdfDictionary());
            doc.GetCatalog().Put(PdfName.Perms, perms);
        }
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(o.ToArray()));
    }

    [Fact] // /NM que não é string (malformado) e /F não numérico: ignorados, sem lançar
    public void Reparo_Malformado_NaoLanca()
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var page = doc.AddNewPage(PageSize.A4);
            var a = new PdfSquareAnnotation(new Rectangle(100, 100, 50, 50));
            a.GetPdfObject().Put(PdfName.NM, new PdfNumber(7));
            page.AddAnnotation(a);
            var b = new PdfSquareAnnotation(new Rectangle(200, 100, 50, 50));
            b.SetName(new PdfString(IdN));
            b.GetPdfObject().Put(PdfName.F, new PdfString("x"));
            page.AddAnnotation(b);
        }
        Assert.Null(Ed.RepararImpressaoDasAnotacoes(ms.ToArray()));
    }

    [Fact] // senha de proprietário: mesmo canal das outras operações que reescrevem
    public void Reparo_PdfComSenha_PdfPasswordRequiredException()
    {
        using var ms = new MemoryStream();
        var props = new WriterProperties().SetStandardEncryption(
            null, System.Text.Encoding.ASCII.GetBytes("dono"), EncryptionConstants.ALLOW_PRINTING, EncryptionConstants.ENCRYPTION_AES_128);
        using (var doc = new PdfDocument(new PdfWriter(ms, props)))
        {
            var sq = new PdfSquareAnnotation(new Rectangle(100, 100, 50, 50));
            sq.SetName(new PdfString(IdN));
            doc.AddNewPage(PageSize.A4).AddAnnotation(sq);
        }
        Assert.Throws<PdfPasswordRequiredException>(() => Ed.RepararImpressaoDasAnotacoes(ms.ToArray()));
    }
}
