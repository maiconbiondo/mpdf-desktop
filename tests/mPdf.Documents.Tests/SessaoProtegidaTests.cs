using System.Text;
using mPdf.Documents;

namespace mPdf.Documents.Tests;

/// `DocumentSession` sobre PDF com senha (v2.24) — com um "proteger" falso (prefixo) para isolar a sessão da criptografia.
public class SessaoProtegidaTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-protegida-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly byte[] Original = Encoding.ASCII.GetBytes("ORIGINAL-CIFRADO");
    private static byte[] Falso(byte[] b) => [.. "CIFRADO:"u8, .. b];

    private DocumentSession Abrir(string nome, long ram = DocumentSession.DefaultMaxUndoRamBytes)
    {
        string p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, Original);
        return DocumentSession.AbrirProtegido(p, Fixtures.A4(), new ProtecaoDaSessao(Original, [1], Falso), ram);
    }

    [Fact]
    public void SalvarComo_SemAlteracao_GravaOOriginal()
    {
        using var s = Abrir("a.pdf");
        string destino = Path.Combine(_dir, "copia.pdf");
        s.SaveAs(destino);
        Assert.Equal(Original, File.ReadAllBytes(destino));
        Assert.False(s.IsDirty);
    }

    [Fact]
    public void Salvar_ComAlteracao_GravaProtegido_NuncaEmClaro()
    {
        using var s = Abrir("b.pdf");
        byte[] editado = [.. Fixtures.A4(), .. "\n%editado"u8];
        Assert.True(s.TryBeginEdit());
        s.ApplyEdit(editado);
        s.EndEdit();
        Assert.True(s.IsDirty);
        s.Save(new AppConfig(Path.Combine(_dir, "cfg")));
        Assert.Equal(Falso(editado), File.ReadAllBytes(s.FilePath));
        Assert.Equal(Original, File.ReadAllBytes(s.FilePath + ".bak"));
        Assert.False(s.IsDirty);
        Assert.Equal(editado, s.Snapshot);
    }

    [Fact]
    public void ComProtecao_SoAlteraDocumentoComSenha()
    {
        using var s = Abrir("c.pdf");
        Assert.Equal(Falso([7]), s.ComProtecao([7]));
        string p = Path.Combine(_dir, "comum.pdf");
        File.WriteAllBytes(p, Fixtures.A4());
        using var comum = DocumentSession.Open(p);
        Assert.Equal(new byte[] { 7 }, comum.ComProtecao([7]));
        Assert.Null(comum.Protecao);
    }

    [Theory] // o desfazer que transborda para %TEMP% não leva o conteúdo destravado em claro
    [InlineData(true)]
    [InlineData(false)]
    public void Desfazer_EmDisco_CifradoSoQuandoPedido(bool cifrar)
    {
        string pasta = Path.Combine(_dir, "undo-" + cifrar);
        using var pilha = new SnapshotStack(1, pasta, long.MaxValue, long.MaxValue, cifrar);
        byte[] segredo = Encoding.ASCII.GetBytes("conteudo sigiloso da pagina um");
        pilha.Push(segredo);
        pilha.Push([2]);
        string arquivo = Assert.Single(Directory.GetFiles(pasta));
        Assert.Equal(!cifrar, Encoding.Latin1.GetString(File.ReadAllBytes(arquivo)).Contains("sigiloso"));
        Assert.Equal(new byte[] { 2 }, pilha.Undo([3]));
        Assert.Equal(segredo, pilha.Undo([2]));
    }
}
