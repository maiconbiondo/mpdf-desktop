using System.Text;
using iText.Bouncycastle.X509;
using iText.Commons.Bouncycastle.Cert;
using iText.Kernel.Pdf;
using iText.Signatures;
using mPdf.Editing;

namespace mPdf.Signing.Tests;

/// PDF com senha E assinado (v2.24): a assinatura cobre os bytes CIFRADOS — conferida no original com a senha.
public class AssinaturaEmPdfComSenhaTests
{
    private static readonly byte[] Senha = Encoding.ASCII.GetBytes("usuario123");
    private static readonly byte[] Dono = Encoding.ASCII.GetBytes("dono123");

    private static byte[] AssinadoComSenha()
    {
        using var cert = TestCertificateFactory.CreateSelfSigned();
        IX509Certificate[] cadeia = [new X509CertificateBC(new Org.BouncyCastle.X509.X509Certificate(cert.RawData))];
        using var saida = new MemoryStream();
        var leitor = new PdfReader(new MemoryStream(Fixtures.PasswordProtected()), new ReaderProperties().SetPassword(Dono));
        var assinador = new PdfPadesSigner(leitor, saida);
        assinador.SetStampingProperties(new StampingProperties().UseAppendMode());
        assinador.SignWithBaselineBProfile(new SignerProperties().SetFieldName("a1"), cadeia, new X509Certificate2Signature(cert));
        return saida.ToArray();
    }

    [Fact]
    public void ComASenha_LeDoOriginal_Integra()
    {
        byte[] pdf = AssinadoComSenha();
        var info = Assert.Single(SigningEngineFactory.Create().ReadSignatures(pdf, Senha));
        Assert.True(info.IntegrityValid);
        Assert.True(info.CoversWholeDocument);
    }

    [Fact] // por que não ler do snapshot destravado: a cópia não serve para conferir a assinatura
    public void NoDestravado_NaoDaParaConferir()
    {
        var aberto = SenhaDePdf.Destravar(AssinadoComSenha(), Dono)!;
        Assert.True(PdfEditorFactory.Create().HasSignatures(aberto.Bytes)); // o app ainda sabe que é assinado
        Assert.Throws<PdfSigningException>(() => SigningEngineFactory.Create().ReadSignatures(aberto.Bytes));
    }

    [Fact]
    public void SenhaErrada_ExcecaoTipada() =>
        Assert.Throws<PdfPasswordRequiredException>(() => SigningEngineFactory.Create().ReadSignatures(AssinadoComSenha(), [1, 2]));
}
