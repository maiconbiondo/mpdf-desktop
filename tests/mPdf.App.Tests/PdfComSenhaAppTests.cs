using System.IO;
using System.Text;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Editing;
using iText.Kernel.Pdf;

namespace mPdf.App.Tests;

/// Abrir, editar, salvar e derivar arquivos de um PDF com senha para abrir (v2.24), pelo `MainViewModel` de verdade.
public sealed class PdfComSenhaAppTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-senha-app-").FullName;
    private readonly List<string> _erros = [];
    private readonly List<string> _infos = [];
    private readonly Dialogos _dialogos = new();
    private readonly Senhas _senhas = new();
    private MainViewModel? _vm;

    public void Dispose()
    {
        foreach (var d in _vm?.Documents.ToList() ?? []) d.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Senhas : ISenhaDePdfDialogService
    {
        public Queue<string?> Respostas { get; } = new();
        public List<(string Nome, bool Incorreta)> Pedidos { get; } = [];
        public string? PedirSenha(string nomeDoArquivo, bool incorreta)
        {
            Pedidos.Add((nomeDoArquivo, incorreta));
            return Respostas.Dequeue(); // pedido a mais = falha do teste
        }
    }

    private sealed class Dialogos : IFileDialogService
    {
        public string? Salvar { get; set; }
        public string? PickPdfToOpen() => null;
        public string? PickPdfToSaveAs(string currentPath) => Salvar;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => Salvar;
    }

    private CloseConfirmation _aoFechar = CloseConfirmation.Cancel;

    private sealed class Fecha(Func<CloseConfirmation> escolha) : IConfirmCloseService
    {
        public CloseConfirmation Confirm(string documentTitle) => escolha();
    }

    private sealed class Divisao(string pasta) : ISplitDialogService
    {
        public (string Ranges, string DestinationFolder)? PickSplitOptions() => ("1-2, 3", pasta);
    }

    private const int Tudo = -4;

    private string Arquivo(byte[] conteudo, string dono, int permissoes, string nome = "protegido.pdf")
    {
        using var ms = new MemoryStream();
        var wp = new WriterProperties().SetStandardEncryption(Encoding.ASCII.GetBytes("abre1"), Encoding.ASCII.GetBytes(dono),
            permissoes, EncryptionConstants.ENCRYPTION_AES_256);
        using (var d = new PdfDocument(new PdfReader(new MemoryStream(conteudo)), new PdfWriter(ms, wp))) { }
        string p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, ms.ToArray());
        return p;
    }

    private async Task<DocumentViewModel?> Abrir(string path, params string?[] respostas)
    {
        foreach (var r in respostas) _senhas.Respostas.Enqueue(r);
        _vm = new MainViewModel(_dialogos, new RecentFilesStore(Path.Combine(_dir, "recentes")), _erros.Add,
            new AppConfig(Path.Combine(_dir, "cfg")) { Autor = "Teste" }, new Fecha(() => _aoFechar), notifyInfo: _infos.Add,
            splitDialog: new Divisao(_dir), senhaDePdfDialog: _senhas);
        await _vm.OpenPath(path);
        return _vm.Documents.SingleOrDefault();
    }

    private static void ProtegidoPor(string path, string senha)
    {
        byte[] b = File.ReadAllBytes(path);
        Assert.True(SenhaDePdf.ExigeSenha(b), $"{Path.GetFileName(path)} foi gravado SEM senha");
        Assert.NotNull(SenhaDePdf.Destravar(b, senha));
    }

    [Fact]
    public async Task SenhaErrada_PerguntaDeNovo_DepoisAbre()
    {
        string p = Arquivo(Fixtures.A4(), "abre1", Tudo);
        var doc = await Abrir(p, "errada", "abre1");
        Assert.Empty(_erros);
        Assert.NotNull(doc);
        Assert.Equal([("protegido.pdf", false), ("protegido.pdf", true)], _senhas.Pedidos);
        Assert.False(doc.IsDirty);
        Assert.True(doc.CanEdit);
        Assert.Null(doc.AvisoDeConversao);
        Assert.Equal([p], _vm!.RecentFiles);
    }

    [Fact]
    public async Task Cancelar_NaoAbre_SemErro_MantemORecente()
    {
        string p = Arquivo(Fixtures.A4(), "abre1", Tudo);
        new RecentFilesStore(Path.Combine(_dir, "recentes")).Add(p);
        Assert.Null(await Abrir(p, (string?)null));
        Assert.Empty(_erros);
        Assert.Equal([p], _vm!.RecentFiles);
        Assert.False(_vm.IsOpening);
    }

    [Fact] // arquivo quebrado continua com o erro de sempre, sem pedir senha
    public async Task Corrompido_NaoPedeSenha()
    {
        string p = Path.Combine(_dir, "ruim.pdf");
        File.WriteAllText(p, "%PDF-1.7 nada");
        Assert.Null(await Abrir(p));
        Assert.Single(_erros);
        Assert.Empty(_senhas.Pedidos);
    }

    [Fact]
    public async Task EditarESalvar_MantemASenha()
    {
        string p = Arquivo(Fixtures.A4(), "abre1", Tudo);
        var doc = (await Abrir(p, "abre1"))!;
        Assert.True(doc.Session.TryBeginEdit());
        doc.Session.ApplyEdit(PdfEditorFactory.Create().RotatePages(doc.Session.Snapshot, [0], 90));
        doc.Session.EndEdit();
        await _vm!.SaveCommand.ExecuteAsync(null);
        Assert.Empty(_erros);
        Assert.False(doc.IsDirty);
        ProtegidoPor(p, "abre1");
        using var d = new PdfDocument(new PdfReader(new MemoryStream(File.ReadAllBytes(p)),
            new ReaderProperties().SetPassword(Encoding.ASCII.GetBytes("abre1"))));
        Assert.Equal(90, d.GetPage(1).GetRotation());
    }

    [Fact] // autor bloqueou a edição: lê, avisa e "Salvar como" copia o arquivo byte a byte
    public async Task Restrito_AbreSoParaLeitura_SalvarComoCopiaOOriginal()
    {
        string p = Arquivo(Fixtures.A4(), "dono1", EncryptionConstants.ALLOW_PRINTING);
        var doc = (await Abrir(p, "abre1"))!;
        Assert.Equal(AberturaComSenha.AvisoSemEdicao, doc.AvisoDeConversao);
        _dialogos.Salvar = Path.Combine(_dir, "copia.pdf");
        await _vm!.SaveAsCommand.ExecuteAsync(null);
        Assert.Empty(_erros);
        Assert.Equal(File.ReadAllBytes(p), File.ReadAllBytes(_dialogos.Salvar));
    }

    [Fact]
    public async Task SenhaDePermissoes_Edita_EAvisaDaTroca()
    {
        var doc = (await Abrir(Arquivo(Fixtures.A4(), "dono1", EncryptionConstants.ALLOW_PRINTING), "dono1"))!;
        Assert.Equal(AberturaComSenha.AvisoSenhaDePermissoes, doc.AvisoDeConversao);
        Assert.NotNull(PdfEditorFactory.Create().RotatePages(doc.Session.Snapshot, [0], 90));
    }

    [Fact]
    public async Task Dividir_PartesMantemASenha()
    {
        await Abrir(Arquivo(Fixtures.ThirtyPages(), "abre1", Tudo), "abre1");
        await _vm!.SplitCommand.ExecuteAsync(null);
        Assert.Empty(_erros);
        ProtegidoPor(Path.Combine(_dir, "protegido (parte 1).pdf"), "abre1");
        ProtegidoPor(Path.Combine(_dir, "protegido (parte 2).pdf"), "abre1");
    }

    [Fact] // assinado + senha: só leitura, e a cópia editável mantém a senha e abre sem perguntar de novo
    public async Task Assinado_CopiaEditavel_MantemASenha_SemPerguntarDeNovo()
    {
        string p = Arquivo(File.ReadAllBytes(Path.Combine(Fixtures.Root, "fixture-carimbo.pdf")), "abre1", Tudo);
        var doc = (await Abrir(p, "abre1"))!;
        Assert.True(doc.IsSignedDocument);
        Assert.False(doc.CanFillForms);
        Assert.False(doc.SignCommand.CanExecute(null)); // assinar de novo invalidaria a 1ª assinatura
        Assert.Equal(AberturaComSenha.AvisoAssinado, doc.AvisoDeConversao);
        await _vm!.EditCopyCommand.ExecuteAsync(null);
        Assert.Empty(_erros);
        Assert.Equal(2, _vm.Documents.Count);
        Assert.Single(_senhas.Pedidos);
        ProtegidoPor(Path.Combine(_dir, "protegido (cópia editável).pdf"), "abre1");
    }

    [Fact] // a senha do autor não sobrevive a uma regravação: avisado já na abertura
    public async Task SenhaDeAbertura_ComOutraDoAutor_Avisa()
    {
        var doc = (await Abrir(Arquivo(Fixtures.A4(), "dono1", Tudo), "abre1"))!;
        Assert.True(doc.SignCommand.CanExecute(null));
        Assert.Equal(AberturaComSenha.AvisoSenhaDoAutor, doc.AvisoDeConversao);
    }

    [Fact]
    public async Task FecharSalvando_MantemASenha()
    {
        string p = Arquivo(Fixtures.A4(), "abre1", Tudo);
        var doc = (await Abrir(p, "abre1"))!;
        byte[] antes = File.ReadAllBytes(p);
        Assert.True(doc.Session.TryBeginEdit());
        doc.Session.ApplyEdit(PdfEditorFactory.Create().RotatePages(doc.Session.Snapshot, [0], 90));
        doc.Session.EndEdit();
        _aoFechar = CloseConfirmation.Save;
        _vm!.CloseDocumentCommand.Execute(doc);
        Assert.Empty(_erros);
        Assert.Empty(_vm.Documents);
        Assert.NotEqual(antes, File.ReadAllBytes(p));
        ProtegidoPor(p, "abre1");
    }

    [Fact] // Imprimir > salvar PDF imposto
    public async Task PdfImposto_MantemASenha()
    {
        var doc = (await Abrir(Arquivo(Fixtures.A4(), "abre1", Tudo), "abre1"))!;
        byte[]? saida = null;
        Exception? falha = null;
        var t = new Thread(() =>
        {
            try
            {
                var d = new mPdf.App.Views.DialogoImpressao(doc.Session, "t", 0, null, listarImpressoras: false);
                var (col, fw, fh) = d.CalcularColocacoesPdf();
                saida = d.GerarPdfImposto(col, fw, fh);
                d.Close();
            }
            catch (Exception ex) { falha = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.Null(falha);
        Assert.NotNull(SenhaDePdf.Destravar(saida!, "abre1"));
        Assert.True(SenhaDePdf.ExigeSenha(saida!));
    }

    private sealed class Impressora : IImpressoraPadrao
    {
        public int Paginas;
        public bool Existe() => true;
        public void Imprimir(DocumentSession session, string titulo) { Paginas = session.Renderer.PageCount; session.Dispose(); }
    }

    [Fact]
    public void ImprimirPeloExplorer_PedeASenha_CancelarNaoImprime()
    {
        string p = Arquivo(Fixtures.A4(), "abre1", Tudo);
        var impressora = new Impressora();
        _senhas.Respostas.Enqueue(null);
        ImpressaoContextoService.ImprimirSilencioso(p, impressora, _erros.Add, _senhas);
        Assert.Equal(0, impressora.Paginas);
        _senhas.Respostas.Enqueue("abre1");
        ImpressaoContextoService.ImprimirSilencioso(p, impressora, _erros.Add, _senhas);
        Assert.Equal(1, impressora.Paginas);
        Assert.Empty(_erros);
    }
}
