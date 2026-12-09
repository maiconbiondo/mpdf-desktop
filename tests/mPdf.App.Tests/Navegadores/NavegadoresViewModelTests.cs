using System.IO;
using mPdf.App.Services.Navegadores;
using mPdf.App.ViewModels;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// Serviços falsos: registro em memória por trás do gravador, leitor padrão ajustável, "UAC" que roda o comando no
/// registro falso (ou recusa), URIs abertas anotadas. Nada toca o Windows de verdade.
public sealed class ServicosFalsos
{
    public RegistroFalso Registro { get; } = new();
    public SituacaoLeitorPadrao Leitor { get; set; } = SituacaoLeitorPadrao.Outro;
    public bool RecusarUac { get; set; }
    public bool LancarAoElevar { get; set; }
    public int? CodigoForcado { get; set; }
    public bool EsgotarPrazo { get; set; }
    public List<ComandoNavegadores> Elevados { get; } = [];
    public List<IntPtr> JanelasDonas { get; } = [];
    public List<string> UrisAbertas { get; } = [];

    public ServicosDeNavegadores Criar() => new()
    {
        LerPoliticas = () => new GravadorDePoliticas(Registro).Ler(),
        LerLeitorPadrao = () => Leitor,
        // SÍNCRONO de propósito (revisão I1/M10): sem `await Task.Yield()`, a VM é exercida com o comando completando
        // dentro do próprio setter da chave — o caminho em que o resultado chega antes de qualquer yield.
        ExecutarElevado = (c, dona) =>
        {
            if (LancarAoElevar) throw new InvalidOperationException("falhou");
            Elevados.Add(c);
            JanelasDonas.Add(dona);
            if (RecusarUac) return Task.FromResult(new ResultadoElevado(Cancelado: true, Codigo: -1));
            if (EsgotarPrazo) return Task.FromResult(new ResultadoElevado(false, -1, TempoEsgotado: true));
            if (CodigoForcado is { } cod) return Task.FromResult(new ResultadoElevado(false, cod));
            return Task.FromResult(new ResultadoElevado(false, LinhaDeComandoNavegadores.Executar(c, new GravadorDePoliticas(Registro)).Codigo));
        },
        AbrirUri = UrisAbertas.Add,
        UriDaTelaDePadroes = "ms-settings:defaultapps?registeredAppMachine=mPDF",
    };
}

public class NavegadoresViewModelTests
{
    private readonly ServicosFalsos _f = new();
    private NavegadoresViewModel Vm() => new(_f.Criar(), logCrash: _ => { });

    [Fact]
    public void Construir_LeASituacao()
    {
        _f.Leitor = SituacaoLeitorPadrao.Mpdf;
        new GravadorDePoliticas(_f.Registro).Ligar();

        var vm = Vm();

        Assert.True(vm.LeitorPadraoEhMpdf);
        Assert.Equal("O mPDF é o leitor padrão de PDF: Sim", vm.TextoLeitorPadrao);
        Assert.True(vm.NavegadoresLigados);
        Assert.Empty(_f.Elevados); // ler o estado inicial nunca dispara o comando elevado
    }

    [Fact]
    public void Construir_NaoPadrao_Nao()
    {
        var vm = Vm();
        Assert.False(vm.LeitorPadraoEhMpdf);
        Assert.Equal("O mPDF é o leitor padrão de PDF: Não", vm.TextoLeitorPadrao);
        Assert.False(vm.NavegadoresLigados);
    }

    [Fact] // reconfere quando a janela volta a ficar ativa (a pessoa escolheu na tela do Windows)
    public void Reconferir_PegaAMudancaDoLeitorPadrao()
    {
        var vm = Vm();
        _f.Leitor = SituacaoLeitorPadrao.Mpdf;

        vm.Reconferir();

        Assert.True(vm.LeitorPadraoEhMpdf);
        Assert.Empty(_f.Elevados);
    }

