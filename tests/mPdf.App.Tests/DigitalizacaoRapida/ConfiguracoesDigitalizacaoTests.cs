using System.IO;
using System.Windows.Input;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): a aba "Digitalização" das Configurações — VM puro, sem janela, sem disco real (AppConfig
/// num diretório temporário próprio, verificador de pasta e aplicação do Run/atalho por delegates).
public sealed class ConfiguracoesDigitalizacaoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mpdf-cfgdig-" + Guid.NewGuid().ToString("N"));
    private readonly AppConfig _config;
    private readonly CatalogoFake _catalogo = new();
    private readonly List<ConfigRapida> _aplicadas = [];
    private readonly List<ConfigRapida> _testadas = [];
    private string? _erroDaPasta;
    private string? _avisoAoAplicar;
    private string? _pastaEscolhida;
    private readonly HashSet<AtalhoTeclado> _ocupados = [];

    public ConfiguracoesDigitalizacaoTests()
    {
        Directory.CreateDirectory(_dir);
        _config = new AppConfig(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly DateTime Quando = new(2026, 12, 4, 14, 32, 0);

    private ConfiguracoesDigitalizacaoViewModel Vm(string? conflitoAtual = null, Func<string, string?>? verificarPasta = null,
        Action? suspender = null, Action? retomar = null)
    {
        var servicos = new ServicosDaConfigDigitalizacao
        {
            Catalogo = _catalogo,
            Testar = f => { _testadas.Add(f.Montar()); return Task.CompletedTask; },
            EscolherPasta = _ => _pastaEscolhida,
            VerificarPasta = verificarPasta ?? (_ => _erroDaPasta),
            AtalhoDisponivel = a => !_ocupados.Contains(a),
            Aplicar = c => { _aplicadas.Add(c); return _avisoAoAplicar; },
            ConflitoAtual = () => conflitoAtual,
            SuspenderAtalho = suspender ?? (() => { }),
            RetomarAtalho = retomar ?? (() => { }),
        };
        var vm = new ConfiguracoesDigitalizacaoViewModel(_config, servicos, () => Quando);
        vm.Carregamento.GetAwaiter().GetResult();
        return vm;
    }

    [Fact]
    public void Abre_ComOsPadroes_SemAlteracoes()
    {
        var vm = Vm();
        Assert.Null(vm.DispositivoId);
        Assert.Equal(ModoDeCor.TonsDeCinza, vm.Modo);
        Assert.Equal(0, vm.Dpi);
        Assert.Equal(ConfigRapida.PastaPadrao, vm.Pasta);
        Assert.Equal(ConfigRapida.PadraoNomePadrao, vm.PadraoNome);
        Assert.Equal(ComportamentoDoClique.UmClique, vm.Clique);
        Assert.Equal("Ctrl+Alt+D", vm.TextoDoAtalho);
        Assert.True(vm.Ocr);
        Assert.False(vm.IniciarComWindows);
        Assert.False(vm.TemAlteracoes);
    }

    [Fact]
    public void Exemplo_MostraONomeDoPadrao()
    {
        var vm = Vm();
        Assert.Equal("Exemplo: Digitalização 2026-12-04 14h32.pdf", vm.Exemplo);
        vm.PadraoNome = "Nota {seq} de {data}";
        Assert.Equal("Exemplo: Nota 001 de 2026-12-04.pdf", vm.Exemplo);
        vm.PadraoNome = "a:b?";
        Assert.Equal("Exemplo: a-b-.pdf", vm.Exemplo);
    }

    [Fact]
    public void Aparelhos_AutomaticoPrimeiro_DepoisOsDoCatalogo()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var vm = Vm();
        Assert.Equal([null, "cam-1", "scan-1"], vm.Aparelhos.Select(a => a.Valor));
        Assert.StartsWith("Automático", vm.Aparelhos[0].Rotulo);
        Assert.Contains("Câmera de documentos", vm.Aparelhos[1].Rotulo);
    }

    [Fact]
    public void AparelhoSalvoAusente_ContinuaNaListaComAviso()
    {
        _config.DigitalizacaoRapida = new OpcoesDigitalizacaoRapida(DispositivoId: "sumiu");
        var vm = Vm();
        Assert.Equal("sumiu", vm.DispositivoId);
        var item = Assert.Single(vm.Aparelhos, a => a.Valor == "sumiu");
        Assert.Contains("não conectado", item.Rotulo);
        Assert.False(vm.TemAlteracoes);
    }

    [Fact]
    public async Task Salvar_GravaNaConfig_EAplicaRunEAtalho()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var vm = Vm();
        vm.DispositivoId = "cam-1";
        vm.Modo = ModoDeCor.PretoEBranco;
        vm.Clique = ComportamentoDoClique.Lote;
        vm.IniciarComWindows = true;
        Assert.True(vm.TemAlteracoes);

        Assert.True(await vm.SalvarAsync());

        Assert.False(vm.TemAlteracoes);
        Assert.Null(vm.Erro);
        var salva = ConfigRapida.De(new AppConfig(_dir).DigitalizacaoRapida);
        Assert.Equal("cam-1", salva.DispositivoId);
        Assert.Equal(ModoDeCor.PretoEBranco, salva.Modo);
        Assert.Equal(ComportamentoDoClique.Lote, salva.Clique);
        Assert.True(salva.IniciarComWindows);
        Assert.Equal(salva, Assert.Single(_aplicadas));
    }

    [Fact]
    public async Task Salvar_PastaSemGravacao_NaoGrava_EMostraOErro()
    {
        var vm = Vm();
        vm.Pasta = @"Z:\somente-leitura";
        _erroDaPasta = "Sem permissão de gravação em \"Z:\\somente-leitura\". Escolha outra pasta.";

        Assert.False(await vm.SalvarAsync());

        Assert.Equal(_erroDaPasta, vm.Erro);
        Assert.True(vm.TemAlteracoes);
        Assert.Equal(new OpcoesDigitalizacaoRapida(), new AppConfig(_dir).DigitalizacaoRapida);
        Assert.Empty(_aplicadas);
    }

    [Fact]
    public async Task Salvar_ConflitoDoAtalho_SalvaEMostraOAviso()
    {
        var vm = Vm();
        vm.Ocr = false;
        _avisoAoAplicar = GerenciadorDeAtalho.MensagemDeConflito(AtalhoTeclado.Padrao);
        Assert.True(await vm.SalvarAsync());
        Assert.Equal(_avisoAoAplicar, vm.AvisoAtalho);
    }

    [Fact]
    public void Abrir_ComConflitoAtual_MostraOAvisoNaAba()
    {
        var vm = Vm(conflitoAtual: "O atalho Ctrl+Alt+D já está em uso por outro programa.");
        Assert.Equal("O atalho Ctrl+Alt+D já está em uso por outro programa.", vm.AvisoAtalho);
    }

    [Fact]
    public void Descartar_VoltaAoSalvo()
    {
        var vm = Vm();
        vm.PadraoNome = "Outro {data}";
        vm.Dpi = 600;
        vm.Descartar();
        Assert.Equal(ConfigRapida.PadraoNomePadrao, vm.PadraoNome);
        Assert.Equal(0, vm.Dpi);
        Assert.False(vm.TemAlteracoes);
    }

    [Fact]
    public void EscolherPasta_TrocaAPasta_CancelarNaoMuda()
    {
        var vm = Vm();
        _pastaEscolhida = null;
        vm.EscolherPastaCommand.Execute(null);
        Assert.Equal(ConfigRapida.PastaPadrao, vm.Pasta);
        _pastaEscolhida = @"D:\Scans";
        vm.EscolherPastaCommand.Execute(null);
        Assert.Equal(@"D:\Scans", vm.Pasta);
        Assert.True(vm.TemAlteracoes);
    }

    [Fact]
    public async Task TestarAgora_UsaAConfigDoFormulario_SemSalvar()
    {
        var vm = Vm();
        vm.Modo = ModoDeCor.Colorido;
        vm.Clique = ComportamentoDoClique.Lote;
        await vm.TestarAgoraCommand.ExecuteAsync(null);
        var t = Assert.Single(_testadas);
        Assert.Equal(ModoDeCor.Colorido, t.Modo);
        Assert.Equal(new OpcoesDigitalizacaoRapida(), new AppConfig(_dir).DigitalizacaoRapida);
        Assert.True(vm.TemAlteracoes);
    }

    // T7 "Girar a página": opção nova, padrão Automático; salva/descarta como as outras; sem OCR o Automático não gira
    // e a aba avisa perto do combo.
    [Fact]
    public async Task Giro_PadraoAutomatico_SalvaEDescarta()
    {
        var vm = Vm();
        Assert.Equal(GiroDaPagina.Automatico, vm.Giro);
        Assert.Equal(
            ["Automático (pelo texto — precisa do OCR)", "Não girar", "90° à direita", "180°", "90° à esquerda"],
            vm.Giros.Select(g => g.Rotulo));
        vm.Giro = GiroDaPagina.Esquerda;
        Assert.True(vm.TemAlteracoes);
        Assert.Equal(GiroDaPagina.Esquerda, vm.Montar().Giro);
        vm.Descartar();
        Assert.Equal(GiroDaPagina.Automatico, vm.Giro);
        Assert.False(vm.TemAlteracoes);

        vm.Giro = GiroDaPagina.MeiaVolta;
        Assert.True(await vm.SalvarAsync());
        Assert.Equal("MeiaVolta", new AppConfig(_dir).DigitalizacaoRapida.Giro);
        Assert.Equal(GiroDaPagina.MeiaVolta, Vm().Giro);
    }

    [Fact]
    public void Giro_AutomaticoSemOcr_MostraODica()
    {
        var vm = Vm();
        var mudou = new List<string?>();
        vm.PropertyChanged += (_, e) => mudou.Add(e.PropertyName);
        Assert.Null(vm.AvisoGiro);
        vm.Ocr = false;
        Assert.Equal(ConfiguracoesDigitalizacaoViewModel.DicaGiroSemOcr, vm.AvisoGiro);
        Assert.Contains(nameof(vm.AvisoGiro), mudou);
        vm.Giro = GiroDaPagina.Direita;
        Assert.Null(vm.AvisoGiro); // giro fixo não precisa do OCR
        vm.Giro = GiroDaPagina.Automatico;
        vm.Ocr = true;
        Assert.Null(vm.AvisoGiro);
    }

    // v2.21.0 "Qualidade da imagem": 4 opções novas, padrão = v2.20.0; salvam/descartam como as outras.
    [Fact]
    public async Task Qualidade_PadraoOriginalAltaSuaveSuave_SalvaEDescarta()
    {
        var vm = Vm();
        Assert.Equal((0, RealceDaFolha.Suave, NitidezDaFolha.Suave, CompressaoDaPagina.Alta), (vm.ResolucaoFinal, vm.Realce, vm.Nitidez, vm.Compressao));
        Assert.Same(OpcoesDeQualidade.Resolucoes, vm.ResolucoesFinais);
        Assert.Same(OpcoesDeQualidade.Realces, vm.Realces);
        Assert.Same(OpcoesDeQualidade.Nitidezes, vm.Nitidezes);
        Assert.Same(OpcoesDeQualidade.Compressoes, vm.Compressoes);

        vm.ResolucaoFinal = 300;
        Assert.True(vm.TemAlteracoes);
        Assert.Equal(300, vm.Montar().Qualidade.Resolucao);
        vm.Descartar();
        Assert.Equal(0, vm.ResolucaoFinal);
        Assert.False(vm.TemAlteracoes);

        vm.ResolucaoFinal = 600;
        vm.Realce = RealceDaFolha.Normal;   // o realce da v2.20.0, escolhido de propósito: gravado por extenso
        vm.Nitidez = NitidezDaFolha.Forte;
        vm.Compressao = CompressaoDaPagina.SemPerdas;
        Assert.Equal(new QualidadeDaImagem(600, RealceDaFolha.Normal, NitidezDaFolha.Forte, CompressaoDaPagina.SemPerdas), vm.Montar().Qualidade);
        Assert.True(await vm.SalvarAsync());
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Equal(((int?)600, "Normal", "Forte", "SemPerdas"), (o.Resolucao, o.Realce, o.Nitidez, o.Compressao));
        Assert.Equal(ConfigRapida.PastaPadrao, ConfigRapida.De(o).Pasta);
        var reaberta = Vm();
        Assert.Equal((600, RealceDaFolha.Normal, NitidezDaFolha.Forte, CompressaoDaPagina.SemPerdas),
            (reaberta.ResolucaoFinal, reaberta.Realce, reaberta.Nitidez, reaberta.Compressao));
        Assert.False(reaberta.TemAlteracoes);
    }

    [Fact]
    public void CapturarTecla_SoModificador_MostraParcial()
    {
        var vm = Vm();
        vm.CapturarTecla(ModifierKeys.Control, Key.LeftCtrl);
        Assert.Equal("Ctrl+…", vm.TextoDoAtalho);
        Assert.Equal(AtalhoTeclado.Padrao, vm.Atalho); // ainda não trocou
    }

    [Fact]
    public void CapturarTecla_Valida_TrocaOAtalho()
    {
        var vm = Vm();
        // Ctrl+Shift+K (não Ctrl+Shift+S: esse é o "Salvar como" da janela, recusado — ver AtalhoTeclado.AtalhosDoApp).
        vm.CapturarTecla(ModifierKeys.Control | ModifierKeys.Shift, Key.K);
        Assert.Equal(new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.K), vm.Atalho);
        Assert.Equal("Ctrl+Shift+K", vm.TextoDoAtalho);
        Assert.Null(vm.AvisoAtalho);
        Assert.True(vm.TemAlteracoes);
    }

    [Fact]
    public void CapturarTecla_SemModificador_Recusa()
    {
        var vm = Vm();
        vm.CapturarTecla(ModifierKeys.None, Key.S);
        Assert.Equal(AtalhoTeclado.Padrao, vm.Atalho);
        Assert.Equal(AtalhoTeclado.ErroSemModificador, vm.AvisoAtalho);
        Assert.Equal("Ctrl+Alt+D", vm.TextoDoAtalho);
    }

    [Fact]
    public void CapturarTecla_EmUsoPorOutroPrograma_RecusaComMensagem()
    {
        var ocupado = new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt, Key.S);
        _ocupados.Add(ocupado);
        var vm = Vm();
        vm.CapturarTecla(ModifierKeys.Control | ModifierKeys.Alt, Key.S);
        Assert.Equal(AtalhoTeclado.Padrao, vm.Atalho);
        Assert.Equal("O atalho Ctrl+Alt+S já está em uso por outro programa. Escolha outro.", vm.AvisoAtalho);
    }

    [Fact]
    public void CapturarTecla_SoltarSemTecla_VoltaAoAtual()
    {
        var vm = Vm();
        vm.CapturarTecla(ModifierKeys.Control, Key.LeftCtrl);
        vm.FimDaCaptura();
        Assert.Equal("Ctrl+Alt+D", vm.TextoDoAtalho);
    }

    [Fact]
    public async Task LimparAtalho_FicaSemAtalho_EGravaVazio()
    {
        var vm = Vm();
        vm.LimparAtalhoCommand.Execute(null);
        Assert.Null(vm.Atalho);
        Assert.Equal("Nenhum", vm.TextoDoAtalho);
        Assert.True(await vm.SalvarAsync());
        Assert.Equal("", new AppConfig(_dir).DigitalizacaoRapida.Atalho);
    }

    // ---------------------------------------------------------------- revisão final (Minor 9): pasta fora da UI

    [Fact]
    public async Task Salvar_ConfereAPastaForaDaThreadDoChamador_ESemTravarOFormulario()
    {
        using var portao = new ManualResetEventSlim(false);
        int? threadDaVerificacao = null;
        var vm = Vm(verificarPasta: _ =>
        {
            threadDaVerificacao = Environment.CurrentManagedThreadId;
            portao.Wait(TimeSpan.FromSeconds(10)); // pasta de rede fora do ar
            return null;
        });
        vm.Ocr = false;
        int threadDoChamador = Environment.CurrentManagedThreadId;

        var salvar = vm.SalvarAsync();

        Assert.False(salvar.IsCompleted);                  // o chamador (thread da UI) não ficou preso
        Assert.True(vm.Salvando);
        Assert.False(vm.SalvarAlteracoesCommand.CanExecute(null)); // nada de 2º Salvar no meio
        portao.Set();
        Assert.True(await salvar);
        Assert.NotEqual(threadDoChamador, threadDaVerificacao);
        Assert.False(vm.Salvando);
        Assert.Single(_aplicadas);
    }

    // ---------------------------------------------------------------- revisão final (Minor 10): fechar pergunta

    private ConfiguracoesViewModel Dialogo(ConfiguracoesDigitalizacaoViewModel dig) => new(
        confirmCloseAllDocuments: () => true, startInstaller: _ => { }, shutdown: () => { },
        createSource: () => throw new InvalidOperationException("sem rede no teste"),
        confirmInstall: new SempreNao(), logCrash: _ => { }, config: _config, abrirDefaultApps: () => { },
        digitalizacao: dig);

    private sealed class SempreNao : mPdf.App.Services.IConfirmInstallUpdateService
    {
        public bool Confirm(string message) => false;
    }

    [Fact]
    public async Task Fechar_SemAlteracoes_NaoPergunta()
    {
        var d = Dialogo(Vm());
        int perguntas = 0;
        Assert.True(await d.PodeFecharAsync(() => { perguntas++; return mPdf.App.Services.CloseConfirmation.Cancel; }));
        Assert.Equal(0, perguntas);
        Assert.Empty(_aplicadas);
    }

    [Fact]
    public async Task Fechar_ComAlteracoes_Descartar_FechaSemGravar()
    {
        var vm = Vm();
        vm.Ocr = false;
        var d = Dialogo(vm);
        Assert.True(await d.PodeFecharAsync(() => mPdf.App.Services.CloseConfirmation.Discard));
        Assert.Empty(_aplicadas);
        Assert.True(new AppConfig(_dir).DigitalizacaoRapida.Ocr);
        Assert.False(vm.TemAlteracoes);
    }

    [Fact]
    public async Task Fechar_ComAlteracoes_Cancelar_FicaAbertoNaAba()
    {
        var vm = Vm();
        vm.Ocr = false;
        var d = Dialogo(vm);
        Assert.False(await d.PodeFecharAsync(() => mPdf.App.Services.CloseConfirmation.Cancel));
        Assert.Equal(ConfiguracoesViewModel.AbaDigitalizacao, d.AbaSelecionada);
        Assert.True(vm.TemAlteracoes);
        Assert.Empty(_aplicadas);
    }

    [Fact]
    public async Task Fechar_ComAlteracoes_Salvar_GravaEFecha()
    {
        var vm = Vm();
        vm.Ocr = false;
        var d = Dialogo(vm);
        Assert.True(await d.PodeFecharAsync(() => mPdf.App.Services.CloseConfirmation.Save));
        Assert.Single(_aplicadas);
        Assert.False(new AppConfig(_dir).DigitalizacaoRapida.Ocr);
    }

    // Pasta ruim: o erro aparece na aba e o diálogo NÃO prende — fechar de novo e Descartar sai.
    [Fact]
    public async Task Fechar_Salvar_PastaRuim_MostraOErro_EDescartarDepoisFecha()
    {
        var vm = Vm();
        vm.Pasta = @"Z:\caiu";
        _erroDaPasta = "Não foi possível gravar em \"Z:\\caiu\".";
        var d = Dialogo(vm);
        Assert.False(await d.PodeFecharAsync(() => mPdf.App.Services.CloseConfirmation.Save));
        Assert.Equal(_erroDaPasta, vm.Erro);
        Assert.Equal(ConfiguracoesViewModel.AbaDigitalizacao, d.AbaSelecionada);
        Assert.True(await d.PodeFecharAsync(() => mPdf.App.Services.CloseConfirmation.Discard));
        Assert.Empty(_aplicadas);
        Assert.Null(vm.Erro);
    }

    // ---------------------------------------------------------------- revisão final I12: atalho suspenso na caixa

    [Fact]
    public void CaixaDoAtalho_ComFoco_SuspendeOAtalhoGlobal_ESaindoRetoma()
    {
        var chamadas = new List<string>();
        var vm = Vm(suspender: () => chamadas.Add("suspender"), retomar: () => chamadas.Add("retomar"));
        vm.EntrouNaCaixaDoAtalho();
        vm.EntrouNaCaixaDoAtalho(); // foco repetido (troca de janela e volta): não empilha
        Assert.Equal(["suspender"], chamadas);
        vm.SaiuDaCaixaDoAtalho();
        vm.SaiuDaCaixaDoAtalho(); // e o OnClosed do diálogo chama de novo: idempotente
        Assert.Equal(["suspender", "retomar"], chamadas);
    }

    [Fact]
    public void CaixaDoAtalho_SaindoNoMeioDaCaptura_VoltaAMostrarOAtual()
    {
        var vm = Vm();
        vm.EntrouNaCaixaDoAtalho();
        vm.CapturarTecla(ModifierKeys.Control, Key.LeftCtrl);
        Assert.Equal("Ctrl+…", vm.TextoDoAtalho);
        vm.SaiuDaCaixaDoAtalho();
        Assert.Equal("Ctrl+Alt+D", vm.TextoDoAtalho);
    }

    [Fact]
    public void Inertes_NaoTocamRegistroNemAtalhoReal()
    {
        var s = ServicosDaConfigDigitalizacao.Inertes();
        Assert.Null(s.Aplicar(ConfigRapida.Padrao));
        Assert.True(s.AtalhoDisponivel(AtalhoTeclado.Padrao));
        Assert.Null(s.EscolherPasta(null));
    }
}

