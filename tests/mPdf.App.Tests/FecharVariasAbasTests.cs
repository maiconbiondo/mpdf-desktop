using System.IO;
using System.Text;
using System.Windows;
using mPdf.App.Services;
using mPdf.App.ViewModels;
using mPdf.Documents;
using mPdf.Signing;
using Xunit;

namespace mPdf.App.Tests;

/// "Salvar como" com uma fila de respostas (null = o usuário cancelou o diálogo) — anota cada sugestão, na ordem.
internal sealed class SalvarComoEmFila(params string?[] respostas) : IFileDialogService
{
    private readonly Queue<string?> _fila = new(respostas);
    public List<string> Sugestoes { get; } = new();
    public string? PickPdfToOpen() => null;
    public string? PickPdfToSaveAs(string currentPath) { Sugestoes.Add(currentPath); return _fila.Count > 0 ? _fila.Dequeue() : null; }
    public string? PickImageToImport() => null;
    public string? PickPdfToSave(string suggestedName) => null;
}

/// Responde o prompt POR ABA (`Confirm`) e o prompt ÚNICO da janela (`ConfirmAll`) separadamente, anotando ambos.
internal sealed class FecharEmLote(CloseConfirmation porAba, CloseConfirmation lote) : IConfirmCloseService
{
    public List<string> PorAba { get; } = new();
    public List<IReadOnlyList<string>> Lotes { get; } = new();
    public CloseConfirmation Confirm(string documentTitle) { PorAba.Add(documentTitle); return porAba; }
    public CloseConfirmation ConfirmAll(IReadOnlyList<string> documentTitles) { Lotes.Add(documentTitles.ToList()); return lote; }
}