    [Fact]
    public void TornarPadrao_AbreATelaDoWindows()
    {
        var vm = Vm();
        vm.TornarPadraoCommand.Execute(null);
        Assert.Equal(["ms-settings:defaultapps?registeredAppMachine=mPDF"], _f.UrisAbertas);
    }

    [Fact] // ligar a chave roda o comando elevado (ligar) e avisa para reabrir o navegador
    public async Task LigarAChave_RodaOComandoElevado()
    {
        var vm = Vm();

        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;

        Assert.Equal([ComandoNavegadores.Ligar], _f.Elevados);
        Assert.True(vm.NavegadoresLigados);
        Assert.Contains("feche e abra o navegador", vm.Mensagem, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.Ocupado);
    }

    [Fact]
    public async Task DesligarAChave_RodaDesligar()
    {
        new GravadorDePoliticas(_f.Registro).Ligar();
        var vm = Vm();

        vm.NavegadoresLigados = false;
        await vm.Aplicacao!;

        Assert.Equal([ComandoNavegadores.Desligar], _f.Elevados);
        Assert.False(vm.NavegadoresLigados);
    }

    [Fact] // UAC recusado: a chave volta ao estado real e diz que nada mudou
    public async Task UacRecusado_VoltaAoEstadoReal()
    {
        _f.RecusarUac = true;
        var vm = Vm();

        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;

        Assert.False(vm.NavegadoresLigados);
        Assert.Contains("Nada mudou", vm.Mensagem);
    }

    [Fact]
    public async Task SemPermissao_Mensagem()
    {
        _f.CodigoForcado = 5;
        var vm = Vm();

        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;

        Assert.False(vm.NavegadoresLigados);
        Assert.Contains("administrador", vm.Mensagem);
    }

    [Fact] // falha ao pedir o UAC: mensagem pt-BR e log, nunca exceção crua
    public async Task FalhaAoElevar_MensagemELog()
    {
        _f.LancarAoElevar = true;
        var logs = new List<Exception>();
        var vm = new NavegadoresViewModel(_f.Criar(), logCrash: logs.Add);

        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;

        Assert.Single(logs);
        Assert.False(vm.NavegadoresLigados);
        Assert.False(string.IsNullOrWhiteSpace(vm.Mensagem));
    }

    [Fact] // política contrária de outro administrador aparece com o nome do navegador
    public void PoliticaContraria_Aviso()
    {
        _f.Registro.Definir(@"SOFTWARE\Policies\Google\Chrome", "AlwaysOpenPdfExternally", 0);
        var vm = Vm();
        Assert.NotNull(vm.AvisoBloqueio);
        Assert.Contains("Chrome", vm.AvisoBloqueio);
    }

    [Fact]
    public void SemPoliticaContraria_SemAviso() => Assert.Null(Vm().AvisoBloqueio);

    // ---- revisão: I1 (janela dona), I2 (desligar recusado/erro), I3 (não registrado), M5 (prazo) ----

    [Fact] // o hwnd do diálogo chega ao comando elevado (dono do prompt do UAC)
    public async Task Ligar_PassaAJanelaDona()
    {
        var vm = Vm();
        vm.JanelaDona = () => new IntPtr(0xBEEF);
        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;
        Assert.Equal([new IntPtr(0xBEEF)], _f.JanelasDonas);
    }

    [Fact] // desligar + UAC recusado: "Nada mudou", nunca "outro administrador"
    public async Task Desligar_UacRecusado_MensagemCerta()
    {
        new GravadorDePoliticas(_f.Registro).Ligar();
        _f.RecusarUac = true;
        var vm = Vm();

        vm.NavegadoresLigados = false;
        await vm.Aplicacao!;

        Assert.True(vm.NavegadoresLigados);
        Assert.Contains("Nada mudou", vm.Mensagem);
        Assert.DoesNotContain("administrador definiu", vm.Mensagem ?? "");
        Assert.DoesNotContain("outro administrador", vm.Mensagem ?? "");
    }

