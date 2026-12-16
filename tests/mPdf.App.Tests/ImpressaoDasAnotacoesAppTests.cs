using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Signing;

namespace mPdf.App.Tests;

/// Editor REAL com o reparo da flag Print trocado por uma falha (`Falha`, enquanto não-nula) — prova que o reparo nunca
/// impede abrir, gravar nem assinar. `Chamadas` conta as chamadas ao reparo.
public class EditorComReparoQueFalha : DispatchProxy
{
    private IPdfEditor _real = null!;
    public Exception? Falha { get; set; }
    public int Chamadas { get; private set; }

    public static (IPdfEditor Editor, EditorComReparoQueFalha Controle) Criar(Exception? falha)
    {
        var editor = Create<IPdfEditor, EditorComReparoQueFalha>();
        var controle = (EditorComReparoQueFalha)(object)editor;
        controle._real = PdfEditorFactory.Create();
        controle.Falha = falha;
        return (editor, controle);
    }

    protected override object? Invoke(MethodInfo? metodo, object?[]? args)
    {
        if (metodo!.Name == nameof(IPdfEditor.RepararImpressaoDasAnotacoes))
        {
            Chamadas++;
            if (Falha is { } f) throw f;
        }
        try { return metodo.Invoke(_real, args); }
        catch (TargetInvocationException e) { ExceptionDispatchInfo.Capture(e.InnerException!).Throw(); throw; }
    }
}