/// Validação 6b: fechar a JANELA com N abas convertidas não salvas perguntava N vezes (24 prompts num teste). Agora,
/// com MAIS DE UMA aba pendente (suja OU convertida nunca salva — PDF comum e convertido tratados igual), a janela
/// pergunta UMA vez: "Salvar todos…" (cada aba pelo seu caminho: PDF comum grava no lugar, convertido abre o "Salvar
/// como" um de cada vez; qualquer cancelamento ou falha cancela o fechamento) / "Descartar todos" / "Cancelar". Com
/// UMA pendente, e ao fechar UMA aba, continua o prompt por aba.
public class FecharVariasAbasTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mpdf-fechar-varias-").FullName;
    private readonly List<string> _erros = new();
    private readonly List<string> _infos = new();

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private MainViewModel Vm(IConfirmCloseService fechar, IFileDialogService? dialogo = null) =>
        new(dialogo ?? new SalvarComoEmFila(), new RecentFilesStore(Path.Combine(_dir, "recentes")), _erros.Add,
            new AppConfig(Path.Combine(_dir, "config")), fechar,
            stampGallery: new StampGallery(Path.Combine(_dir, "carimbos")),
            notifyInfo: _infos.Add,
            editor: new FakePdfEditor(),
            listSigningCertificates: () => Array.Empty<SigningCertificateInfo>());

    private string Texto(string nome)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllText(p, "olá, mundo", Encoding.UTF8);
        return p;
    }

    private string PdfComum(string nome)
    {
        var p = Path.Combine(_dir, nome);
        File.WriteAllBytes(p, Fixtures.A4());
        return p;
    }

    private async Task<MainViewModel> TresConvertidas(FecharEmLote fechar, IFileDialogService? dialogo = null)
    {
        var vm = Vm(fechar, dialogo);
        await vm.OpenPath(Texto("a.txt"));
        await vm.OpenPath(Texto("b.txt"));
        await vm.OpenPath(Texto("c.txt"));
        Assert.All(vm.Documents, d => Assert.True(d.NeedsSaveAs));
        return vm;
    }

    [Fact]
    public async Task TresConvertidas_DescartarTodos_UmaPerguntaSo()
    {
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Discard);
        var dialogo = new SalvarComoEmFila();
        var vm = await TresConvertidas(fechar, dialogo);

        Assert.True(vm.ConfirmCloseAll());

        Assert.Equal(["a.txt", "b.txt", "c.txt"], Assert.Single(fechar.Lotes));
        Assert.Empty(fechar.PorAba);
        Assert.Empty(dialogo.Sugestoes);
    }

    [Fact]
    public async Task TresConvertidas_Cancelar_NaoFecha_NadaGravado()
    {
        var fechar = new FecharEmLote(CloseConfirmation.Discard, CloseConfirmation.Cancel);
        var dialogo = new SalvarComoEmFila(Path.Combine(_dir, "x.pdf"));
        var vm = await TresConvertidas(fechar, dialogo);

        Assert.False(vm.ConfirmCloseAll());

        Assert.Single(fechar.Lotes);
        Assert.Empty(fechar.PorAba);
        Assert.Empty(dialogo.Sugestoes);
        Assert.All(vm.Documents, d => Assert.True(d.NeedsSaveAs));
    }

    [Fact] // "Salvar todos…": o "Salvar como" de cada aba, na ordem, com a sugestão de cada uma
    public async Task TresConvertidas_SalvarTodos_SalvarComoDeCadaUmaEmOrdem()
    {
        string[] destinos = [Path.Combine(_dir, "a.pdf"), Path.Combine(_dir, "b.pdf"), Path.Combine(_dir, "c.pdf")];
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Save);
        var dialogo = new SalvarComoEmFila(destinos);
        var vm = await TresConvertidas(fechar, dialogo);

        Assert.True(vm.ConfirmCloseAll());

        Assert.Single(fechar.Lotes);
        Assert.Empty(fechar.PorAba);
        Assert.Equal(destinos, dialogo.Sugestoes);
        Assert.All(destinos, d => Assert.True(File.Exists(d)));
        Assert.All(vm.Documents, d => Assert.False(d.NeedsSaveAs));
        Assert.Empty(_erros);
    }

    [Fact] // cancelar o "Salvar como" da 2ª aba cancela a saída; a 1ª já ficou salva; a 3ª nem é perguntada
    public async Task SalvarTodos_SegundoSalvarComoCancelado_CancelaASaida()
    {
        var a = Path.Combine(_dir, "a.pdf");
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Save);
        var dialogo = new SalvarComoEmFila(a, null, Path.Combine(_dir, "c.pdf"));
        var vm = await TresConvertidas(fechar, dialogo);

        Assert.False(vm.ConfirmCloseAll());

        Assert.Equal(2, dialogo.Sugestoes.Count);
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(Path.Combine(_dir, "c.pdf")));
        Assert.False(vm.Documents[0].NeedsSaveAs);
        Assert.True(vm.Documents[1].NeedsSaveAs);
        Assert.True(vm.Documents[2].NeedsSaveAs);
        Assert.Equal(vm.Documents[1], vm.SelectedDocument); // a aba do "Salvar como" cancelado fica à vista
    }

    [Fact] // PDF comum sujo + convertido: a MESMA pergunta única; "Salvar todos" grava o comum no lugar
    public async Task Misto_PdfSujoEConvertido_UmaPergunta_SalvarTodos()
    {
        var comum = PdfComum("relatorio.pdf");
        var destino = Path.Combine(_dir, "nota.pdf");
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Save);
        var dialogo = new SalvarComoEmFila(destino);
        var vm = Vm(fechar, dialogo);
        await vm.OpenPath(comum);
        vm.Documents[0].Session.Apply(Fixtures.ThirtyPages());
        await vm.OpenPath(Texto("nota.txt"));

        Assert.True(vm.ConfirmCloseAll());

        Assert.Equal(["relatorio.pdf", "nota.txt"], Assert.Single(fechar.Lotes));
        Assert.Empty(fechar.PorAba);
        Assert.Equal(Fixtures.ThirtyPages(), File.ReadAllBytes(comum)); // gravado no lugar, sem diálogo
        Assert.Equal(destino, Assert.Single(dialogo.Sugestoes)); // sugestão = mesma pasta, nota.pdf
        Assert.True(File.Exists(destino));
    }

    [Fact] // dois PDFs comuns sujos (sem conversão nenhuma): também uma pergunta só — mesmo comportamento
    public async Task DoisPdfsComunsSujos_UmaPergunta_DescartarTodos_NadaGravado()
    {
        var p1 = PdfComum("um.pdf");
        var p2 = PdfComum("dois.pdf");
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Discard);
        var vm = Vm(fechar);
        await vm.OpenPath(p1);
        await vm.OpenPath(p2);
        vm.Documents[0].Session.Apply(Fixtures.ThirtyPages());
        vm.Documents[1].Session.Apply(Fixtures.ThirtyPages());

        Assert.True(vm.ConfirmCloseAll());

        Assert.Equal(["um.pdf", "dois.pdf"], Assert.Single(fechar.Lotes));
        Assert.Empty(fechar.PorAba);
        Assert.Equal(Fixtures.A4(), File.ReadAllBytes(p1));
        Assert.Equal(Fixtures.A4(), File.ReadAllBytes(p2));
    }

    [Fact] // Salvar todos: a gravação de um PDF comum FALHA (arquivo travado) -> não fecha, avisa o erro, para ali
    public async Task SalvarTodos_FalhaAoGravar_NaoFecha_EAvisa()
    {
        var p1 = PdfComum("um.pdf");
        var dialogo = new SalvarComoEmFila(Path.Combine(_dir, "nota.pdf"));
        var fechar = new FecharEmLote(CloseConfirmation.Cancel, CloseConfirmation.Save);
        var vm = Vm(fechar, dialogo);
        await vm.OpenPath(p1);
        vm.Documents[0].Session.Apply(Fixtures.ThirtyPages());
        await vm.OpenPath(Texto("nota.txt"));

        bool fechou;
        using (new FileStream(p1, FileMode.Open, FileAccess.Read, FileShare.None))
            fechou = vm.ConfirmCloseAll();

        Assert.False(fechou);
        Assert.NotEmpty(_erros);
        Assert.Empty(dialogo.Sugestoes); // parou no 1º: o convertido nem chegou ao "Salvar como"
    }

    [Fact] // só UMA aba pendente (as outras limpas): continua o prompt por aba, com o nome dela
    public async Task UmaPendenteEntreLimpas_PromptPorAba()
    {
        var fechar = new FecharEmLote(CloseConfirmation.Discard, CloseConfirmation.Cancel);
        var vm = Vm(fechar);
        await vm.OpenPath(PdfComum("limpo1.pdf"));
        await vm.OpenPath(Texto("nota.txt"));
        await vm.OpenPath(PdfComum("limpo2.pdf"));

        Assert.True(vm.ConfirmCloseAll());

        Assert.Equal(["nota.txt"], fechar.PorAba);
        Assert.Empty(fechar.Lotes);
    }

    [Fact] // fechar UMA aba (✕ da aba) com outras pendentes: prompt por aba só daquela
    public async Task FecharUmaAba_ComOutrasPendentes_PromptSoDaquela()
    {
        var fechar = new FecharEmLote(CloseConfirmation.Discard, CloseConfirmation.Cancel);
        var vm = await TresConvertidas(fechar);

        vm.CloseDocumentCommand.Execute(vm.Documents[1]);

        Assert.Equal(["b.txt"], fechar.PorAba);
        Assert.Empty(fechar.Lotes);
        Assert.Equal(2, vm.Documents.Count);
    }

    [Fact] // operação em voo em QUALQUER aba: não pergunta nada (nem o prompt único) e não fecha
    public async Task OperacaoEmVoo_NaoPergunta_NaoFecha()
    {
        var fechar = new FecharEmLote(CloseConfirmation.Discard, CloseConfirmation.Discard);
        var comum = PdfComum("um.pdf");
        var vm = Vm(fechar);
        await vm.OpenPath(Texto("nota.txt"));
        await vm.OpenPath(Texto("outra.txt"));
        await vm.OpenPath(comum);
        vm.Documents[2].Session.Apply(Fixtures.ThirtyPages());

        var salvando = vm.SaveCommand.ExecuteAsync(null); // salva a aba selecionada (um.pdf)
        Assert.True(vm.Documents[2].IsSaving);
        Assert.False(vm.ConfirmCloseAll());
        Assert.Empty(fechar.Lotes);
        Assert.Empty(fechar.PorAba);
        Assert.Equal(MainViewModel.AguardeOperacaoNotice, Assert.Single(_infos));
        await salvando;
    }

    [Fact] // a implementação padrão do contrato (fakes antigos de resposta fixa) responde o lote pelo prompt simples
    public void ConfirmAll_PadraoDoContrato_UsaConfirm()
    {
        IConfirmCloseService s = new SoConfirm();
        Assert.Equal(CloseConfirmation.Discard, s.ConfirmAll(["a", "b"]));
    }

    private sealed class SoConfirm : IConfirmCloseService
    {
        public CloseConfirmation Confirm(string documentTitle) => CloseConfirmation.Discard;
    }
}

