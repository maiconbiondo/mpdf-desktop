using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Signing;
using iText.Kernel.Pdf;

namespace mPdf.App.Tests;

/// Juntar, Inserir páginas e Assinar em lote com PDF que pede senha para abrir (v2.25).
public sealed class JuntarInserirLoteComSenhaTests : IDisposable
{
    private const int Tudo = -4;
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-senha-jil-").FullName;
    private readonly List<string> _erros = [];
    private readonly List<string> _infos = [];
    private readonly List<string> _faixas = [];
    private readonly Dialogos _dialogos = new();
    private readonly Senhas _senhas = new();
    private readonly List<IDisposable> _descartar = [];

    public void Dispose()
    {
        foreach (var d in _descartar) d.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Senhas : ISenhaDePdfDialogService
    {
        public Queue<string?> Respostas { get; } = new();
        public Action? AoPedir { get; set; }
        public List<(string Nome, bool Incorreta)> Pedidos { get; } = [];
        public string? PedirSenha(string nomeDoArquivo, bool incorreta)
        {
            Pedidos.Add((nomeDoArquivo, incorreta));
            AoPedir?.Invoke();
            return Respostas.Dequeue(); // pedido a mais = falha do teste
        }
    }

    private sealed class Dialogos : IFileDialogService
    {
        public string? AbrirArquivo { get; set; }
        public string? Salvar { get; set; }
        public string? PickPdfToOpen() => AbrirArquivo;
        public string? PickPdfToSaveAs(string currentPath) => Salvar;
        public string? PickImageToImport() => null;
        public string? PickPdfToSave(string suggestedName) => Salvar;
    }

    private sealed class Escolha(params string[] arquivos) : IMergeDialogService
    {
        public IReadOnlyList<string>? PickFilesToMerge() => arquivos;
    }

    private sealed class NaoFecha : IConfirmCloseService
    {
        public CloseConfirmation Confirm(string documentTitle) => CloseConfirmation.Cancel;
    }

    private void Respostas(params string?[] r) { foreach (var s in r) _senhas.Respostas.Enqueue(s); }

    private string Livre(byte[] conteudo, string nome)
    {
        string p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, conteudo);
        return p;
    }

    private string Protegido(byte[] conteudo, string nome, string abre, string? dono = null, int permissoes = Tudo,
        int modo = EncryptionConstants.ENCRYPTION_AES_256)
    {
        using var ms = new MemoryStream();
        var wp = new WriterProperties().SetStandardEncryption(Encoding.ASCII.GetBytes(abre), Encoding.ASCII.GetBytes(dono ?? abre), permissoes, modo);
        using (var d = new PdfDocument(new PdfReader(new MemoryStream(conteudo)), new PdfWriter(ms, wp))) { }
        return Livre(ms.ToArray(), nome);
    }

    private static byte[] Assinado() => File.ReadAllBytes(Path.Combine(Fixtures.Root, "fixture-carimbo.pdf"));

    private static int Paginas(byte[] pdf)
    {
        using var d = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        return d.GetNumberOfPages();
    }

    // ---- Juntar ----------------------------------------------------------------------------------------

    private async Task<MainViewModel> Juntar(params string[] arquivos)
    {
        _dialogos.Salvar = Path.Combine(_dir, "unificado.pdf");
        var vm = new MainViewModel(_dialogos, new RecentFilesStore(Path.Combine(_dir, "recentes")), _erros.Add,
            new AppConfig(Path.Combine(_dir, "cfg")) { Autor = "Teste" }, new NaoFecha(), notifyInfo: _infos.Add,
            mergeDialog: new Escolha(arquivos), senhaDePdfDialog: _senhas);
        await vm.MergeCommand.ExecuteAsync(null);
        _descartar.AddRange(vm.Documents);
        return vm;
    }

