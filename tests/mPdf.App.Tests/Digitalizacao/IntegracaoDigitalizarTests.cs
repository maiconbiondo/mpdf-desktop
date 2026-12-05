using System.IO;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Signing;
using Xunit;

namespace mPdf.App.Tests.Digitalizacao;

/// Diálogo de digitalização FAKE: devolve um resultado fixo (ou null = cancelado) e anota as chamadas. `durante`
/// roda DENTRO da chamada — é o "enquanto o diálogo está aberto" dos testes de reentrância.
internal sealed class DigitalizarFixo(ResultadoDigitalizacao? resultado, Action? durante = null) : IDigitalizarDialogService
{
    public int Chamadas { get; private set; }
    public List<AppConfig?> Configs { get; } = [];

    public ResultadoDigitalizacao? Digitalizar(AppConfig? config)
    {
        Chamadas++;
        Configs.Add(config);
        durante?.Invoke();
        return resultado;
    }
}

file sealed class DialogoQueAnota(string? salvarComo = null) : IFileDialogService
{
    public List<string> SugestoesSalvarComo { get; } = [];
    public string? SalvarComo { get; set; } = salvarComo;
    public string? PickPdfToOpen() => null;
    public string? PickPdfToSaveAs(string currentPath) { SugestoesSalvarComo.Add(currentPath); return SalvarComo; }
    public string? PickImageToImport() => null;
    public string? PickPdfToSave(string suggestedName) => null;
}

file sealed class FecharResponde(CloseConfirmation resposta) : IConfirmCloseService
{
    public List<string> Perguntas { get; } = [];
    public CloseConfirmation Confirm(string documentTitle) { Perguntas.Add(documentTitle); return resposta; }
}

/// Digitalizar (Tarefa 5): integração no app. O resultado do diálogo abre numa aba NOVA, limpa e sem caminho próprio
/// (como uma conversão): título = nome sugerido, "Salvar" sugere a última pasta salva (ou Documentos) + nome.pdf,
/// fechar sem salvar pergunta, nada nos recentes até salvar. Cancelar não abre nada; o comando não reentra.
/// "Inserir páginas -> Digitalizar…" insere na posição do Inserir de arquivo. Diálogo sempre FAKE (sem janela,
/// sem câmera).
public class IntegracaoDigitalizarTests : IDisposable
{
    private const string Nome = "Digitalização 2026-12-04 14h32";
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-dig-int-").FullName;
    private readonly List<string> _erros = [];
    private readonly List<string> _infos = [];
    private RecentFilesStore _recentes = null!;
    private AppConfig _config = null!;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static string Documentos => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    private static ResultadoDigitalizacao Resultado(byte[]? pdf = null) => new(pdf ?? Fixtures.A4(), Nome, 1, true);

    private MainViewModel Vm(IDigitalizarDialogService digitalizar, IFileDialogService? dialogo = null, IConfirmCloseService? fechar = null)
    {
        _recentes = new RecentFilesStore(Path.Combine(_dir, "recentes"));
        _config = new AppConfig(Path.Combine(_dir, "config"));
        return new MainViewModel(dialogo ?? new DialogoQueAnota(), _recentes, _erros.Add, _config,
            fechar ?? new FecharResponde(CloseConfirmation.Cancel),
            stampGallery: new StampGallery(Path.Combine(_dir, "carimbos")),
            notifyInfo: _infos.Add,
            editor: new FakePdfEditor(),
            listSigningCertificates: () => Array.Empty<SigningCertificateInfo>(),
            digitalizarDialog: digitalizar);
    }

    // ---- MainViewModel.Digitalizar -> aba nova ------------------------------------------------------

    // Revisão final I5: o OCR pedido não reconheceu nada — a aba abre e o usuário é avisado (o PDF não é pesquisável).
    [Fact]
    public async Task Digitalizar_OcrFalhou_AbreEAvisa()
    {
        var vm = Vm(new DigitalizarFixo(Resultado() with { OcrAplicado = false, OcrFalhou = true }));
        await vm.DigitalizarCommand.ExecuteAsync(null);
        Assert.Single(vm.Documents);
        Assert.Contains(mPdf.App.Services.DigitalizacaoRapida.ServicoDigitalizacaoRapida.MensagemOcrFalhou, _infos);
    }