    [Fact]
    public async Task Desligar_SemPermissao_MensagemCerta()
    {
        new GravadorDePoliticas(_f.Registro).Ligar();
        _f.CodigoForcado = 5;
        var vm = Vm();

        vm.NavegadoresLigados = false;
        await vm.Aplicacao!;

        Assert.Contains("permissão de administrador", vm.Mensagem);
        Assert.DoesNotContain("outro administrador", vm.Mensagem ?? "");
    }

    [Fact]
    public async Task Desligar_FalhaAoElevar_MensagemCerta()
    {
        new GravadorDePoliticas(_f.Registro).Ligar();
        _f.LancarAoElevar = true;
        var vm = new NavegadoresViewModel(_f.Criar(), logCrash: _ => { });

        vm.NavegadoresLigados = false;
        await vm.Aplicacao!;

        Assert.Contains("Nada mudou", vm.Mensagem);
        Assert.DoesNotContain("outro administrador", vm.Mensagem ?? "");
    }

    [Fact] // desligar que deu certo, mas um administrador mantém o Edge ligado: aí sim a mensagem de outro dono
    public async Task Desligar_OkComPoliticaDoAdministrador_AvisaOutroDono()
    {
        _f.Registro.Definir(@"SOFTWARE\Policies\Microsoft\Edge", "AlwaysOpenPdfExternally", 1);
        new GravadorDePoliticas(_f.Registro).Ligar();
        var vm = Vm();

        vm.NavegadoresLigados = false;
        await vm.Aplicacao!;

        Assert.True(vm.NavegadoresLigados);
        Assert.Contains("outro administrador", vm.Mensagem);
    }

    [Fact] // filho elevado travado: a chave não fica presa e diz que não confirmou
    public async Task TempoEsgotado_LiberaAChave()
    {
        _f.EsgotarPrazo = true;
        var vm = Vm();

        vm.NavegadoresLigados = true;
        await vm.Aplicacao!;

        Assert.False(vm.Ocupado);
        Assert.True(vm.PodeAlterar);
        Assert.Contains("Não foi possível confirmar", vm.Mensagem);
    }

    [Fact] // instalado sem a task fileassoc: a chave desligada não pode ser ligada e a seção explica
    public void NaoRegistrado_ChaveDesabilitada_ComAviso()
    {
        var f = new ServicosFalsos();
        var reg = new RegistroFalso(mpdfRegistrado: false);
        var s = f.Criar();
        var vm = new NavegadoresViewModel(new ServicosDeNavegadores
        {
            LerPoliticas = () => new GravadorDePoliticas(reg).Ler(),
            LerLeitorPadrao = s.LerLeitorPadrao,
            ExecutarElevado = s.ExecutarElevado,
            AbrirUri = s.AbrirUri,
            UriDaTelaDePadroes = s.UriDaTelaDePadroes,
        }, _ => { });

        Assert.False(vm.MpdfRegistrado);
        Assert.False(vm.PodeAlterar);
        Assert.Contains("não está registrado", vm.AvisoNaoRegistrado);
    }

    [Fact] // registrado: sem aviso
    public void Registrado_SemAviso()
    {
        var vm = Vm();
        Assert.True(vm.MpdfRegistrado);
        Assert.Null(vm.AvisoNaoRegistrado);
        Assert.True(vm.PodeAlterar);
    }

    [Fact] // não registrado mas ligado (sobra de antes): ainda dá para DESLIGAR
    public void NaoRegistradoMasLigado_PodeDesligar()
    {
        new GravadorDePoliticas(_f.Registro).Ligar();
        _f.Registro.Apagar(PoliticasDosNavegadores.ChaveAplicativosRegistrados, "mPDF");
        var vm = Vm();
        Assert.True(vm.NavegadoresLigados);
        Assert.True(vm.PodeAlterar);
    }

    [Fact] // a dica do download do Chrome/Edge está lá
    public void Dica_FalaDoDownload() => Assert.Contains("Sempre abrir arquivos deste tipo", NavegadoresViewModel.DicaDoDownload);
}

public class ConviteLeitorPadraoViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-convite-{Guid.NewGuid():N}");
    private readonly ServicosFalsos _f = new();
    private readonly DateTimeOffset _agora = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    private AppConfig Config() => new(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private ConviteLeitorPadraoViewModel Vm(DateTimeOffset? agora = null) =>
        new(_f.Criar(), Config(), () => agora ?? _agora);

    private void Ligar() => new GravadorDePoliticas(_f.Registro).Ligar();

    [Theory] // só convida com a política ligada + mPDF não padrão + não dispensado
    [InlineData(true, SituacaoLeitorPadrao.Outro, false, true)]
    [InlineData(true, SituacaoLeitorPadrao.SemAssociacao, false, true)]
    [InlineData(true, SituacaoLeitorPadrao.Mpdf, false, false)]
    [InlineData(false, SituacaoLeitorPadrao.Outro, false, false)]
    [InlineData(true, SituacaoLeitorPadrao.Outro, true, false)]
    public void DeveConvidar_Matriz(bool ligado, SituacaoLeitorPadrao leitor, bool naoPerguntar, bool esperado)
    {
        var politicas = new EstadoDosNavegadores(ligado, [], false);
        Assert.Equal(esperado, ConviteLeitorPadraoViewModel.DeveConvidar(politicas, leitor, naoPerguntar, null, _agora));
    }

    [Fact]
    public void DeveConvidar_Adiado_SoDepoisDoPrazo()
    {
        var politicas = new EstadoDosNavegadores(true, [], false);
        Assert.False(ConviteLeitorPadraoViewModel.DeveConvidar(politicas, SituacaoLeitorPadrao.Outro, false, _agora.AddHours(1), _agora));
        Assert.True(ConviteLeitorPadraoViewModel.DeveConvidar(politicas, SituacaoLeitorPadrao.Outro, false, _agora.AddHours(-1), _agora));
    }

    [Fact]
    public void Avaliar_LigadoENaoPadrao_Mostra()
    {
        Ligar();
        var vm = Vm();
        Assert.False(vm.Visivel); // nada antes de Avaliar (o App decide quando)
        vm.Avaliar();
        Assert.True(vm.Visivel);
    }

    [Fact]
    public void Avaliar_Desligado_NaoMostra()
    {
        var vm = Vm();
        vm.Avaliar();
        Assert.False(vm.Visivel);
    }

    [Fact]
    public void EscolherAgora_AbreATelaDoWindows()
    {
        Ligar();
        var vm = Vm();
        vm.Avaliar();
        vm.EscolherAgoraCommand.Execute(null);
        Assert.Equal(["ms-settings:defaultapps?registeredAppMachine=mPDF"], _f.UrisAbertas);
    }

    [Fact] // a pessoa escolheu o mPDF na tela do Windows e voltou: o convite some
    public void Reconferir_DepoisDeEscolher_Esconde()
    {
        Ligar();
        var vm = Vm();
        vm.Avaliar();
        _f.Leitor = SituacaoLeitorPadrao.Mpdf;

        vm.Reconferir();

        Assert.False(vm.Visivel);
    }

    [Fact] // reconferir nunca faz o convite APARECER (só o início do app convida)
    public void Reconferir_NaoMostraSozinho()
    {
        Ligar();
        var vm = Vm();
        vm.Reconferir();
        Assert.False(vm.Visivel);
    }

    [Fact] // "Agora não": esconde e adia por alguns dias (gravado no AppConfig)
    public void AgoraNao_AdiaPorDias()
    {
        Ligar();
        var vm = Vm();
        vm.Avaliar();

        vm.AgoraNaoCommand.Execute(null);

        Assert.False(vm.Visivel);
        Assert.Equal(_agora.AddDays(ConviteLeitorPadraoViewModel.DiasDeAdiamento), Config().ConviteLeitorPadraoAdiadoAte);
        var amanha = Vm(_agora.AddDays(1));
        amanha.Avaliar();
        Assert.False(amanha.Visivel);
        var depois = Vm(_agora.AddDays(ConviteLeitorPadraoViewModel.DiasDeAdiamento).AddMinutes(1));
        depois.Avaliar();
        Assert.True(depois.Visivel);
    }

    [Fact]
    public void NaoPerguntar_GravaENuncaMais()
    {
        Ligar();
        var vm = Vm();
        vm.Avaliar();

        vm.NaoPerguntarCommand.Execute(null);

        Assert.False(vm.Visivel);
        Assert.True(Config().NaoConvidarLeitorPadrao);
        var outra = Vm(_agora.AddYears(1));
        outra.Avaliar();
        Assert.False(outra.Visivel);
    }

    // ---- revisão: I3 (não registrado), I4 (janela da bandeja aparece depois), M8 (automação) ----

    [Fact]
    public void DeveConvidar_SemOMpdfRegistrado_Nao()
    {
        var politicas = new EstadoDosNavegadores(true, [], false, MpdfRegistrado: false);
        Assert.False(ConviteLeitorPadraoViewModel.DeveConvidar(politicas, SituacaoLeitorPadrao.Outro, false, null, _agora));
    }

    [Fact] // "Iniciar com o Windows": a janela nasce escondida; quando aparece pela 1ª vez, o convite é avaliado
    public void AoMostrarJanela_DaBandeja_Convida()
    {
        Ligar();
        var vm = Vm(); // criado com a janela escondida: nada é avaliado ainda
        Assert.False(vm.Visivel);

        vm.AoMostrarJanela();

        Assert.True(vm.Visivel);
    }

    [Fact] // "Agora não" e esconder/mostrar a janela no mesmo período: não volta
    public void AoMostrarJanela_DepoisDeAgoraNao_NaoVoltaNoPrazo()
    {
        Ligar();
        var vm = Vm();
        vm.AoMostrarJanela();
        vm.AgoraNaoCommand.Execute(null);

        vm.AoMostrarJanela();
        Assert.False(vm.Visivel);

        var depois = Vm(_agora.AddDays(ConviteLeitorPadraoViewModel.DiasDeAdiamento).AddHours(1));
        depois.AoMostrarJanela();
        Assert.True(depois.Visivel);
    }

    [Fact] // convite já na tela não é reavaliado (não pisca nem relê o registro a cada mostrar)
    public void AoMostrarJanela_JaVisivel_NaoRelê()
    {
        Ligar();
        var vm = Vm();
        vm.AoMostrarJanela();
        _f.Leitor = SituacaoLeitorPadrao.Mpdf; // só o Reconferir (Activated) esconde

        vm.AoMostrarJanela();

        Assert.True(vm.Visivel);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(@"C:\tmp\cfg", false)]
    public void PermitidoNesteProcesso_ForaDaAutomacao(string? configDir, bool esperado) =>
        Assert.Equal(esperado, ConviteLeitorPadraoViewModel.PermitidoNesteProcesso(n => n == "MPDF_CONFIG_DIR" ? configDir : null));

    [Fact] // um serviço que lança (registro ilegível) nunca derruba a abertura do app: só não convida
    public void Avaliar_ServicoQueLanca_NaoMostra()
    {
        var s = _f.Criar();
        var quebrado = new ServicosDeNavegadores
        {
            LerPoliticas = () => throw new InvalidOperationException("x"),
            LerLeitorPadrao = s.LerLeitorPadrao,
            ExecutarElevado = s.ExecutarElevado,
            AbrirUri = s.AbrirUri,
            UriDaTelaDePadroes = s.UriDaTelaDePadroes,
        };
        var logs = new List<Exception>();
        var vm = new ConviteLeitorPadraoViewModel(quebrado, Config(), () => _agora, logs.Add);

        vm.Avaliar();

        Assert.False(vm.Visivel);
        Assert.Single(logs);
    }
}