    [Fact]
    public async Task Juntar_PedeASenha_EOResultadoFicaComASenhaDoPrimeiroProtegido()
    {
        Respostas("errada", "um1", "dois2");
        var vm = await Juntar(Livre(Fixtures.A4(), "a.pdf"), Protegido(Fixtures.A4(), "b.pdf", "um1"),
            Protegido(Fixtures.ThirtyPages(), "c.pdf", "dois2", modo: EncryptionConstants.ENCRYPTION_AES_128));
        Assert.Empty(_erros);
        Assert.Equal([("b.pdf", false), ("b.pdf", true), ("c.pdf", false)], _senhas.Pedidos); // e não pergunta ao abrir o resultado
        byte[] saida = File.ReadAllBytes(_dialogos.Salvar!);
        Assert.True(SenhaDePdf.ExigeSenha(saida));
        Assert.Null(SenhaDePdf.Destravar(saida, "dois2"));
        Assert.Equal(32, Paginas(SenhaDePdf.Destravar(saida, "um1")!.Bytes));
        Assert.Equal(32, Assert.Single(vm.Documents).Session.Renderer.PageCount);
        Assert.Contains("'b.pdf'", Assert.Single(_infos));
    }

    [Fact]
    public async Task Juntar_MesmaSenha_PerguntaUmaVez()
    {
        Respostas("um1");
        await Juntar(Protegido(Fixtures.A4(), "a.pdf", "um1"), Protegido(Fixtures.A4(), "b.pdf", "um1"));
        Assert.Empty(_erros);
        Assert.Single(_senhas.Pedidos);
        Assert.True(File.Exists(_dialogos.Salvar));
    }

    [Fact]
    public async Task Juntar_CancelarASenha_CancelaTudo_SemErro()
    {
        Respostas("um1", null);
        var vm = await Juntar(Protegido(Fixtures.A4(), "a.pdf", "um1"), Protegido(Fixtures.A4(), "b.pdf", "dois2"));
        Assert.Empty(_erros);
        Assert.Empty(_infos);
        Assert.Empty(vm.Documents);
        Assert.False(File.Exists(_dialogos.Salvar));
    }

    [Fact]
    public async Task Juntar_SemSenha_ResultadoSemSenha()
    {
        await Juntar(Livre(Fixtures.A4(), "a.pdf"), Livre(Fixtures.A4(), "b.pdf"));
        Assert.Empty(_erros);
        Assert.Empty(_senhas.Pedidos);
        Assert.Equal(2, Paginas(File.ReadAllBytes(_dialogos.Salvar!)));
        Assert.DoesNotContain("senha", Assert.Single(_infos));
    }

    [Fact] // a senha já digitada abre o 2º, mas só para leitura: pergunta de novo, para caber a de permissões
    public async Task Juntar_EdicaoBloqueada_RecusaNomeandoOArquivo_SalvoComASenhaDoAutor()
    {
        string a = Protegido(Fixtures.A4(), "a.pdf", "um1");
        string b = Protegido(Fixtures.A4(), "b.pdf", "um1", "autor9", EncryptionConstants.ALLOW_PRINTING);
        Respostas("um1", "um1");
        await Juntar(a, b);
        Assert.Contains("'b.pdf'", Assert.Single(_erros));
        Assert.False(File.Exists(_dialogos.Salvar));

        _erros.Clear();
        Respostas("um1", "autor9");
        await Juntar(a, b);
        Assert.Empty(_erros);
        Assert.True(File.Exists(_dialogos.Salvar));
    }

    [Fact]
    public async Task Juntar_AssinadoComSenha_SaiSemAssinatura_ComAviso()
    {
        Respostas("um1");
        await Juntar(Protegido(Assinado(), "a.pdf", "um1"), Livre(Fixtures.A4(), "b.pdf"));
        Assert.Empty(_erros);
        Assert.Contains("NÃO está assinado", Assert.Single(_infos));
        Assert.False(PdfEditorFactory.Create().HasSignatures(SenhaDePdf.Destravar(File.ReadAllBytes(_dialogos.Salvar!), "um1")!.Bytes));
    }