/// O diálogo de produção do prompt único: botões nomeados, lista e escolha; Esc/fechar sem clicar = Cancelar.
public class FecharVariosDialogTests
{
    private static void NaSta(Action a)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(20)), "thread STA não terminou");
        if (erro is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(erro).Throw();
    }

    [Theory]
    [InlineData("SalvarBotao", CloseConfirmation.Save)]
    [InlineData("DescartarBotao", CloseConfirmation.Discard)]
    [InlineData("CancelarBotao", CloseConfirmation.Cancel)]
    public void Botoes_TextoPtBrEEscolha(string botao, CloseConfirmation esperada) => NaSta(() =>
    {
        var d = new mPdf.App.Views.FecharVariosDialog(["foto.jpg", "nota.txt", "relatório.pdf"]);
        Assert.Equal(CloseConfirmation.Cancel, d.Escolha); // padrão: nada descartado sem clique
        Assert.Equal("Salvar todos…", ((System.Windows.Controls.Button)d.FindName("SalvarBotao")).Content);
        Assert.Equal("Descartar todos", ((System.Windows.Controls.Button)d.FindName("DescartarBotao")).Content);
        Assert.Equal("Cancelar", ((System.Windows.Controls.Button)d.FindName("CancelarBotao")).Content);
        Assert.True(((System.Windows.Controls.Button)d.FindName("CancelarBotao")).IsCancel);
        Assert.Equal("3 documentos com alterações não salvas", ((System.Windows.Controls.TextBlock)d.FindName("Resumo")).Text);
        Assert.Equal(new[] { "foto.jpg", "nota.txt", "relatório.pdf" },
            ((System.Windows.Controls.ItemsControl)d.FindName("Lista")).ItemsSource);

        ((System.Windows.Controls.Button)d.FindName(botao)).RaiseEvent(
            new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(esperada, d.Escolha);
        d.Close();
    });
}
