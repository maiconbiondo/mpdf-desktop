using System.IO;
using System.Text;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Editing;
using mPdf.Signing;
using Xunit;

namespace mPdf.App.Tests;

/// Diálogo de arquivo que ANOTA o caminho sugerido ao "Salvar como" (o FakeDialog dos outros testes não anota).
file sealed class DialogoQueAnota(string? abrir = null, string? salvarComo = null, string? salvar = null) : IFileDialogService
{
    public List<string> SugestoesSalvarComo { get; } = new();
    public string? PickPdfToOpen() => abrir;
    public string? PickPdfToSaveAs(string currentPath) { SugestoesSalvarComo.Add(currentPath); return salvarComo; }
    public string? PickImageToImport() => null;
    public string? PickPdfToSave(string suggestedName) => salvar;
}

file sealed class JuntarFixo(IReadOnlyList<string>? caminhos) : IMergeDialogService
{
    public IReadOnlyList<string>? PickFilesToMerge() => caminhos;
}

file sealed class DividirNunca : ISplitDialogService
{
    public (string Ranges, string DestinationFolder)? PickSplitOptions() => null;
}

file sealed class FecharResponde(CloseConfirmation resposta) : IConfirmCloseService
{
    public List<string> Perguntas { get; } = new();
    public CloseConfirmation Confirm(string documentTitle) { Perguntas.Add(documentTitle); return resposta; }
}

