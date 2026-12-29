using System.Text;
using iText.Kernel.Pdf;
using mPdf.Editing;
using mPdf.Rendering;

namespace mPdf.Editing.Tests;

/// PDF com senha para abrir (v2.24): destravar em memória e repor a proteção ao gravar.
public class SenhaDePdfTests
{
    private const int Tudo = -4;
    private const int SoImprimir = EncryptionConstants.ALLOW_PRINTING;

    public static readonly TheoryData<int> Modos = new()
    {
        EncryptionConstants.STANDARD_ENCRYPTION_40, EncryptionConstants.STANDARD_ENCRYPTION_128,
        EncryptionConstants.ENCRYPTION_AES_128, EncryptionConstants.ENCRYPTION_AES_256,
    };

    internal static byte[] Cifrado(byte[]? abrir, byte[]? dono, int permissoes, int modo)
    {
        using var ms = new MemoryStream();
        var wp = new WriterProperties().SetStandardEncryption(abrir, dono, permissoes, modo);
        using (var d = new PdfDocument(new PdfReader(new MemoryStream(Fixtures.A4())), new PdfWriter(ms, wp))) { }
        return ms.ToArray();
    }

    private static byte[] Cifrado(string? abrir, string? dono, int permissoes, int modo) => Cifrado(
        abrir is null ? null : Encoding.UTF8.GetBytes(abrir), dono is null ? null : Encoding.UTF8.GetBytes(dono), permissoes, modo);

    private static int Paginas(byte[] pdf) { using var r = new PdfDocumentRenderer(pdf); return r.PageCount; }

    [Theory, MemberData(nameof(Modos))]
    public void SenhaDeAbertura_Destrava_E_ProtegerRepoeAMesmaSenha(int modo)
    {
        byte[] pdf = Cifrado("abre1", "dono1", Tudo, modo);
        Assert.Throws<ArgumentException>(() => Paginas(pdf)); // o defeito relatado: o app recusava o arquivo
        Assert.True(SenhaDePdf.ExigeSenha(pdf));
        Assert.Null(SenhaDePdf.Destravar(pdf, "errada"));

        var aberto = SenhaDePdf.Destravar(pdf, "abre1");
        Assert.NotNull(aberto);
        Assert.True(aberto.PodeEditar);
        Assert.False(aberto.SenhaDeAberturaDesconhecida);
        Assert.Equal(1, Paginas(aberto.Bytes));
        byte[] editado = PdfEditorFactory.Create().RotatePages(aberto.Bytes, [0], 90);

        byte[] regravado = aberto.Proteger(editado);
        Assert.True(SenhaDePdf.ExigeSenha(regravado));
        Assert.Null(SenhaDePdf.Destravar(regravado, "errada"));
        var denovo = SenhaDePdf.Destravar(regravado, "abre1");
        Assert.NotNull(denovo);
        using var r = new PdfDocumentRenderer(denovo.Bytes);
        Assert.True(r.GetPageSize(0).WidthPt > r.GetPageSize(0).HeightPt); // a edição está lá
    }

    [Theory, MemberData(nameof(Modos))] // autor bloqueou a edição: abre para ler, o motor recusa editar
    public void SenhaDeAbertura_ComRestricoes_SoLeitura(int modo)
    {
        var aberto = SenhaDePdf.Destravar(Cifrado("abre1", "dono1", SoImprimir, modo), "abre1");
        Assert.NotNull(aberto);
        Assert.False(aberto.PodeEditar);
        Assert.Equal(1, Paginas(aberto.Bytes));
        Assert.False(SenhaDePdf.ExigeSenha(aberto.Bytes));
        Assert.Throws<PdfPasswordRequiredException>(() => PdfEditorFactory.Create().RotatePages(aberto.Bytes, [0], 90));
    }

    [Theory, MemberData(nameof(Modos))]
    public void SenhaDePermissoes_LiberaEdicao_E_MantemAsRestricoesAoRegravar(int modo)
    {
        var aberto = SenhaDePdf.Destravar(Cifrado("abre1", "dono1", SoImprimir, modo), "dono1");
        Assert.NotNull(aberto);
        Assert.True(aberto.PodeEditar);
        byte[] regravado = aberto.Proteger(aberto.Bytes);
        Assert.True(SenhaDePdf.Destravar(regravado, "dono1")!.PodeEditar);

        bool aes256 = modo == EncryptionConstants.ENCRYPTION_AES_256;
        Assert.Equal(aes256, aberto.SenhaDeAberturaDesconhecida); // AES-256 não permite descobrir a de abertura
        if (!aes256) Assert.False(SenhaDePdf.Destravar(regravado, "abre1")!.PodeEditar); // as duas senhas seguem valendo
    }