    [Fact]
    public async Task Digitalizar_Cancelado_NaoAbreNada()
    {
        var fake = new DigitalizarFixo(null);
        var vm = Vm(fake);

        await vm.DigitalizarCommand.ExecuteAsync(null);

        Assert.Equal(1, fake.Chamadas);
        Assert.Empty(vm.Documents);
        Assert.Null(vm.SelectedDocument);
        Assert.Empty(_erros);
        Assert.Empty(_recentes.Load());
        Assert.False(vm.IsDigitalizando);
        Assert.True(vm.DigitalizarCommand.CanExecute(null));
    }

    [Fact]
    public async Task Digitalizar_Resultado_AbaLimpaSemCaminho_TituloENomeSugerido_SalvarEmDocumentos()
    {
        var fake = new DigitalizarFixo(Resultado());
        var vm = Vm(fake);

        await vm.DigitalizarCommand.ExecuteAsync(null);

        Assert.Empty(_erros);
        Assert.Same(_config, Assert.Single(fake.Configs)); // o diálogo lembra as opções na MESMA config da janela
        var doc = Assert.Single(vm.Documents);
        Assert.Same(doc, vm.SelectedDocument);
        Assert.True(doc.NeedsSaveAs);
        Assert.False(doc.IsDirty);
        Assert.Equal(Nome, doc.NomeExibido);
        Assert.Equal($"{Nome} (não salvo)", doc.Title);
        Assert.Contains($"{Nome} (não salvo) - mPDF", vm.TituloJanela);
        Assert.Null(doc.ArquivoDeOrigem);
        Assert.Equal(Path.Combine(Documentos, Nome + ".pdf"), doc.CaminhoSugeridoParaSalvar);
        // sem caminho próprio: o PDF da aba é um temporário em %TEMP%\mPDF\open-*, varrido como as conversões
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "mPDF", "open-"), doc.Session.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Fixtures.A4(), File.ReadAllBytes(doc.Session.FilePath));
        Assert.False(File.Exists(doc.CaminhoSugeridoParaSalvar));
        Assert.True(vm.SaveCommand.CanExecute(null)); // "Salvar" disponível já limpo (vira Salvar como)
        Assert.Empty(_recentes.Load());                // recentes: nada até salvar
    }

    [Fact]
    public async Task Salvar_SugereNomePdf_DepoisEntraNosRecentes_ELembraAPasta()
    {
        var destinoDir = Directory.CreateDirectory(Path.Combine(_dir, "salvos")).FullName;
        var destino = Path.Combine(destinoDir, "contrato.pdf");
        var dialogo = new DialogoQueAnota(salvarComo: destino);
        var vm = Vm(new DigitalizarFixo(Resultado()), dialogo);
        await vm.DigitalizarCommand.ExecuteAsync(null);
        var doc = vm.Documents.Single();
        var pastaTemp = doc.PastaTemporariaDeConversao;

        await vm.SaveCommand.ExecuteAsync(null); // Ctrl+S numa aba sem caminho = Salvar como

        Assert.Empty(_erros);
        Assert.Equal(Path.Combine(Documentos, Nome + ".pdf"), Assert.Single(dialogo.SugestoesSalvarComo));
        Assert.True(File.Exists(destino));
        Assert.False(doc.NeedsSaveAs);
        Assert.Null(doc.NomeSemArquivo);
        Assert.Equal("contrato.pdf", doc.NomeExibido);
        Assert.Contains(destino, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(destinoDir, _config.UltimaPastaSalvar);
        Assert.False(Directory.Exists(pastaTemp)); // temporário apagado depois do Salvar como

        // a PRÓXIMA digitalização sugere a pasta do último Salvar como
        await vm.DigitalizarCommand.ExecuteAsync(null);
        Assert.Equal(Path.Combine(destinoDir, Nome + ".pdf"), vm.SelectedDocument!.CaminhoSugeridoParaSalvar);
    }

    [Fact]
    public async Task UltimaPastaQueNaoExisteMais_CaiEmDocumentos()
    {
        var vm = Vm(new DigitalizarFixo(Resultado()));
        _config.UltimaPastaSalvar = Path.Combine(_dir, "apagada");

        await vm.DigitalizarCommand.ExecuteAsync(null);

        Assert.Equal(Path.Combine(Documentos, Nome + ".pdf"), vm.SelectedDocument!.CaminhoSugeridoParaSalvar);
    }

    [Fact]
    public async Task FecharSemSalvar_Pergunta_ComoAsConversoes()
    {
        var fechar = new FecharResponde(CloseConfirmation.Cancel);
        var vm = Vm(new DigitalizarFixo(Resultado()), fechar: fechar);
        await vm.DigitalizarCommand.ExecuteAsync(null);
        var doc = vm.Documents.Single();

        vm.CloseDocumentCommand.Execute(doc);

        Assert.Equal([Nome], fechar.Perguntas);
        Assert.Contains(doc, vm.Documents); // Cancelar: a aba fica
    }

    [Fact]
    public async Task FecharDescartando_ApagaOTemporario()
    {
        var vm = Vm(new DigitalizarFixo(Resultado()), fechar: new FecharResponde(CloseConfirmation.Discard));
        await vm.DigitalizarCommand.ExecuteAsync(null);
        var doc = vm.Documents.Single();
        var pasta = doc.PastaTemporariaDeConversao!;

        vm.CloseDocumentCommand.Execute(doc);
        PendingDisposals.WaitAll(TimeSpan.FromSeconds(5));

        Assert.Empty(vm.Documents);
        Assert.False(Directory.Exists(pasta));
        Assert.Empty(_recentes.Load());
    }

    [Fact]
    public async Task EnquantoODialogoEstaAberto_ComandoDesabilitado_ENaoReentra()
    {
        MainViewModel vm = null!;
        bool podiaDuranteODialogo = true, digitalizandoDuranteODialogo = false;
        var fake = new DigitalizarFixo(null, durante: () =>
        {
            podiaDuranteODialogo = vm.DigitalizarCommand.CanExecute(null);
            digitalizandoDuranteODialogo = vm.IsDigitalizando;
            vm.DigitalizarCommand.Execute(null); // 2º clique / atalho com o diálogo aberto
        });
        vm = Vm(fake);

        await vm.DigitalizarCommand.ExecuteAsync(null);

        Assert.False(podiaDuranteODialogo);
        Assert.True(digitalizandoDuranteODialogo);
        Assert.Equal(1, fake.Chamadas); // nunca 2 diálogos
        Assert.True(vm.DigitalizarCommand.CanExecute(null)); // volta a valer depois
    }

    [Fact]
    public async Task PdfInvalido_NotificaEmPtBr_ENaoDeixaAba()
    {
        var vm = Vm(new DigitalizarFixo(Resultado(pdf: [1, 2, 3])));

        await vm.DigitalizarCommand.ExecuteAsync(null);

        Assert.Empty(vm.Documents);
        Assert.Single(_erros);
        Assert.False(vm.IsDigitalizando);
    }

    // ---- Organizador: Inserir páginas -> Digitalizar… ----------------------------------------------

    private static (OrganizerViewModel Vm, FakePdfEditor Fake, DocumentSession Sessao) Organizador(IDigitalizarDialogService digitalizar,
        Func<bool>? canEdit = null, Action<string>? notifyInfo = null, DocumentSession? sessao = null)
    {
        var fake = new FakePdfEditor();
        sessao ??= DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
        var vm = new OrganizerViewModel(sessao, fake, _ => { }, canEdit ?? (() => true), new DialogoQueAnota(), notifyInfo ?? (_ => { }),
            digitalizarDialog: digitalizar);
        return (vm, fake, sessao);
    }

    // Revisão final (Minor 12): outra edição armou o pino enquanto o diálogo estava aberto. Antes a digitalização era
    // descartada em silêncio; agora espera a edição terminar e insere.
    [Fact]
    public async Task InserirDigitalizacao_PinoOcupadoDuranteODialogo_EsperaETerminaInserindo()
    {
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
        var dialogo = new DigitalizarFixo(Resultado(), durante: () =>
        {
            Assert.True(sessao.TryBeginEdit());
            _ = Task.Delay(300).ContinueWith(_ => sessao.EndEdit(), TaskScheduler.Default);
        });
        var infos = new List<string>();
        var (vm, fake, _) = Organizador(dialogo, notifyInfo: infos.Add, sessao: sessao);
        using (sessao) using (vm)
        {
            await vm.InsertScanCommand.ExecuteAsync(null);
            Assert.Equal(1, fake.InsertPagesCallCount);
            Assert.Empty(infos);
            Assert.False(sessao.IsEditInFlight);
        }
    }

    [Fact]
    public async Task InserirDigitalizacao_PinoNuncaLibera_AvisaEmPtBr_EmVezDeSumirComAsPaginas()
    {
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
        var dialogo = new DigitalizarFixo(Resultado(), durante: () => Assert.True(sessao.TryBeginEdit()));
        var infos = new List<string>();
        var (vm, fake, _) = Organizador(dialogo, notifyInfo: infos.Add, sessao: sessao);
        using (sessao) using (vm)
        {
            vm.EsperaDoPinoParaDigitalizacao = TimeSpan.FromMilliseconds(300);
            await vm.InsertScanCommand.ExecuteAsync(null);
            Assert.Equal(0, fake.InsertPagesCallCount);
            Assert.Equal(OrganizerViewModel.MensagemDigitalizacaoNaoInserida, Assert.Single(infos));
            sessao.EndEdit();
        }
    }

    [Fact]
    public async Task InserirDigitalizacao_ComSelecao_EntraLogoAposAUltimaSelecionada_PeloMesmoInsertPages()
    {
        var pdf = Fixtures.A4();
        var (vm, fake, sessao) = Organizador(new DigitalizarFixo(Resultado(pdf)));
        using (sessao) using (vm)
        {
            vm.ToggleSelect(2, ctrl: false);
            vm.ToggleSelect(9, ctrl: true);

            await vm.InsertScanCommand.ExecuteAsync(null);

            Assert.Equal(1, fake.InsertPagesCallCount);
            Assert.Equal(10, fake.LastInsertAtIndex);
            Assert.Equal(pdf, fake.LastInsertSource);
            Assert.True(sessao.CanUndo); // ApplyEdit: entra no desfazer
        }
    }

    [Fact]
    public async Task InserirDigitalizacao_SemSelecao_EntraNoFim()
    {
        var (vm, fake, sessao) = Organizador(new DigitalizarFixo(Resultado()));
        using (sessao) using (vm)
        {
            await vm.InsertScanCommand.ExecuteAsync(null);
            Assert.Equal(30, fake.LastInsertAtIndex);
        }
    }

    [Fact]
    public async Task InserirDigitalizacao_Cancelado_NaoMexeNoDocumento()
    {
        var (vm, fake, sessao) = Organizador(new DigitalizarFixo(null));
        using (sessao) using (vm)
        {
            await vm.InsertScanCommand.ExecuteAsync(null);
            Assert.Equal(0, fake.InsertPagesCallCount);
            Assert.False(sessao.CanUndo);
            Assert.False(sessao.IsEditInFlight);
        }
    }

    [Fact]
    public void InserirDigitalizacao_DesabilitadoSemEdicao_OuComOutraEdicaoEmVoo()
    {
        var (vm, _, sessao) = Organizador(new DigitalizarFixo(Resultado()), canEdit: () => false);
        using (sessao) using (vm) Assert.False(vm.InsertScanCommand.CanExecute(null));

        var (vm2, _, sessao2) = Organizador(new DigitalizarFixo(Resultado()));
        using (sessao2) using (vm2)
        {
            Assert.True(vm2.InsertScanCommand.CanExecute(null));
            Assert.True(sessao2.TryBeginEdit());
            Assert.False(vm2.InsertScanCommand.CanExecute(null));
            sessao2.EndEdit();
            Assert.True(vm2.InsertScanCommand.CanExecute(null));
        }
    }

    [Fact]
    public async Task InserirDigitalizacao_MotorReal_InsereNPaginasNaPosicaoP()
    {
        // 3 folhas digitalizadas (A4) depois da página 5 de um documento de 30: 33 páginas, as novas em 5..7.
        var editor = PdfEditorFactory.Create();
        var tres = editor.MergeDocuments([Fixtures.A4(), Fixtures.A4(), Fixtures.A4()]);
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf"));
        var antes = sessao.PageSizes.ToArray();
        var a4 = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        var tamanhoA4 = a4.PageSizes[0];
        a4.Dispose();
        var vm = new OrganizerViewModel(sessao, editor, _erros.Add, () => true, new DialogoQueAnota(), _ => { },
            digitalizarDialog: new DigitalizarFixo(new ResultadoDigitalizacao(tres, Nome, 3, false)));
        using (sessao) using (vm)
        {
            vm.ToggleSelect(4, ctrl: false); // página 5

            await vm.InsertScanCommand.ExecuteAsync(null);

            Assert.Empty(_erros);
            Assert.Equal(33, sessao.Renderer.PageCount);
            Assert.Equal(33, vm.Pages.Count);
            for (int i = 0; i < 5; i++) Assert.Equal(antes[i], sessao.PageSizes[i]);
            for (int i = 5; i < 8; i++) Assert.Equal(tamanhoA4, sessao.PageSizes[i]);
            for (int i = 8; i < 33; i++) Assert.Equal(antes[i - 3], sessao.PageSizes[i]);
            sessao.Undo();
            Assert.Equal(30, sessao.Renderer.PageCount);
        }
    }
}