    [Theory] // o 1º é livre e com senha única: sem cuidado, a senha dele daria acesso total às páginas do 2º
    [InlineData(true)]
    [InlineData(false)]
    public async Task Juntar_MantemRestricoesECriptografiaMaisForte_EmQualquerOrdem(bool livrePrimeiro)
    {
        const int semCopiarNemImprimir = EncryptionConstants.ALLOW_MODIFY_CONTENTS | EncryptionConstants.ALLOW_MODIFY_ANNOTATIONS;
        string livre = Protegido(Fixtures.A4(), "livre.pdf", "um1", modo: EncryptionConstants.ENCRYPTION_AES_128);
        string restrito = Protegido(Fixtures.A4(), "restrito.pdf", "dois2", "autor9", semCopiarNemImprimir);
        if (livrePrimeiro) Respostas("um1", "dois2"); else Respostas("dois2", "um1");
        await (livrePrimeiro ? Juntar(livre, restrito) : Juntar(restrito, livre));
        Assert.Empty(_erros);
        var leitor = new PdfReader(new MemoryStream(File.ReadAllBytes(_dialogos.Salvar!)),
            new ReaderProperties().SetPassword(Encoding.ASCII.GetBytes(livrePrimeiro ? "um1" : "dois2")));
        using var d = new PdfDocument(leitor);
        Assert.False(leitor.IsOpenedWithFullPermission());
        Assert.Equal(0, leitor.GetPermissions() & (EncryptionConstants.ALLOW_COPY | EncryptionConstants.ALLOW_PRINTING));
        Assert.Equal(semCopiarNemImprimir, leitor.GetPermissions() & semCopiarNemImprimir);
        Assert.Equal(EncryptionConstants.ENCRYPTION_AES_256, leitor.GetCryptoMode() & 7);
        Assert.Equal(2, d.GetNumberOfPages());
    }

    [Fact]
    public async Task Juntar_ComASenhaDoAutor_AvisaQueADeAberturaDeixaDeValer()
    {
        Respostas("autor9");
        await Juntar(Protegido(Fixtures.A4(), "a.pdf", "um1", "autor9", EncryptionConstants.ALLOW_PRINTING), Livre(Fixtures.A4(), "b.pdf"));
        Assert.Empty(_erros);
        byte[] saida = File.ReadAllBytes(_dialogos.Salvar!);
        Assert.NotNull(SenhaDePdf.Destravar(saida, "autor9"));
        Assert.Null(SenhaDePdf.Destravar(saida, "um1"));
        Assert.Contains("de abertura, não abre", Assert.Single(_infos));
    }

    // ---- Inserir ---------------------------------------------------------------------------------------

    private async Task Inserir(DocumentSession sessao, string origem)
    {
        _descartar.Add(sessao);
        _dialogos.AbrirArquivo = origem;
        var org = new OrganizerViewModel(sessao, PdfEditorFactory.Create(), _erros.Add, () => true, _dialogos, _infos.Add,
            _faixas.Add, senhaDePdfDialog: _senhas);
        await org.InsertCommand.ExecuteAsync(null);
        Assert.False(sessao.IsEditInFlight);
    }

    [Fact]
    public async Task Inserir_PedeASenha_EAvisaQueODocumentoNaoTemSenha()
    {
        Respostas("errada", "um1");
        var sessao = DocumentSession.Open(Livre(Fixtures.A4(), "alvo.pdf"));
        await Inserir(sessao, Protegido(Fixtures.ThirtyPages(), "origem.pdf", "um1"));
        Assert.Empty(_erros);
        Assert.Equal(31, Paginas(sessao.Snapshot));
        Assert.Equal([("origem.pdf", false), ("origem.pdf", true)], _senhas.Pedidos);
        Assert.Equal(OrganizerViewModel.AvisoOrigemComSenha, Assert.Single(_faixas));
    }

    [Fact]
    public async Task Inserir_EmDocumentoComSenha_MantemADele_SemAviso()
    {
        string alvo = Protegido(Fixtures.A4(), "alvo.pdf", "alvo7");
        Respostas("um1");
        var sessao = AberturaComSenha.CriarSessao(alvo, SenhaDePdf.Destravar(File.ReadAllBytes(alvo), "alvo7")!);
        await Inserir(sessao, Protegido(Fixtures.A4(), "origem.pdf", "um1"));
        Assert.Empty(_erros);
        Assert.Empty(_faixas);
        string copia = Path.Combine(_dir, "copia.pdf");
        sessao.ConcluirGravacao(sessao.GravarSalvarComo(copia));
        Assert.Equal(2, Paginas(SenhaDePdf.Destravar(File.ReadAllBytes(copia), "alvo7")!.Bytes));
        Assert.Null(SenhaDePdf.Destravar(File.ReadAllBytes(copia), "um1"));
    }

    [Fact]
    public async Task Inserir_Cancelar_NaoMuda()
    {
        Respostas((string?)null);
        var sessao = DocumentSession.Open(Livre(Fixtures.A4(), "alvo.pdf"));
        await Inserir(sessao, Protegido(Fixtures.A4(), "origem.pdf", "um1"));
        Assert.Empty(_erros);
        Assert.Equal(1, Paginas(sessao.Snapshot));
        Assert.False(sessao.IsDirty);
    }