    [Theory] // AES-256 com a MESMA senha nas duas funções (o comum): não é "desconhecida" — prova o hash 2.B
    [InlineData("a")]
    [InlineData("12345678901")]
    [InlineData("çedilha é longa o bastante para cruzar um bloco inteiro do AES")]
    public void Aes256_SenhaUnica_NaoAvisa(string senha)
    {
        byte[] s = Encoding.UTF8.GetBytes(senha);
        Assert.False(SenhaDePdf.Destravar(Cifrado(s, s, Tudo, EncryptionConstants.ENCRYPTION_AES_256), senha)!.SenhaDeAberturaDesconhecida);
    }

    [Theory] // revisão 6 (PDF 2.0, o que o Acrobat atual grava) — a teoria acima sai como revisão 5
    [InlineData("a", "a", false)]
    [InlineData("12345678901", "12345678901", false)]
    [InlineData("çedilha é longa o bastante para cruzar um bloco inteiro do AES", "çedilha é longa o bastante para cruzar um bloco inteiro do AES", false)]
    [InlineData("abre1", "dono1", true)]
    public void Aes256_Revisao6_ReconheceSenhaUnica(string abrir, string dono, bool desconhecida)
    {
        using var ms = new MemoryStream();
        var wp = new WriterProperties().SetPdfVersion(PdfVersion.PDF_2_0).SetStandardEncryption(
            Encoding.UTF8.GetBytes(abrir), Encoding.UTF8.GetBytes(dono), Tudo, EncryptionConstants.ENCRYPTION_AES_256);
        using (var d = new PdfDocument(new PdfWriter(ms, wp))) d.AddNewPage();
        Assert.Equal(desconhecida, SenhaDePdf.Destravar(ms.ToArray(), dono)!.SenhaDeAberturaDesconhecida);
    }

    [Theory] // PDF 2.0: o arquivo regravado tem de reabrir (o iText punha um MAC que ele mesmo não relia)
    [InlineData(Tudo, true)]
    [InlineData(SoImprimir, false)]
    public void Pdf20_RegravaEReabre(int permissoes, bool podeEditar)
    {
        using var ms = new MemoryStream();
        var wp = new WriterProperties().SetPdfVersion(PdfVersion.PDF_2_0).SetStandardEncryption(
            "abre1"u8.ToArray(), "dono1"u8.ToArray(), permissoes, EncryptionConstants.ENCRYPTION_AES_256, macProperties: null);
        using (var d = new PdfDocument(new PdfWriter(ms, wp))) d.AddNewPage();
        var editor = PdfEditorFactory.Create();
        var aberto = SenhaDePdf.Destravar(ms.ToArray(), "abre1")!;
        Assert.Equal(podeEditar, aberto.PodeEditar);
        Assert.False(editor.HasSignatures(aberto.Bytes)); // as leituras da abertura funcionam
        Assert.Empty(editor.ReadFormFields(aberto.Bytes));
        if (!podeEditar) return;
        var denovo = SenhaDePdf.Destravar(aberto.Proteger(editor.RotatePages(aberto.Bytes, [0], 90)), "abre1");
        Assert.NotNull(denovo);
        Assert.Equal(1, Paginas(denovo.Bytes));
    }

    [Fact] // até AES-128 a senha com acento é gravada em Latin-1 por quem segue a norma
    public void SenhaComAcento_Latin1()
    {
        byte[] s = Encoding.Latin1.GetBytes("ação");
        byte[] pdf = Cifrado(s, s, Tudo, EncryptionConstants.ENCRYPTION_AES_128);
        var aberto = SenhaDePdf.Destravar(pdf, "ação");
        Assert.NotNull(aberto);
        Assert.NotNull(SenhaDePdf.Destravar(aberto.Proteger(aberto.Bytes), "ação"));
        Assert.NotNull(SenhaDePdf.Destravar(pdf, aberto.SenhaUsada));
    }

    [Fact]
    public void ExigeSenha_FalsoParaComumRestritoECorrompido()
    {
        Assert.False(SenhaDePdf.ExigeSenha(Fixtures.A4()));
        Assert.False(SenhaDePdf.ExigeSenha(Cifrado(null, "dono1", SoImprimir, EncryptionConstants.ENCRYPTION_AES_128)));
        Assert.False(SenhaDePdf.ExigeSenha(Encoding.ASCII.GetBytes("isto não é um pdf")));
    }
}