/// Abrir imagens e textos, Task 5 (2026-10-17): integração no App. Abrir (diálogo, recentes, arrastar, argumento) cada
/// tipo convertível -> aba NOVA, LIMPA, sem caminho próprio, com o título do ORIGINAL; "Salvar"/"Salvar como" sugerem
/// MESMA pasta + MESMO nome + .pdf e nunca gravam por cima do original; Juntar/Inserir aceitam todos os tipos; aviso
/// não bloqueante do RTF; tipo não suportado -> pt-BR. FakePdfEditor (as fachadas com o motor real têm testes
/// próprios); arquivos sintéticos em pasta temporária.
public class AbrirConvertidosVmTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-abrir-conv-").FullName;
    private readonly List<string> _erros = new();
    private readonly List<string> _infos = new();
    private RecentFilesStore _recentes = null!;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private MainViewModel Vm(FakePdfEditor editor, IFileDialogService? dialogo = null, IReadOnlyList<string>? juntar = null,
        IConfirmCloseService? fechar = null)
    {
        _recentes = new RecentFilesStore(Path.Combine(_dir, "recentes"));
        return new MainViewModel(dialogo ?? new DialogoQueAnota(), _recentes, _erros.Add,
            new AppConfig(Path.Combine(_dir, "config")),
            fechar ?? new FecharResponde(CloseConfirmation.Cancel),
            stampGallery: new StampGallery(Path.Combine(_dir, "carimbos")),
            notifyInfo: _infos.Add,
            mergeDialog: new JuntarFixo(juntar),
            splitDialog: new DividirNunca(),
            editor: editor,
            listSigningCertificates: () => Array.Empty<SigningCertificateInfo>());
    }

    private string Arquivo(string nome, byte[] conteudo)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, conteudo);
        return p;
    }

    private const string RtfComImagem = @"{\rtf1\ansi antes {\pict\pngblip\picw10\pich10 89504e470d0a1a0a} depois\par}";

    /// Conteúdo mínimo que a fachada de cada tipo aceita (o motor é o fake: o desenho em si não importa aqui).
    private static byte[] Conteudo(string nome) => Path.GetExtension(nome).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" => new byte[] { 0xFF, 0xD8, 0xFF },
        ".svg" => Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>"),
        ".csv" => Encoding.UTF8.GetBytes("nome;valor\nA;1\n"),
        ".rtf" => Encoding.ASCII.GetBytes(@"{\rtf1\ansi Ol\'e1\par}"),
        ".tif" => TiffDeUmQuadro(),
        _ => Encoding.UTF8.GetBytes("olá, mundo"),
    };

    private static byte[] TiffDeUmQuadro()
    {
        var enc = new System.Windows.Media.Imaging.TiffBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
            4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null, new byte[4 * 4 * 3], 12)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    // ---- abrir cada tipo ---------------------------------------------------------------------------

    [Theory]
    [InlineData("foto.jpg")]
    [InlineData("FOTO.PNG")]
    [InlineData("scan.tif")]
    [InlineData("logo.svg")]
    [InlineData("nota.txt")]
    [InlineData("dados.csv")]
    [InlineData("carta.rtf")]
    public async Task OpenPath_CadaTipo_AbaNovaLimpaComTituloDoOriginalESugestaoAoLado(string nome)
    {
        var origem = Arquivo(nome, Conteudo(nome));
        var bytesOriginais = File.ReadAllBytes(origem);
        var vm = Vm(new FakePdfEditor());

        await vm.OpenPath(origem);

        Assert.Empty(_erros);
        var doc = Assert.Single(vm.Documents);
        Assert.Same(doc, vm.SelectedDocument);
        Assert.True(doc.NeedsSaveAs);
        Assert.False(doc.IsDirty);
        Assert.Equal(origem, doc.ArquivoDeOrigem);
        Assert.Equal($"{nome} (não salvo)", doc.Title);
        Assert.Equal(nome, doc.NomeExibido);
        Assert.Equal(Path.Combine(_dir, Path.GetFileNameWithoutExtension(nome) + ".pdf"), doc.CaminhoSugeridoParaSalvar);
        // sem caminho próprio: o PDF da aba é um temporário, nunca na pasta do usuário
        Assert.NotEqual(_dir, Path.GetDirectoryName(doc.Session.FilePath), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFileNameWithoutExtension(nome) + ".pdf", doc.Session.FileName);
        Assert.False(File.Exists(doc.CaminhoSugeridoParaSalvar)); // nada gravado ao lado do original
        Assert.Equal(bytesOriginais, File.ReadAllBytes(origem));   // original intocado
        Assert.True(vm.SaveCommand.CanExecute(null));               // "Salvar" disponível já limpo
        Assert.Contains($"{nome} (não salvo) - mPDF", vm.TituloJanela);
        // recentes guardam o ORIGINAL (reabrir converte de novo), nunca o PDF temporário
        Assert.Contains(origem, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(doc.Session.FilePath, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("foto.jpg", 1, 0, 0, 0, 0)]
    [InlineData("logo.svg", 0, 1, 0, 0, 0)]
    [InlineData("nota.txt", 0, 0, 1, 0, 0)]
    [InlineData("dados.csv", 0, 0, 0, 1, 0)]
    [InlineData("carta.rtf", 0, 0, 0, 0, 1)]
    public async Task OpenPath_CadaTipo_VaiAoConversorCerto(string nome, int img, int svg, int txt, int csv, int rtf)
    {
        var fake = new FakePdfEditor();
        var vm = Vm(fake);
        await vm.OpenPath(Arquivo(nome, Conteudo(nome)));
        Assert.Equal(img, fake.ImageToPdfInputs.Count);
        Assert.Equal(svg, fake.SvgToPdfInputs.Count);
        Assert.Equal(txt, fake.TextoParaPdfInputs.Count);
        Assert.Equal(csv, fake.CsvParaPdfInputs.Count);
        Assert.Equal(rtf, fake.DocumentoFormatadoParaPdfInputs.Count);
    }

    [Fact]
    public async Task OpenRecent_DoOriginal_ConverteDeNovo()
    {
        var origem = Arquivo("nota.txt", Conteudo("nota.txt"));
        var fake = new FakePdfEditor();
        var vm = Vm(fake);
        await vm.OpenPath(origem);
        await vm.OpenRecentCommand.ExecuteAsync(origem);
        Assert.Equal(2, vm.Documents.Count);
        Assert.Equal(2, fake.TextoParaPdfInputs.Count);
    }

    [Fact] // indicador "abrindo" ligado durante a conversão, com o texto de conversão; desliga no fim
    public async Task OpenPath_Convertendo_IndicadorLigadoEnquantoConverte()
    {
        var origem = Arquivo("nota.txt", Conteudo("nota.txt"));
        var vm = Vm(new FakePdfEditor());
        Assert.Equal("Abrindo documento…", vm.TextoAbrindo);

        var abrindo = vm.OpenPath(origem); // roda síncrono até o 1º await (a conversão no pool)
        Assert.True(vm.IsOpening);
        Assert.Equal("Convertendo para PDF…", vm.TextoAbrindo);

        await abrindo;
        Assert.False(vm.IsOpening);
        Assert.Equal("Abrindo documento…", vm.TextoAbrindo);
    }

    [Fact] // a conversão roda FORA da thread chamadora (a UI não congela)
    public async Task OpenPath_Svg_ConverteForaDaThreadChamadora()
    {
        var fake = new FakePdfEditor();
        var vm = Vm(fake);
        int chamadora = Environment.CurrentManagedThreadId;
        await vm.OpenPath(Arquivo("logo.svg", Conteudo("logo.svg")));
        Assert.NotNull(fake.SvgToPdfThreadId);
        Assert.NotEqual(chamadora, fake.SvgToPdfThreadId);
    }

    // ---- erros -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("carta.docx")]
    [InlineData("planilha.XLSX")]
    [InlineData("semextensao")]
    public async Task OpenPath_TipoNaoSuportado_MensagemPtBr_SemAba(string nome)
    {
        var p = Arquivo(nome, new byte[] { 1, 2, 3 });
        var fake = new FakePdfEditor();
        var vm = Vm(fake);

        await vm.OpenPath(p);

        Assert.Empty(vm.Documents);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + ImportacaoDeArquivos.MensagemNaoSuportado(p), Assert.Single(_erros));
        Assert.Contains($"'{nome}' não é um tipo de arquivo que o mPDF abre.", _erros[0]);
    }

    // ---- PDF com extensão desconhecida (Task 6) ----------------------------------------------------

    [Theory] // extensão que o classificador não conhece, mas o conteúdo é PDF -> abre como PDF de verdade (com caminho)
    [InlineData("relatorio.dat")]
    [InlineData("semextensao")]
    [InlineData("baixado.pdf.part")]
    public async Task OpenPath_ExtensaoDesconhecida_ConteudoPdf_AbreComoPdf(string nome)
    {
        var p = Arquivo(nome, Fixtures.A4());
        var vm = Vm(new FakePdfEditor());

        await vm.OpenPath(p);

        Assert.Empty(_erros);
        var doc = Assert.Single(vm.Documents);
        Assert.Equal(p, doc.Session.FilePath, StringComparer.OrdinalIgnoreCase); // o PRÓPRIO arquivo, sem conversão
        Assert.False(doc.NeedsSaveAs);
        Assert.Null(doc.ArquivoDeOrigem);
        Assert.Contains(p, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact] // lixo antes do cabeçalho dentro dos 1024 bytes: o PDFium abre, então o mPDF também
    public async Task OpenPath_ExtensaoDesconhecida_LixoAntesDoCabecalho_Abre()
    {
        var p = Arquivo("anexo.bin", Encoding.ASCII.GetBytes("Content-Type: application/pdf\r\n\r\n").Concat(Fixtures.A4()).ToArray());
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(p);
        Assert.Empty(_erros);
        Assert.Single(vm.Documents);
    }

    [Fact] // reabrir o mesmo PDF de extensão estranha só seleciona a aba (dedupe do PDF comum)
    public async Task OpenPath_ExtensaoDesconhecida_DuasVezes_UmaAba()
    {
        var p = Arquivo("relatorio.dat", Fixtures.A4());
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(p);
        await vm.OpenPath(p);
        Assert.Single(vm.Documents);
    }

    [Fact] // inexistente com extensão desconhecida -> "não foi encontrado" (revisão M14: antes era "tipo não suportado")
    public async Task OpenPath_ExtensaoDesconhecida_Inexistente_NaoEncontrado()
    {
        var p = Path.Combine(_dir, "sumiu.dat");
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(p);
        Assert.Empty(vm.Documents);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + "'sumiu.dat' não foi encontrado.", Assert.Single(_erros));
    }

    [Fact] // arrastar: um PDF de extensão estranha entre os arquivos também abre (não entra no aviso dos ignorados)
    public async Task Arrastar_ExtensaoDesconhecida_ConteudoPdf_Abre()
    {
        var pdfEstranho = Arquivo("relatorio.dat", Fixtures.A4());
        var word = Arquivo("carta.docx", new byte[] { 1 });
        var vm = Vm(new FakePdfEditor());

        await vm.AbrirArrastadosAsync(new[] { pdfEstranho, word });

        Assert.Equal(new[] { "relatorio.dat" }, vm.Documents.Select(d => d.Title));
        Assert.Equal(ImportacaoDeArquivos.MensagemNaoSuportado(word), Assert.Single(_erros));
    }

    [Fact] // argumento de linha de comando / instância única: caminho completo de extensão desconhecida passa SEM ler
           // (revisão M13) — o OpenPath decide depois, fora da UI: PDF abre; outro conteúdo/inexistente -> aviso pt-BR
    public async Task ArgumentoDeLinhaDeComando_ExtensaoDesconhecida_OpenPathDecide()
    {
        var pdf = Arquivo("relatorio.dat", Fixtures.A4());
        var word = Arquivo("carta.docx", new byte[] { 1, 2, 3 });
        Assert.True(App.IsSupportedOpenArgument(pdf));
        Assert.True(App.IsSupportedOpenArgument(word));
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(pdf);
        await vm.OpenPath(word);
        Assert.Equal(["relatorio.dat"], vm.Documents.Select(d => d.Title).ToArray());
        Assert.Equal(MainViewModel.PrefixoErroAbrir + ImportacaoDeArquivos.MensagemNaoSuportado(word), Assert.Single(_erros));
    }

    [Fact] // a mensagem pt-BR da fachada chega ao usuário NOMEANDO o arquivo; original some dos recentes
    public async Task OpenPath_ConversaoFalha_MensagemDaFachada_SemAba_SaiDosRecentes()
    {
        var origem = Arquivo("dados.csv", Conteudo("dados.csv"));
        var fake = new FakePdfEditor { ThrowOnImageToPdf = new PdfEditingException("Não foi possível converter o CSV: o CSV está vazio.") };
        var vm = Vm(fake);
        new RecentFilesStore(Path.Combine(_dir, "recentes")).Add(origem);

        await vm.OpenPath(origem);

        Assert.Empty(vm.Documents);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + "Não foi possível converter 'dados.csv': o CSV está vazio.", Assert.Single(_erros));
        Assert.DoesNotContain(origem, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenPath_ConvertivelInexistente_MensagemPtBrComONome()
    {
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(Path.Combine(_dir, "sumiu.rtf"));
        Assert.Empty(vm.Documents);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + "'sumiu.rtf' não foi encontrado.", Assert.Single(_erros));
    }

    // ---- aviso não bloqueante do RTF ---------------------------------------------------------------

    [Fact]
    public async Task OpenPath_RtfComImagem_AvisoNaoBloqueanteNaAba_FecharDispensa()
    {
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(Arquivo("carta.rtf", Encoding.ASCII.GetBytes(RtfComImagem)));

        var doc = Assert.Single(vm.Documents);
        Assert.Equal("1 imagem(ns)/objeto(s) do RTF 'carta.rtf' não foram incluídos no PDF.", doc.AvisoDeConversao);
        Assert.True(doc.TemAvisoDeConversao);
        Assert.Empty(_infos); // não é MessageBox: é a faixa da aba
        Assert.Empty(_erros);

        doc.FecharAvisoDeConversaoCommand.Execute(null);
        Assert.Null(doc.AvisoDeConversao);
        Assert.False(doc.TemAvisoDeConversao);
    }

    [Fact]
    public async Task OpenPath_RtfSemImagem_SemAviso()
    {
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(Arquivo("carta.rtf", Conteudo("carta.rtf")));
        Assert.Null(Assert.Single(vm.Documents).AvisoDeConversao);
    }

    // ---- salvar ------------------------------------------------------------------------------------

    [Fact] // Salvar como: sugere pasta/nome do original com .pdf; grava lá; original intocado; aba vira o PDF
    public async Task SalvarComo_SugereAoLadoDoOriginal_GravaPdf_OriginalIntocado()
    {
        var origem = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        var destino = Path.Combine(_dir, "foto.pdf");
        var dialogo = new DialogoQueAnota(salvarComo: destino);
        var vm = Vm(new FakePdfEditor { ImageToPdfResult = Fixtures.ThirtyPages() }, dialogo);
        await vm.OpenPath(origem);
        var doc = vm.SelectedDocument!;

        await vm.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(destino, Assert.Single(dialogo.SugestoesSalvarComo));
        Assert.Equal(Fixtures.ThirtyPages(), File.ReadAllBytes(destino));
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, File.ReadAllBytes(origem));
        Assert.Equal(destino, doc.Session.FilePath);
        Assert.False(doc.NeedsSaveAs);
        Assert.Null(doc.ArquivoDeOrigem);
        Assert.Equal("foto.pdf", doc.Title);
        Assert.Equal(destino, doc.CaminhoSugeridoParaSalvar);
        Assert.Contains(destino, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
        Assert.Empty(_erros);
    }

    [Fact] // Salvar (Ctrl+S) numa aba convertida LIMPA vira Salvar como com a mesma sugestão
    public async Task Salvar_AbaConvertidaLimpa_ViraSalvarComoComASugestao()
    {
        var origem = Arquivo("nota.txt", Conteudo("nota.txt"));
        var destino = Path.Combine(_dir, "nota.pdf");
        var dialogo = new DialogoQueAnota(salvarComo: destino);
        var vm = Vm(new FakePdfEditor(), dialogo);
        await vm.OpenPath(origem);

        Assert.True(vm.SaveCommand.CanExecute(null));
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(destino, Assert.Single(dialogo.SugestoesSalvarComo));
        Assert.True(File.Exists(destino));
        Assert.Equal("olá, mundo", File.ReadAllText(origem));
        Assert.False(vm.SaveCommand.CanExecute(null)); // já salvo e limpo
    }

    [Fact] // foto.pdf já existe na pasta: a sugestão continua foto.pdf (o SaveFileDialog pergunta se substitui) e,
    // confirmado no diálogo, é substituído
    public async Task SalvarComo_PdfJaExiste_MesmaSugestao_SubstituiQuandoConfirmado()
    {
        var origem = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        var existente = Arquivo("foto.pdf", Fixtures.A4());
        var dialogo = new DialogoQueAnota(salvarComo: existente);
        var vm = Vm(new FakePdfEditor { ImageToPdfResult = Fixtures.ThirtyPages() }, dialogo);
        await vm.OpenPath(origem);

        await vm.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(existente, Assert.Single(dialogo.SugestoesSalvarComo));
        Assert.Equal(Fixtures.ThirtyPages(), File.ReadAllBytes(existente));
    }

    [Fact] // o usuário escolhe o PRÓPRIO original no Salvar como -> recusado, original intocado, aba segue convertida
    public async Task SalvarComo_PorCimaDoOriginal_Recusado()
    {
        var origem = Arquivo("foto.JPG", Conteudo("foto.jpg"));
        var dialogo = new DialogoQueAnota(salvarComo: origem.ToUpperInvariant());
        var vm = Vm(new FakePdfEditor(), dialogo);
        await vm.OpenPath(origem);
        var doc = vm.SelectedDocument!;

        await vm.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, File.ReadAllBytes(origem));
        Assert.Equal("O PDF não pode ser salvo por cima do arquivo original 'foto.JPG'. Escolha outro nome.", Assert.Single(_erros));
        Assert.True(doc.NeedsSaveAs);
        Assert.Equal(origem, doc.ArquivoDeOrigem);
        Assert.False(doc.Session.IsEditInFlight);
    }

    [Fact] // fechar aba convertida SUJA -> "Salvar" no prompt usa a mesma sugestão; o prompt cita o nome do original
    public async Task FecharSujo_Salvar_UsaASugestaoAoLadoDoOriginal()
    {
        var origem = Arquivo("dados.csv", Conteudo("dados.csv"));
        var destino = Path.Combine(_dir, "dados.pdf");
        var dialogo = new DialogoQueAnota(salvarComo: destino);
        var fechar = new FecharResponde(CloseConfirmation.Save);
        var vm = Vm(new FakePdfEditor(), dialogo, fechar: fechar);
        await vm.OpenPath(origem);
        vm.SelectedDocument!.Session.Apply(Fixtures.ThirtyPages());

        Assert.True(vm.ConfirmCloseAll());

        Assert.Equal("dados.csv", Assert.Single(fechar.Perguntas));
        Assert.Equal(destino, Assert.Single(dialogo.SugestoesSalvarComo));
        Assert.Equal(Fixtures.ThirtyPages(), File.ReadAllBytes(destino));
    }

    [Fact]
    public async Task FecharSujo_SalvarPorCimaDoOriginal_RecusaENaoFecha()
    {
        var origem = Arquivo("nota.txt", Conteudo("nota.txt"));
        var vm = Vm(new FakePdfEditor(), new DialogoQueAnota(salvarComo: origem), fechar: new FecharResponde(CloseConfirmation.Save));
        await vm.OpenPath(origem);
        vm.SelectedDocument!.Session.Apply(Fixtures.ThirtyPages());

        Assert.False(vm.ConfirmCloseAll());
        Assert.Equal("olá, mundo", File.ReadAllText(origem));
    }

    // ---- arrastar e soltar -------------------------------------------------------------------------

    [Fact] // vários arquivos: abre todos os suportados NA ORDEM; um só aviso nomeando o ignorado
    public async Task Arrastar_VariosArquivos_AbreTodosOsSuportadosNaOrdem_AvisaOIgnorado()
    {
        var pdf = Arquivo("doc.pdf", Fixtures.A4());
        var foto = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        var word = Arquivo("carta.docx", new byte[] { 1 });
        var nota = Arquivo("nota.txt", Conteudo("nota.txt"));
        var vm = Vm(new FakePdfEditor());

        await vm.AbrirArrastadosAsync(new[] { pdf, foto, word, nota });

        Assert.Equal(new[] { "doc.pdf", "foto.jpg (não salvo)", "nota.txt (não salvo)" }, vm.Documents.Select(d => d.Title));
        Assert.Equal(ImportacaoDeArquivos.MensagemNaoSuportado(word), Assert.Single(_erros));
    }

    [Fact]
    public async Task Arrastar_SoNaoSuportados_NenhumaAba_AvisoUnicoNomeandoTodos()
    {
        var a = Arquivo("a.docx", new byte[] { 1 });
        var b = Arquivo("b.zip", new byte[] { 1 });
        var vm = Vm(new FakePdfEditor());

        await vm.AbrirArrastadosAsync(new[] { a, b });

        Assert.Empty(vm.Documents);
        var msg = Assert.Single(_erros);
        Assert.StartsWith("2 arquivos não foram abertos porque não são de um tipo que o mPDF abre: 'a.docx', 'b.zip'.", msg);
    }

    [Fact]
    public async Task Arrastar_CadaTipoConvertivel_AbreComoConvertido()
    {
        var caminhos = new[] { "foto.png", "logo.svg", "nota.txt", "dados.csv", "carta.rtf" }.Select(n => Arquivo(n, Conteudo(n))).ToArray();
        var vm = Vm(new FakePdfEditor());
        await vm.AbrirArrastadosAsync(caminhos);
        Assert.Equal(5, vm.Documents.Count);
        Assert.All(vm.Documents, d => Assert.True(d.NeedsSaveAs));
        Assert.Empty(_erros);
    }

    // ---- argumento de linha de comando / instância única -------------------------------------------

    [Theory]
    [InlineData(@"C:\x\a.pdf", true)]
    [InlineData(@"C:\x\a.JPG", true)]
    [InlineData(@"C:\x\a.heic", true)]
    [InlineData(@"C:\x\a.svg", true)]
    [InlineData(@"C:\x\a.svgz", true)]
    [InlineData(@"C:\x\a.txt", true)]
    [InlineData(@"C:\x\a.CSV", true)]
    [InlineData(@"C:\x\a.rtf", true)]
    [InlineData(@"C:\x\a.docx", true)] // revisão M13: caminho completo passa; o OpenPath avisa que o tipo não abre
    [InlineData("/assinar", false)]
    public void ArgumentoDeLinhaDeComando_AceitaOsTiposDoClassificador(string arg, bool esperado) =>
        Assert.Equal(esperado, App.IsSupportedOpenArgument(arg));

    // ---- Juntar ------------------------------------------------------------------------------------

    [Fact] // Juntar aceita todos os tipos, na ordem; cada um no seu conversor; PDF entra cru
    public async Task Juntar_TodosOsTipos_ConverteCadaUmNaOrdem()
    {
        var pdf = Path.Combine(Fixtures.Root, "fixture-a4.pdf");
        var outros = new[] { "foto.jpg", "logo.svg", "nota.txt", "dados.csv", "carta.rtf" }.Select(n => Arquivo(n, Conteudo(n)));
        var lista = new[] { pdf }.Concat(outros).ToArray();
        var fake = new FakePdfEditor { ImageToPdfResult = Fixtures.ThirtyPages() };
        var vm = Vm(fake, juntar: lista);

        await vm.MergeCommand.ExecuteAsync(null);

        Assert.Empty(_erros);
        Assert.Equal(6, fake.LastMergeInputs!.Count);
        Assert.Equal(File.ReadAllBytes(pdf), fake.LastMergeInputs[0]);
        Assert.All(fake.LastMergeInputs.Skip(1), b => Assert.Equal(Fixtures.ThirtyPages(), b));
        Assert.Single(fake.ImageToPdfInputs);
        Assert.Single(fake.SvgToPdfInputs);
        Assert.Single(fake.TextoParaPdfInputs);
        Assert.Single(fake.CsvParaPdfInputs);
        Assert.Single(fake.DocumentoFormatadoParaPdfInputs);
    }

    [Fact] // um arquivo não suportado aborta o Juntar NOMEANDO o arquivo; motor não é chamado
    public async Task Juntar_ArquivoNaoSuportado_NomeiaOArquivo_NaoJunta()
    {
        var pdf = Path.Combine(Fixtures.Root, "fixture-a4.pdf");
        var word = Arquivo("contrato.docx", new byte[] { 1, 2 });
        var fake = new FakePdfEditor();
        var vm = Vm(fake, juntar: new[] { pdf, word });

        await vm.MergeCommand.ExecuteAsync(null);

        Assert.Equal(0, fake.MergeDocumentsCallCount);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + ImportacaoDeArquivos.MensagemNaoSuportado(word), Assert.Single(_erros));
    }

    [Fact] // conversão recusada no Juntar: a mensagem diz QUAL arquivo
    public async Task Juntar_ConversaoFalha_NomeiaOArquivo()
    {
        var pdf = Path.Combine(Fixtures.Root, "fixture-a4.pdf");
        var svg = Arquivo("logo.svg", Conteudo("logo.svg"));
        var fake = new FakePdfEditor { ThrowOnImageToPdf = new PdfEditingException("Não foi possível converter o SVG: o arquivo está corrompido.") };
        var vm = Vm(fake, juntar: new[] { pdf, svg });

        await vm.MergeCommand.ExecuteAsync(null);

        Assert.Equal(0, fake.MergeDocumentsCallCount);
        Assert.Equal(MainViewModel.PrefixoErroAbrir + "Não foi possível converter 'logo.svg': o arquivo está corrompido.", Assert.Single(_erros));
    }

    [Fact] // RTF com imagem no Juntar: o aviso vai junto da confirmação de sucesso
    public async Task Juntar_RtfComImagem_AvisoNaConfirmacao()
    {
        var rtf = Arquivo("carta.rtf", Encoding.ASCII.GetBytes(RtfComImagem));
        var saida = Path.Combine(_dir, "unificado.pdf");
        var vm = Vm(new FakePdfEditor(), new DialogoQueAnota(salvar: saida), juntar: new[] { rtf });

        await vm.MergeCommand.ExecuteAsync(null);

        var info = Assert.Single(_infos);
        Assert.Contains("1 imagem(ns)/objeto(s) do RTF 'carta.rtf' não foram incluídos no PDF.", info);
    }

    // ---- Inserir -----------------------------------------------------------------------------------

    private (OrganizerViewModel Vm, FakePdfEditor Fake, DocumentSession Sessao, List<string> Erros, List<string> Avisos)
        Organizador(string caminhoEscolhido)
    {
        var fake = new FakePdfEditor { ImageToPdfResult = Fixtures.A4() };
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        var erros = new List<string>();
        var avisos = new List<string>();
        var vm = new OrganizerViewModel(sessao, fake, erros.Add, () => true, new DialogoQueAnota(abrir: caminhoEscolhido),
            notifyInfo: _ => { }, avisoNaoBloqueante: avisos.Add);
        return (vm, fake, sessao, erros, avisos);
    }

    [Theory]
    [InlineData("foto.jpg")]
    [InlineData("scan.tif")]
    [InlineData("logo.svg")]
    [InlineData("nota.txt")]
    [InlineData("dados.csv")]
    [InlineData("carta.rtf")]
    public async Task Inserir_CadaTipo_ConverteAntesDeInserir(string nome)
    {
        var (vm, fake, sessao, erros, _) = Organizador(Arquivo(nome, Conteudo(nome)));
        using (sessao) using (vm)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Empty(erros);
            Assert.Equal(1, fake.InsertPagesCallCount);
            Assert.Equal(Fixtures.A4(), fake.LastInsertSource);
        }
    }

    [Fact]
    public async Task Inserir_TipoNaoSuportado_MensagemPtBr_NaoInsere()
    {
        var word = Arquivo("carta.docx", new byte[] { 1 });
        var (vm, fake, sessao, erros, _) = Organizador(word);
        using (sessao) using (vm)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Equal(0, fake.InsertPagesCallCount);
            Assert.Equal(ImportacaoDeArquivos.MensagemNaoSuportado(word), Assert.Single(erros));
            Assert.False(sessao.IsEditInFlight);
        }
    }

    [Fact] // RTF com imagem inserido: aviso pelo canal NÃO bloqueante (a faixa da aba)
    public async Task Inserir_RtfComImagem_AvisoNaoBloqueante()
    {
        var (vm, _, sessao, erros, avisos) = Organizador(Arquivo("carta.rtf", Encoding.ASCII.GetBytes(RtfComImagem)));
        using (sessao) using (vm)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Empty(erros);
            Assert.Equal("1 imagem(ns)/objeto(s) do RTF 'carta.rtf' não foram incluídos no PDF.", Assert.Single(avisos));
        }
    }

    [Fact] // na aba de verdade, o aviso do Inserir vai para a faixa do documento (não um MessageBox)
    public async Task Documento_InserirRtfComImagem_AvisoNaFaixaDoDocumento()
    {
        var rtf = Arquivo("carta.rtf", Encoding.ASCII.GetBytes(RtfComImagem));
        var infos = new List<string>();
        using var doc = new DocumentViewModel(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf")),
            editor: new FakePdfEditor(), config: Fixtures.IsolatedConfig(), notifyError: _ => { }, notifyInfo: infos.Add,
            dialogs: new DialogoQueAnota(abrir: rtf));
        doc.IsOrganizerOpen = true;

        await doc.Organizer!.InsertCommand.ExecuteAsync(null);

        Assert.Equal("1 imagem(ns)/objeto(s) do RTF 'carta.rtf' não foram incluídos no PDF.", doc.AvisoDeConversao);
        Assert.Empty(infos);
        Assert.Equal("fixture-a4.pdf", doc.NomeExibido); // PDF comum: nome e sugestão do próprio arquivo
        Assert.Equal(doc.Session.FilePath, doc.CaminhoSugeridoParaSalvar);
    }

    // =================================================================================================================
    // revisão final (2026-10-18): M1, M2, M9, M12, M13, M14, M17
    // =================================================================================================================

    // ---- M17: aba convertida nunca salva pergunta ao fechar (aba e janela) --------------------------------------

    [Theory]
    [InlineData(CloseConfirmation.Cancel, false)]
    [InlineData(CloseConfirmation.Discard, true)]
    public async Task FecharAbaConvertidaLimpa_Pergunta(CloseConfirmation resposta, bool fecha)
    {
        var origem = Arquivo("dados.csv", Conteudo("dados.csv"));
        var fechar = new FecharResponde(resposta);
        var vm = Vm(new FakePdfEditor(), fechar: fechar);
        await vm.OpenPath(origem);
        var doc = vm.SelectedDocument!;
        Assert.False(doc.IsDirty);

        vm.CloseDocumentCommand.Execute(doc);

        Assert.Equal(["dados.csv"], fechar.Perguntas);
        Assert.Equal(fecha ? 0 : 1, vm.Documents.Count);
    }

    [Fact] // "Salvar" no prompt de uma aba convertida limpa -> Salvar como com a sugestão ao lado do original, e fecha
    public async Task FecharAbaConvertidaLimpa_Salvar_GravaOPdfEFecha()
    {
        var origem = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        var destino = Path.Combine(_dir, "foto.pdf");
        var dialogo = new DialogoQueAnota(salvarComo: destino);
        var vm = Vm(new FakePdfEditor(), dialogo, fechar: new FecharResponde(CloseConfirmation.Save));
        await vm.OpenPath(origem);

        vm.CloseDocumentCommand.Execute(vm.SelectedDocument!);

        Assert.Equal([Path.Combine(_dir, "foto.pdf")], dialogo.SugestoesSalvarComo);
        Assert.True(File.Exists(destino));
        Assert.Empty(vm.Documents);
    }

    [Fact] // fechar a JANELA com uma aba convertida limpa também pergunta; Cancelar impede o fechamento
    public async Task FecharJanela_AbaConvertidaLimpa_Pergunta()
    {
        var fechar = new FecharResponde(CloseConfirmation.Cancel);
        var vm = Vm(new FakePdfEditor(), fechar: fechar);
        await vm.OpenPath(Arquivo("nota.txt", Conteudo("nota.txt")));
        Assert.False(vm.ConfirmCloseAll());
        Assert.Equal(["nota.txt"], fechar.Perguntas);
    }

    [Fact] // PDF comum limpo continua fechando sem perguntar (comportamento antigo)
    public async Task FecharPdfComumLimpo_NaoPergunta()
    {
        var fechar = new FecharResponde(CloseConfirmation.Cancel);
        var vm = Vm(new FakePdfEditor(), fechar: fechar);
        await vm.OpenPath(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        vm.CloseDocumentCommand.Execute(vm.SelectedDocument!);
        Assert.Empty(fechar.Perguntas);
        Assert.Empty(vm.Documents);
    }

    // ---- M9: pasta temporária open-<guid> apagada --------------------------------------------------------------

    [Fact]
    public async Task SalvarComo_ApagaAPastaTemporariaDaConversao()
    {
        var origem = Arquivo("dados.csv", Conteudo("dados.csv"));
        var vm = Vm(new FakePdfEditor(), new DialogoQueAnota(salvarComo: Path.Combine(_dir, "dados.pdf")));
        await vm.OpenPath(origem);
        string pastaTemp = Path.GetDirectoryName(vm.SelectedDocument!.Session.FilePath)!;
        Assert.StartsWith("open-", Path.GetFileName(pastaTemp));
        Assert.True(Directory.Exists(pastaTemp));

        await vm.SaveAsCommand.ExecuteAsync(null);

        Assert.Empty(_erros);
        Assert.False(Directory.Exists(pastaTemp));
    }

    [Fact]
    public async Task FecharAba_ApagaAPastaTemporariaDaConversao()
    {
        var vm = Vm(new FakePdfEditor(), fechar: new FecharResponde(CloseConfirmation.Discard));
        await vm.OpenPath(Arquivo("nota.txt", Conteudo("nota.txt")));
        string pastaTemp = Path.GetDirectoryName(vm.SelectedDocument!.Session.FilePath)!;

        vm.CloseDocumentCommand.Execute(vm.SelectedDocument!);

        Assert.True(PendingDisposals.WaitAll(TimeSpan.FromSeconds(10)));
        Assert.False(Directory.Exists(pastaTemp));
    }

    [Fact] // a conversão gravou o temp mas o PDFium recusou abrir: a pasta não fica para trás
    public async Task AberturaDoConvertidoFalha_PastaTemporariaApagada()
    {
        string nome = $"falha-{Guid.NewGuid():N}";
        var vm = Vm(new FakePdfEditor { ImageToPdfResult = Encoding.ASCII.GetBytes("isto não é um PDF") });
        await vm.OpenPath(Arquivo(nome + ".txt", Conteudo("x.txt")));

        Assert.Empty(vm.Documents);
        Assert.Single(_erros);
        var raiz = Path.Combine(Path.GetTempPath(), "mPDF");
        Assert.Empty(Directory.Exists(raiz)
            ? Directory.GetFiles(raiz, nome + ".pdf", SearchOption.AllDirectories)
            : []);
    }

    [Fact] // a guarda da limpeza nunca apaga pasta fora de %TEMP%\mPDF\open-*
    public void ApagarPastaTemporaria_SoDentroDeOpen()
    {
        var fora = Directory.CreateDirectory(Path.Combine(_dir, "open-nao-apagar")).FullName;
        Assert.False(ConversaoTemporaria.Apagar(fora));
        Assert.True(Directory.Exists(fora));
        Assert.False(ConversaoTemporaria.Apagar(Path.Combine(Path.GetTempPath(), "mPDF")));
        Assert.False(ConversaoTemporaria.Apagar(null));
    }

    // ---- M2: identidade do arquivo, não só a grafia do caminho -------------------------------------------------

    private static class Win32
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern uint GetShortPathName(string lpszLongPath, System.Text.StringBuilder lpszShortPath, uint cchBuffer);
    }

    private async Task SalvarComoPorCima(string origem, string escolhido)
    {
        var vm = Vm(new FakePdfEditor(), new DialogoQueAnota(salvarComo: escolhido));
        await vm.OpenPath(origem);
        var doc = vm.SelectedDocument!;
        await vm.SaveAsCommand.ExecuteAsync(null);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, File.ReadAllBytes(origem));
        Assert.Equal($"O PDF não pode ser salvo por cima do arquivo original '{Path.GetFileName(origem)}'. Escolha outro nome.", Assert.Single(_erros));
        Assert.True(doc.NeedsSaveAs);
    }

    [Fact] // link físico (mklink /H): outro nome, MESMO arquivo -> recusado (antes, File.Replace trocava o original)
    public async Task SalvarComo_PorLinkFisicoDoOriginal_Recusado()
    {
        var origem = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        var link = Path.Combine(_dir, "outro-nome.pdf");
        Assert.True(Win32.CreateHardLink(link, origem, IntPtr.Zero), "não criou o link físico");
        await SalvarComoPorCima(origem, link);
    }

    [Fact] // "..": regressão (já era pego pela comparação de caminho)
    public async Task SalvarComo_PorCimaDoOriginal_ComPontoPonto_Recusado()
    {
        var origem = Arquivo("foto.jpg", Conteudo("foto.jpg"));
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        await SalvarComoPorCima(origem, Path.Combine(_dir, "sub", "..", "foto.jpg"));
    }

    [SkippableFact] // nome 8.3: regressão (só onde o volume gera nomes curtos)
    public async Task SalvarComo_PorCimaDoOriginal_NomeCurto_Recusado()
    {
        var origem = Arquivo("fotografia-longa.jpg", Conteudo("foto.jpg"));
        var sb = new System.Text.StringBuilder(1024);
        Win32.GetShortPathName(origem, sb, (uint)sb.Capacity);
        string curto = sb.ToString();
        Skip.If(curto.Length == 0 || string.Equals(Path.GetFileName(curto), Path.GetFileName(origem), StringComparison.OrdinalIgnoreCase),
            "o volume não gera nomes 8.3");
        await SalvarComoPorCima(origem, curto);
    }

    [Fact] // a identidade em si: mesmo arquivo por link físico; arquivos diferentes; destino inexistente
    public void IdentidadeDeArquivo_Compara()
    {
        var a = Arquivo("a.bin", new byte[] { 1 });
        var b = Arquivo("b.bin", new byte[] { 1 });
        var link = Path.Combine(_dir, "a-link.bin");
        Assert.True(Win32.CreateHardLink(link, a, IntPtr.Zero));
        Assert.True(IdentidadeDeArquivo.MesmoArquivo(a, link));
        Assert.False(IdentidadeDeArquivo.MesmoArquivo(a, b));
        Assert.False(IdentidadeDeArquivo.MesmoArquivo(a, Path.Combine(_dir, "nao-existe.bin")));
    }

    // ---- M1: arrastar aceita qualquer arquivo (a VM decide e avisa) ----------------------------------------------

    [Theory]
    [InlineData(@"C:\x\relatorio.dat")]
    [InlineData(@"C:\x\carta.docx")]
    [InlineData(@"C:\x\semextensao")]
    public void ArrastarPorCima_QualquerArquivo_Copia(string caminho) =>
        Assert.Equal(System.Windows.DragDropEffects.Copy, mPdf.App.Views.ArquivosArrastados.Efeito(
            new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { caminho })));

    [Fact] // arrasto que não é de arquivo: a ponte não decide nada
    public void ArrastarPorCima_Texto_NaoDecide() =>
        Assert.Null(mPdf.App.Views.ArquivosArrastados.Efeito(
            new System.Windows.DataObject(System.Windows.DataFormats.UnicodeText, "olá")));

    // ---- M12: sniff de PDF de extensão desconhecida no Juntar/Inserir; indicador no Inserir ----------------------

    [Fact]
    public async Task Inserir_ExtensaoDesconhecida_ConteudoPdf_Insere()
    {
        var (vm, fake, sessao, erros, _) = Organizador(Arquivo("relatorio.dat", Fixtures.A4()));
        using (sessao) using (vm)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Empty(erros);
            Assert.Equal(1, fake.InsertPagesCallCount);
            Assert.Equal(Fixtures.A4(), fake.LastInsertSource);
        }
    }

    [Fact]
    public async Task Juntar_ExtensaoDesconhecida_ConteudoPdf_EntraCru()
    {
        var pdf = Path.Combine(Fixtures.Root, "fixture-a4.pdf");
        var estranho = Arquivo("relatorio.dat", Fixtures.ThirtyPages());
        var fake = new FakePdfEditor();
        var vm = Vm(fake, juntar: new[] { pdf, estranho });
        await vm.MergeCommand.ExecuteAsync(null);
        Assert.Empty(_erros);
        Assert.Equal(Fixtures.ThirtyPages(), fake.LastMergeInputs![1]);
    }

    [Fact] // Inserir de um tipo convertível acende o indicador "Convertendo para PDF…" (PDF não acende)
    public async Task Inserir_Convertivel_AcendeOIndicadorDeConversao()
    {
        var fake = new FakePdfEditor { ImageToPdfResult = Fixtures.A4() };
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        int abertos = 0, fechados = 0;
        var csv = Arquivo("dados.csv", Conteudo("dados.csv"));
        var dialogo = new DialogoQueAnota(abrir: csv);
        using var vm = new OrganizerViewModel(sessao, fake, _ => { }, () => true, dialogo, notifyInfo: _ => { },
            indicarConversao: () => { abertos++; return new Acao(() => fechados++); });
        using (sessao)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Equal((1, 1), (abertos, fechados));
        }
    }

    [Fact]
    public async Task Inserir_Pdf_NaoAcendeOIndicador()
    {
        var fake = new FakePdfEditor();
        var sessao = DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        int abertos = 0;
        using var vm = new OrganizerViewModel(sessao, fake, _ => { }, () => true,
            new DialogoQueAnota(abrir: Path.Combine(Fixtures.Root, "fixture-a4.pdf")), notifyInfo: _ => { },
            indicarConversao: () => { abertos++; return new Acao(() => { }); });
        using (sessao)
        {
            await vm.InsertCommand.ExecuteAsync(null);
            Assert.Equal(0, abertos);
        }
    }

    [Fact] // a aba aberta pela janela recebe o indicador da janela: liga o "Convertendo para PDF…" da barra de status
    public async Task Aba_IndicadorDeConversao_LigaOIndicadorDaJanela()
    {
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(Path.Combine(Fixtures.Root, "fixture-a4.pdf"));
        var doc = vm.SelectedDocument!;
        Assert.False(vm.IsOpening);
        using (doc.IndicadorDeConversao!())
        {
            Assert.True(vm.IsOpening);
            Assert.Equal("Convertendo para PDF…", vm.TextoAbrindo);
        }
        Assert.False(vm.IsOpening);
    }

    private sealed class Acao(Action aoFechar) : IDisposable { public void Dispose() => aoFechar(); }

    // ---- M13: argumento de linha de comando com extensão desconhecida não lê nada antes da janela ----------------

    [Theory]
    [InlineData(@"C:\x\relatorio.dat", true)]    // caminho completo: OpenPath decide depois (sniff fora da UI)
    [InlineData(@"C:\x\carta.docx", true)]       // idem: OpenPath avisa em pt-BR
    [InlineData(@"\\servidor\pasta\x.dat", true)]
    [InlineData("/assinar", false)]               // verbo, não arquivo
    [InlineData("relativo.dat", false)]
    [InlineData("", false)]
    public void ArgumentoDeLinhaDeComando_ExtensaoDesconhecida_NaoLeONaHora(string arg, bool esperado) =>
        Assert.Equal(esperado, App.IsSupportedOpenArgument(arg));

    [Fact] // compartilhamento inacessível: a decisão é instantânea (nenhum FileStream na thread da UI)
    public void ArgumentoDeLinhaDeComando_RedeInacessivel_Instantaneo()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(App.IsSupportedOpenArgument(@"\\192.0.2.1\inexistente\relatorio.dat")); // TEST-NET-1 (RFC 5737)
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"{sw.Elapsed}");
    }

    // ---- M14: recente apagado com extensão desconhecida -> "não encontrado" -----------------------------------------

    [Fact]
    public async Task OpenPath_ExtensaoDesconhecida_Apagada_NaoEncontrado_SaiDosRecentes()
    {
        var p = Arquivo("relatorio.dat", Fixtures.A4());
        var vm = Vm(new FakePdfEditor());
        await vm.OpenPath(p); // abriu como PDF e entrou nos recentes
        vm.CloseDocumentCommand.Execute(vm.SelectedDocument!);
        File.Delete(p);

        await vm.OpenRecentCommand.ExecuteAsync(p);

        Assert.Equal(MainViewModel.PrefixoErroAbrir + "'relatorio.dat' não foi encontrado.", Assert.Single(_erros));
        Assert.DoesNotContain(p, _recentes.Load(), StringComparer.OrdinalIgnoreCase);
    }
}