    // ---- Lote ------------------------------------------------------------------------------------------

    private async Task<(BatchSignViewModel Vm, X509Certificate2 Cert)> Lote(ISigningEngine motor, params string[] arquivos)
    {
        var cert = SignCommandTests.CreateEphemeralRsaCertificate();
        _descartar.Add(cert);
        var vm = new BatchSignViewModel(
            [new SigningCertificateInfo(cert, IsRsa: true, "Teste", IsIcpBrasilPersonal: false, IsIcpBrasilCompany: false)],
            _ => false, () => arquivos, motor, senhaDePdfDialog: _senhas);
        vm.AddFilesCommand.Execute(null);
        vm.SelectedCertificate = vm.Certificates[0];
        await vm.StartCommand.ExecuteAsync(null);
        return (vm, cert);
    }

    [Fact]
    public async Task Lote_PedeTudoAntesDeAssinar_AssinaDeVerdade_CancelarPulaSoAquele()
    {
        string a = Protegido(Fixtures.A4(), "a.pdf", "um1"), b = Protegido(Fixtures.A4(), "b.pdf", "dois2"),
            c = Protegido(Fixtures.A4(), "c.pdf", "um1"), d = Livre(Fixtures.A4(), "d.pdf");
        byte[] antes = File.ReadAllBytes(a);
        Respostas("um1", null);
        var (vm, _) = await Lote(SigningEngineFactory.Create(), a, b, c, d);
        Assert.Equal([("a.pdf", false), ("b.pdf", false)], _senhas.Pedidos);
        Assert.Equal([true, false, true, true], vm.Results.Select(r => r.Succeeded));
        Assert.Contains("SEM senha", vm.Results[0].Message);
        Assert.Contains("senha", vm.Results[1].Message);
        Assert.Equal("d.pdf assinado", vm.Results[3].Message);
        Assert.Equal(antes, File.ReadAllBytes(a)); // o original continua protegido
        Assert.False(File.Exists(Path.Combine(_dir, "b (assinado).pdf")));
        foreach (var nome in new[] { "a", "c", "d" })
            Assert.True(Assert.Single(SigningEngineFactory.Create().ReadSignatures(File.ReadAllBytes(Path.Combine(_dir, $"{nome} (assinado).pdf")))).IntegrityValid);
    }

    [Fact]
    public async Task Lote_NenhumaPerguntaDepoisQueComecaAAssinar_EBloqueadoNaoRepeteAPergunta()
    {
        var motor = new FakeBatchSigningEngine();
        var assinadosAoPedir = new List<int>();
        _senhas.AoPedir = () => assinadosAoPedir.Add(motor.Requests.Count);
        Respostas("um1", "dois2");
        var (vm, _) = await Lote(motor, Livre(Fixtures.A4(), "a.pdf"), Protegido(Fixtures.A4(), "b.pdf", "um1", "autor9", EncryptionConstants.ALLOW_PRINTING),
            Protegido(Fixtures.A4(), "c.pdf", "um1", "autor9", EncryptionConstants.ALLOW_PRINTING), Protegido(Fixtures.A4(), "d.pdf", "dois2"));
        Assert.Equal([0, 0], assinadosAoPedir); // b e d; c repete a resposta de b
        Assert.Equal([true, false, false, true], vm.Results.Select(r => r.Succeeded));
        Assert.Equal(2, motor.Requests.Count);
        Assert.Contains("'c.pdf'", vm.Results[2].Message);
    }

    [Fact] // assinar a cópia destravada quebraria a assinatura que já existe
    public async Task Lote_JaAssinadoComSenha_EBloqueado_SaoRecusados()
    {
        var motor = new FakeBatchSigningEngine();
        Respostas("um1", "um1");
        var (vm, _) = await Lote(motor, Protegido(Assinado(), "a.pdf", "um1"),
            Protegido(Fixtures.A4(), "b.pdf", "um1", "autor9", EncryptionConstants.ALLOW_PRINTING));
        Assert.Empty(motor.Requests);
        Assert.All(vm.Results, r => Assert.False(r.Succeeded));
        Assert.Contains("já está assinado", vm.Results[0].Message);
        Assert.Contains("bloqueou a edição", vm.Results[1].Message);
        Assert.Equal(BatchSignPhase.Done, vm.Phase);
    }
}