/// A sonda de gravação da pasta (Salvar da aba): nunca grava no disco real — SistemaDeArquivosFake.
public sealed class VerificadorDePastaTests
{
    private const string Padrao = @"C:\Users\x\Documents\Digitalizações";

    [Fact]
    public void PastaGravavel_Aceita_EApagaASonda()
    {
        var fs = new SistemaDeArquivosFake();
        fs.Pastas.Add(@"D:\Scans");
        Assert.Null(new VerificadorDePasta(fs, Padrao).Verificar(@"D:\Scans"));
        Assert.Empty(fs.Arquivos);
        Assert.Single(fs.Apagados);
    }

    [Fact]
    public void PastaPadraoInexistente_ECriada()
    {
        var fs = new SistemaDeArquivosFake();
        Assert.Null(new VerificadorDePasta(fs, Padrao).Verificar(Padrao));
        Assert.Contains(Padrao, fs.Pastas);
    }

    [Fact]
    public void PastaEscolhidaInexistente_Recusa()
    {
        var r = new VerificadorDePasta(new SistemaDeArquivosFake(), Padrao).Verificar(@"E:\Pendrive");
        Assert.Equal("A pasta \"E:\\Pendrive\" não existe. Escolha outra pasta.", r);
    }

    [Fact]
    public void SemPermissao_Recusa()
    {
        var fs = new SistemaDeArquivosFake();
        fs.Pastas.Add(@"C:\Windows");
        fs.SoLeitura.Add(@"C:\Windows");
        Assert.Equal("Sem permissão de gravação em \"C:\\Windows\". Escolha outra pasta.",
            new VerificadorDePasta(fs, Padrao).Verificar(@"C:\Windows"));
    }

    // Revisão final (Minor 8): a mensagem técnica do Windows (muitas vezes em inglês) não vai para a tela.
    [Fact]
    public void FalhaDeES_MensagemPtBr_SemOTextoTecnico()
    {
        var fs = new SistemaDeArquivosFake { FalhaAoGravar = new IOException("The network path was not found.") };
        fs.Pastas.Add(@"\\servidor\scans");
        var r = new VerificadorDePasta(fs, Padrao).Verificar(@"\\servidor\scans");
        Assert.Equal("Não foi possível gravar em \"\\\\servidor\\scans\". Confira se a pasta está acessível (pasta de rede, pen drive) ou escolha outra.", r);
        Assert.DoesNotContain("network", r);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relativa\\pasta")]
    public void CaminhoInvalido_Recusa(string pasta)
    {
        Assert.Equal(VerificadorDePasta.MensagemCaminhoInvalido, new VerificadorDePasta(new SistemaDeArquivosFake(), Padrao).Verificar(pasta));
    }
}