/// Anotações que IMPRIMEM (bug de campo): arquivos editados por um mPDF até a v2.23 têm anotações sem `/F` — Acrobat e
/// cia. as mostram na tela e as PULAM na impressão. O App repara AO ABRIR (os bytes da sessão trocam sem marcar
/// modificado; Salvar grava o snapshot tal qual) e nos arquivos novos que grava a partir do disco (juntar, dividir,
/// extrair, inserir páginas, cópia editável, assinar em lote). Documento assinado fica intocado; uma falha do reparo
/// nunca impede abrir, gravar ou assinar.
public class ImpressaoDasAnotacoesAppTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-impressao-{Guid.NewGuid():N}");

    public ImpressaoDasAnotacoesAppTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// A4 com uma caixa branca de cobrir (/Square /IC branco) gravada como um mPDF antigo: Id gerado, sem `/F`.
    internal static byte[] CaixaBrancaDeMpdfAntigo(byte[]? basePdf = null)
    {
        var pdf = PdfEditorFactory.Create().AddAnnotation(basePdf ?? Fixtures.A4(), new AnnotationData
        {
            Kind = AnnotationKind.Rectangle, PageIndex = 0, LeftPt = 100, BottomPt = 600, RightPt = 400, TopPt = 700,
            FillArgb = 0xFFFFFFFF, ColorArgb = null,
        });
        return SemF(pdf);
    }

    private static byte[] SemF(byte[] pdf)
    {
        using var o = new MemoryStream();
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)), new PdfWriter(o)))
            for (int p = 1; p <= doc.GetNumberOfPages(); p++)
                foreach (var a in doc.GetPage(p).GetAnnotations()) a.GetPdfObject().Remove(PdfName.F);
        return o.ToArray();
    }

    /// Documento ASSINADO (fixture com assinatura PAdES) com uma caixa de mPDF antigo acrescentada em modo append.
    private static byte[] AssinadoComCaixaAntiga()
    {
        using var o = new MemoryStream();
        using (var doc = new PdfDocument(new PdfReader(new MemoryStream(File.ReadAllBytes(Path.Combine(Fixtures.Root, "fixture-carimbo.pdf")))),
                   new PdfWriter(o), new StampingProperties().UseAppendMode()))
        {
            var sq = new PdfSquareAnnotation(new iText.Kernel.Geom.Rectangle(100, 100, 100, 50));
            sq.SetName(new PdfString(Guid.NewGuid().ToString("N")));
            sq.SetInteriorColor(new float[] { 1, 1, 1 });
            doc.GetPage(1).AddAnnotation(sq);
        }
        return o.ToArray();
    }

    /// `/F` de cada anotação de usuário (widgets fora), página a página.
    private static int?[] Flags(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return Enumerable.Range(1, doc.GetNumberOfPages())
            .SelectMany(p => doc.GetPage(p).GetAnnotations().Where(a => a is not PdfWidgetAnnotation))
            .Select(a => a.GetPdfObject().GetAsNumber(PdfName.F)?.IntValue()).ToArray();
    }

    private static readonly int?[] UmaQueImprime = { PdfAnnotation.PRINT };
    private static readonly int?[] UmaSemF = { null };

    private sealed class Dialogos(string? salvarComo = null, string? salvar = null) : IFileDialogService
    {
        public string? PickPdfToOpen() => null;
        public string? PickPdfToSaveAs(string currentPath) => salvarComo;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => salvar;
    }

    private sealed class NuncaFecha : IConfirmCloseService
    {
        public CloseConfirmation Confirm(string documentTitle) => CloseConfirmation.Cancel;
    }

    private sealed class Juntar(IReadOnlyList<string> caminhos) : IMergeDialogService
    {
        public IReadOnlyList<string>? PickFilesToMerge() => caminhos;
    }

    private sealed class Dividir(string pasta) : ISplitDialogService
    {
        public (string Ranges, string DestinationFolder)? PickSplitOptions() => ("1", pasta);
    }

    private string Arquivo(string nome, byte[] pdf)
    {
        string path = Path.Combine(_dir, nome);
        File.WriteAllBytes(path, pdf);
        return path;
    }

    private MainViewModel Main(List<string> erros, IFileDialogService? dialogos = null, IPdfEditor? editor = null,
        IMergeDialogService? juntar = null, ISplitDialogService? dividir = null) =>
        new(dialogos ?? new Dialogos(), new RecentFilesStore(Path.Combine(_dir, "recentes")), erros.Add,
            new AppConfig(Path.Combine(_dir, "cfg")) { Autor = "Teste" }, new NuncaFecha(),
            notifyInfo: _ => { }, mergeDialog: juntar, splitDialog: dividir, editor: editor);

    private static void Fechar(MainViewModel vm)
    {
        foreach (var d in vm.Documents.ToList()) d.Dispose();
    }

    // ---- ao abrir ---------------------------------------------------------------------------------------

    [Fact] // abrir repara o que aparece (e o que vai ser gravado), sem marcar modificado, sem desfazer, sem tocar o disco
    public async Task Abrir_ReparaOSnapshot_SemMarcarModificado()
    {
        var antigo = CaixaBrancaDeMpdfAntigo();
        string path = Arquivo("original.pdf", antigo);
        var erros = new List<string>();
        var vm = Main(erros);
        try
        {
            await vm.OpenPath(path);

            Assert.Empty(erros);
            var doc = Assert.Single(vm.Documents);
            Assert.Equal(UmaQueImprime, Flags(doc.Session.Snapshot));
            Assert.False(doc.Session.IsDirty);
            Assert.False(doc.Session.CanUndo);
            Assert.False(vm.SaveCommand.CanExecute(null));
            Assert.Equal(antigo, File.ReadAllBytes(path));
        }
        finally { Fechar(vm); }
    }

    [Fact] // Salvar como grava exatamente o snapshot reparado
    public async Task SalvarComo_GravaOsBytesReparados()
    {
        string destino = Path.Combine(_dir, "salvo.pdf");
        string path = Arquivo("original.pdf", CaixaBrancaDeMpdfAntigo());
        var erros = new List<string>();
        var vm = Main(erros, new Dialogos(salvarComo: destino));
        try
        {
            await vm.OpenPath(path);
            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            var gravado = File.ReadAllBytes(destino);
            Assert.Equal(Assert.Single(vm.Documents).Session.Snapshot, gravado);
            Assert.Equal(UmaQueImprime, Flags(gravado));
        }
        finally { Fechar(vm); }
    }

    [Fact] // Salvar depois de editar: grava o snapshot tal qual (a caixa antiga já reparada + a nova)
    public async Task Salvar_DepoisDeEditar_GravaOSnapshot()
    {
        string path = Arquivo("original.pdf", CaixaBrancaDeMpdfAntigo());
        var erros = new List<string>();
        var vm = Main(erros);
        try
        {
            await vm.OpenPath(path);
            var doc = Assert.Single(vm.Documents);
            doc.Session.ApplyEdit(PdfEditorFactory.Create().AddAnnotation(doc.Session.Snapshot, new AnnotationData
            {
                Kind = AnnotationKind.Rectangle, PageIndex = 0, LeftPt = 100, BottomPt = 300, RightPt = 200, TopPt = 400,
                FillArgb = 0xFFFFFFFF,
            }));

            await vm.SaveCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            Assert.Equal(doc.Session.Snapshot, File.ReadAllBytes(path));
            Assert.Equal(new int?[] { PdfAnnotation.PRINT, PdfAnnotation.PRINT }, Flags(File.ReadAllBytes(path)));
            Assert.False(doc.Session.IsDirty);
        }
        finally { Fechar(vm); }
    }

    [Fact] // documento sem anotação do mPDF (a da fixture tem /NM de outro formato): gravado byte a byte igual ao aberto
    public async Task SemAnotacaoDoMpdf_SalvarComo_ByteIdentico()
    {
        var original = File.ReadAllBytes(Path.Combine(Fixtures.Root, "fixture-anotada.pdf"));
        string destino = Path.Combine(_dir, "copia.pdf");
        string path = Arquivo("anotada.pdf", original);
        var erros = new List<string>();
        var vm = Main(erros, new Dialogos(salvarComo: destino));
        try
        {
            await vm.OpenPath(path);
            Assert.Equal(original, Assert.Single(vm.Documents).Session.Snapshot);
            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            Assert.Equal(original, File.ReadAllBytes(destino));
        }
        finally { Fechar(vm); }
    }

    [Fact] // documento ASSINADO: intocado ao abrir; Salvar como grava byte a byte o que abriu (a assinatura continua válida)
    public async Task Assinado_IntocadoAoAbrir_ESalvarComoByteIdentico()
    {
        var assinado = AssinadoComCaixaAntiga();
        string destino = Path.Combine(_dir, "copia-assinada.pdf");
        string path = Arquivo("assinado.pdf", assinado);
        var erros = new List<string>();
        var vm = Main(erros, new Dialogos(salvarComo: destino));
        try
        {
            await vm.OpenPath(path);
            var doc = Assert.Single(vm.Documents);
            Assert.Equal(assinado, doc.Session.Snapshot);
            Assert.False(doc.Session.IsDirty);

            await vm.SaveAsCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            Assert.Equal(assinado, File.ReadAllBytes(destino));
        }
        finally { Fechar(vm); }
    }

    // ---- arquivos novos gravados a partir do disco ------------------------------------------------------

    [Fact] // assinar em lote: os bytes ENTREGUES ao motor já imprimem a caixa
    public async Task AssinarEmLote_ReparaAntesDeAssinar()
    {
        using var cert = SignCommandTests.CreateEphemeralRsaCertificate();
        string f = Arquivo("lote.pdf", CaixaBrancaDeMpdfAntigo());
        var engine = new FakeBatchSigningEngine();
        var vm = new BatchSignViewModel(
            [new SigningCertificateInfo(cert, IsRsa: true, "Teste", IsIcpBrasilPersonal: false, IsIcpBrasilCompany: false)],
            isPathOpen: _ => false, pickFiles: () => [f], signingEngine: engine);
        vm.AddFilesCommand.Execute(null);
        vm.SelectedCertificate = vm.Certificates[0];

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(Assert.Single(vm.Results).Succeeded);
        Assert.Equal(UmaQueImprime, Flags(Assert.Single(engine.Requests).Pdf));
    }

    [Fact] // juntar: o arquivo unificado já sai reparado
    public async Task Juntar_SaidaReparada()
    {
        string a = Arquivo("a.pdf", CaixaBrancaDeMpdfAntigo());
        string b = Arquivo("b.pdf", Fixtures.A4());
        string saida = Path.Combine(_dir, "unificado.pdf");
        var erros = new List<string>();
        var vm = Main(erros, new Dialogos(salvar: saida), juntar: new Juntar([a, b]));
        try
        {
            await vm.MergeCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            Assert.Equal(UmaQueImprime, Flags(File.ReadAllBytes(saida)));
        }
        finally { Fechar(vm); }
    }

    [Fact] // dividir: a parte gravada já sai reparada (a sessão aqui NÃO foi reparada ao abrir: o reparo falhou na abertura)
    public async Task Dividir_SaidaReparada()
    {
        string path = Arquivo("doc.pdf", CaixaBrancaDeMpdfAntigo());
        string pasta = Directory.CreateDirectory(Path.Combine(_dir, "partes")).FullName;
        var (editor, controle) = EditorComReparoQueFalha.Criar(new InvalidOperationException("falha na abertura"));
        var erros = new List<string>();
        var vm = Main(erros, editor: editor, dividir: new Dividir(pasta));
        try
        {
            await vm.OpenPath(path);
            Assert.Equal(UmaSemF, Flags(Assert.Single(vm.Documents).Session.Snapshot));
            controle.Falha = null;

            await vm.SplitCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            Assert.Equal(UmaQueImprime, Flags(File.ReadAllBytes(Assert.Single(Directory.GetFiles(pasta)))));
        }
        finally { Fechar(vm); }
    }

    [Fact] // cópia editável de um assinado: a cópia (sem assinatura) gravada no disco já sai reparada
    public async Task CopiaEditavel_SaidaReparada()
    {
        string path = Arquivo("assinado.pdf", AssinadoComCaixaAntiga());
        var erros = new List<string>();
        var vm = Main(erros);
        try
        {
            await vm.OpenPath(path);
            Assert.True(Assert.Single(vm.Documents).IsSignedDocument);

            await vm.EditCopyCommand.ExecuteAsync(null);

            Assert.Empty(erros);
            string copia = Assert.Single(Directory.GetFiles(_dir, "*(cópia editável).pdf"));
            Assert.Equal(UmaQueImprime, Flags(File.ReadAllBytes(copia)));
        }
        finally { Fechar(vm); }
    }

    [Fact] // organizador: Extrair grava o arquivo novo reparado; Inserir traz as páginas do disco já reparadas
    public async Task Organizador_ExtrairEInserir_Reparados()
    {
        string origem = Arquivo("origem.pdf", CaixaBrancaDeMpdfAntigo());
        string extraido = Path.Combine(_dir, "extraido.pdf");
        string atual = Arquivo("atual.pdf", CaixaBrancaDeMpdfAntigo());
        var erros = new List<string>();
        using var sessao = DocumentSession.Open(atual); // sem o reparo da abertura (só o MainViewModel o faz)
        using var vm = new OrganizerViewModel(sessao, PdfEditorFactory.Create(), erros.Add, () => true,
            new OrganizadorDialogos(abrir: origem, salvar: extraido), notifyInfo: _ => { });
        vm.Pages[0].IsSelected = true;

        await vm.ExtractSelectedCommand.ExecuteAsync(null);
        Assert.Equal(UmaQueImprime, Flags(File.ReadAllBytes(extraido)));

        vm.Pages[0].IsSelected = false;
        await vm.InsertCommand.ExecuteAsync(null);
        Assert.Empty(erros);
        // a página inserida (do disco) entra reparada; a da sessão também (o resultado do Inserir passa pelo reparo)
        Assert.Equal(new int?[] { PdfAnnotation.PRINT, PdfAnnotation.PRINT }, Flags(sessao.Snapshot));
    }

    private sealed class OrganizadorDialogos(string abrir, string salvar) : IFileDialogService
    {
        public string? PickPdfToOpen() => abrir;
        public string? PickPdfToSaveAs(string currentPath) => null;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => salvar;
    }

    // ---- uma falha do reparo nunca bloqueia ---------------------------------------------------------------

    public static IEnumerable<object[]> Falhas() => new[]
    {
        new object[] { new InvalidOperationException("falha qualquer") },
        new object[] { new IOException("falha de E/S") },
    };

    [Theory, MemberData(nameof(Falhas))] // abrir funciona: o documento abre como está
    public async Task ReparoFalha_AbrirFunciona(Exception falha)
    {
        var antigo = CaixaBrancaDeMpdfAntigo();
        string path = Arquivo("original.pdf", antigo);
        var (editor, controle) = EditorComReparoQueFalha.Criar(falha);
        var erros = new List<string>();
        var vm = Main(erros, editor: editor);
        try
        {
            await vm.OpenPath(path);

            Assert.Empty(erros);
            Assert.True(controle.Chamadas > 0);
            var doc = Assert.Single(vm.Documents);
            Assert.Equal(antigo, doc.Session.Snapshot);
            Assert.False(doc.Session.IsDirty);
        }
        finally { Fechar(vm); }
    }

    [Theory, MemberData(nameof(Falhas))] // assinar em lote: assina o arquivo como está
    public async Task ReparoFalha_AssinarEmLoteAssinaComoEsta(Exception falha)
    {
        using var cert = SignCommandTests.CreateEphemeralRsaCertificate();
        var antigo = CaixaBrancaDeMpdfAntigo();
        string f = Arquivo("lote.pdf", antigo);
        var (editor, controle) = EditorComReparoQueFalha.Criar(falha);
        var engine = new FakeBatchSigningEngine();
        var vm = new BatchSignViewModel(
            [new SigningCertificateInfo(cert, IsRsa: true, "Teste", IsIcpBrasilPersonal: false, IsIcpBrasilCompany: false)],
            isPathOpen: _ => false, pickFiles: () => [f], signingEngine: engine, editor: editor);
        vm.AddFilesCommand.Execute(null);
        vm.SelectedCertificate = vm.Certificates[0];

        await vm.StartCommand.ExecuteAsync(null);

        Assert.True(controle.Chamadas > 0);
        Assert.True(Assert.Single(vm.Results).Succeeded);
        Assert.Equal(antigo, Assert.Single(engine.Requests).Pdf);
    }

    [Theory, MemberData(nameof(Falhas))] // juntar e dividir: gravam a saída como está
    public async Task ReparoFalha_JuntarEDividirGravam(Exception falha)
    {
        string a = Arquivo("a.pdf", CaixaBrancaDeMpdfAntigo());
        string b = Arquivo("b.pdf", Fixtures.A4());
        string saida = Path.Combine(_dir, "unificado.pdf");
        string pasta = Directory.CreateDirectory(Path.Combine(_dir, "partes")).FullName;
        var (editor, controle) = EditorComReparoQueFalha.Criar(falha);
        var erros = new List<string>();
        var vm = Main(erros, new Dialogos(salvar: saida), editor, new Juntar([a, b]), new Dividir(pasta));
        try
        {
            await vm.MergeCommand.ExecuteAsync(null); // abre o unificado numa aba (o reparo também falha lá)
            Assert.Empty(erros);
            Assert.Equal(UmaSemF, Flags(File.ReadAllBytes(saida)));

            await vm.SplitCommand.ExecuteAsync(null);
            Assert.Empty(erros);
            Assert.Equal(UmaSemF, Flags(File.ReadAllBytes(Assert.Single(Directory.GetFiles(pasta)))));
            Assert.True(controle.Chamadas >= 3);
        }
        finally { Fechar(vm); }
    }
}
