using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using mPdf.App.Services;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

internal sealed class AtalhoGlobalFake : IAtalhoGlobal
{
    public HashSet<AtalhoTeclado> Ocupados { get; } = [];
    public AtalhoTeclado? Registrado { get; private set; }
    public List<string> Chamadas { get; } = [];
    public bool Liberado { get; private set; }
    public event Action? Pressionado;

    public ResultadoDoAtalho Registrar(AtalhoTeclado atalho)
    {
        Chamadas.Add("registrar " + atalho);
        Registrado = null;
        if (Ocupados.Contains(atalho)) return ResultadoDoAtalho.EmUso;
        Registrado = atalho;
        return ResultadoDoAtalho.Registrado;
    }

    public void Desregistrar() { Chamadas.Add("desregistrar"); Registrado = null; }
    public bool EstaDisponivel(AtalhoTeclado atalho) => !Ocupados.Contains(atalho);
    public void Apertar() => Pressionado?.Invoke();
    public void Dispose() { Liberado = true; Registrado = null; }
}

internal sealed class DigitalizacaoRapidaFake : IDigitalizacaoRapida
{
    public event Action? EstadoMudou;
    public EstadoDaDigitalizacaoRapida Estado { get; set; }
    public int PaginasNoLote { get; set; }
    public bool LoteAtivo { get; set; }
    public int Acionamentos, Cancelamentos, UmaVez, Encerramentos, Reaberturas;
    public ConfigRapida? ConfigDoTeste;
    public Task AcionarAsync() { Acionamentos++; return Task.CompletedTask; }
    public Task DigitalizarUmaVezAsync(ConfigRapida? config = null) { UmaVez++; ConfigDoTeste = config; return Task.CompletedTask; }
    public Task CancelarLoteAsync() { Cancelamentos++; return Task.CompletedTask; }
    public Task EncerrarAsync() { Encerramentos++; return Task.CompletedTask; }
    public void Reabrir() => Reaberturas++;
    public void Mudar(EstadoDaDigitalizacaoRapida e, int paginas = 0)
    {
        Estado = e; PaginasNoLote = paginas; LoteAtivo = e == EstadoDaDigitalizacaoRapida.LoteAtivo;
        EstadoMudou?.Invoke();
    }
}

internal sealed class ExibidorDeToastFake : IExibidorDeToast
{
    public bool Disponivel { get; set; } = true;
    public Exception? Falha { get; set; }
    public List<ConteudoDoToast> Mostrados { get; } = [];
    public void Mostrar(ConteudoDoToast c) { if (Falha is { } f) throw f; Mostrados.Add(c); }
}

internal sealed class BalaoFake : IBalaoDaBandeja
{
    public List<(string Titulo, string Texto, bool Erro, string? Caminho)> Mostrados { get; } = [];
    public void Mostrar(string titulo, string texto, bool erro, string? caminho) => Mostrados.Add((titulo, texto, erro, caminho));
}

// Digitalizar (Tarefa 6): Iniciar com o Windows (registro FALSO), atalho global (atalho FALSO), notificações (toast
// FALSO + balão de reserva), argumentos de início/instância única/ativação do toast, política de fechar e a bandeja
// (VM + menu numa thread STA, sem criar ícone).
public sealed class BandejaAtalhoEInicioTests
{
    private const string Exe = @"C:\Program Files\mPDF\mPdf.App.exe";

    // ---------------------------------------------------------------- Run do HKCU

    [Fact]
    public void Run_Ligar_GravaExeComBandeja_Desligar_Apaga()
    {
        var reg = new RegistroEmMemoria();
        var ini = new InicializacaoComWindows(reg, Exe);
        Assert.False(ini.Ligado);
        Assert.True(ini.Aplicar(true));
        Assert.Equal("\"C:\\Program Files\\mPDF\\mPdf.App.exe\" --bandeja", reg.Ler("mPDF"));
        Assert.True(ini.Ligado);
        Assert.False(ini.Aplicar(true)); // já certo: não regrava
        Assert.True(ini.Aplicar(false));
        Assert.Null(reg.Ler("mPDF"));
        Assert.False(ini.Aplicar(false));
    }

    [Fact]
    public void Run_Sincronizar_CorrigeExeQueMudouDeLugar_EApagaSobraComOpcaoDesligada()
    {
        var reg = new RegistroEmMemoria();
        reg.Gravar("mPDF", "\"D:\\Antigo\\mPdf.App.exe\" --bandeja");
        var ini = new InicializacaoComWindows(reg, Exe);
        Assert.True(ini.Sincronizar(true));
        Assert.Equal(ini.ValorEsperado, reg.Ler("mPDF"));

        reg.Gravar("mPDF", "\"D:\\Antigo\\mPdf.App.exe\" --bandeja");
        Assert.True(ini.Sincronizar(false));
        Assert.Null(reg.Ler("mPDF"));
    }

    private sealed class RegistroQueRecusa : IRegistroDeInicializacao
    {
        public string? Ler(string nome) => null;
        public void Gravar(string nome, string valor) => throw new UnauthorizedAccessException("política");
        public void Apagar(string nome) => throw new UnauthorizedAccessException("política");
    }

    // Revisão final, Minor 14: uma cópia NÃO instalada (bin\Debug, portátil) nunca aponta o Run para si.
    [Fact]
    public void Run_Sincronizar_CopiaNaoInstalada_NaoReescreveORun()
    {
        var reg = new RegistroEmMemoria();
        reg.Gravar(InicializacaoComWindows.NomeDoValor, $"\"{Exe}\" --bandeja");
        var dev = new InicializacaoComWindows(reg, @"D:\src\mPdf.App\bin\Debug\mPdf.App.exe");
        Assert.False(dev.Sincronizar(true, esteExeEhOInstalado: false, arquivoExiste: _ => true));
        Assert.Equal($"\"{Exe}\" --bandeja", reg.Ler(InicializacaoComWindows.NomeDoValor));
    }

    [Fact]
    public void Run_Sincronizar_CopiaNaoInstalada_ApagaValorDeExeQueSumiu()
    {
        var reg = new RegistroEmMemoria();
        reg.Gravar(InicializacaoComWindows.NomeDoValor, $"\"{Exe}\" --bandeja");
        var dev = new InicializacaoComWindows(reg, @"D:\src\mPdf.App\bin\Debug\mPdf.App.exe");
        Assert.True(dev.Sincronizar(true, esteExeEhOInstalado: false, arquivoExiste: _ => false));
        Assert.Null(reg.Ler(InicializacaoComWindows.NomeDoValor));
    }

    [Fact]
    public void Run_Sincronizar_CopiaInstalada_ReescreveComoAntes()
    {
        var reg = new RegistroEmMemoria();
        reg.Gravar(InicializacaoComWindows.NomeDoValor, "\"C:\\Antigo\\mPdf.App.exe\" --bandeja");
        var ini = new InicializacaoComWindows(reg, Exe);
        Assert.True(ini.Sincronizar(true, esteExeEhOInstalado: true, arquivoExiste: _ => true));
        Assert.Equal(ini.ValorEsperado, reg.Ler(InicializacaoComWindows.NomeDoValor));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\mPDF\\mPdf.App.exe\" --bandeja", @"C:\Program Files\mPDF\mPdf.App.exe")]
    [InlineData(@"C:\mPDF\mPdf.App.exe --bandeja", @"C:\mPDF\mPdf.App.exe")]
    [InlineData("\"", null)]
    public void Run_ExeDoValor(string valor, string? esperado) => Assert.Equal(esperado, InicializacaoComWindows.ExeDoValor(valor));

    [Fact]
    public void Run_Sincronizar_FalhaDoRegistro_NaoLanca_ERegistra()
    {
        var falhas = new List<Exception>();
        Assert.False(new InicializacaoComWindows(new RegistroQueRecusa(), Exe).Sincronizar(true, falhas.Add));
        Assert.Single(falhas);
    }

    [Fact]
    public void Run_ChaveDeProducao_EOHkcuRun()
    {
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", RegistroRunHkcu.Chave);
        Assert.Equal("mPDF", InicializacaoComWindows.NomeDoValor);
    }

    // ---------------------------------------------------------------- atalho global

    [Fact]
    public void Atalho_RegistraODaConfig_EDisparaAoApertar()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, new NotificadorFake());
        int disparos = 0;
        g.Pressionado += () => disparos++;
        Assert.Equal(ResultadoDoAtalho.Registrado, g.Aplicar(AtalhoTeclado.Padrao, avisar: true));
        Assert.Equal(AtalhoTeclado.Padrao, fake.Registrado);
        Assert.Null(g.Conflito);
        fake.Apertar();
        Assert.Equal(1, disparos);
    }

    [Fact]
    public void Atalho_EmUso_AvisaPtBr_NaNotificacaoENaAba()
    {
        var fake = new AtalhoGlobalFake();
        fake.Ocupados.Add(AtalhoTeclado.Padrao);
        var notif = new NotificadorFake();
        using var g = new GerenciadorDeAtalho(fake, notif);
        Assert.Equal(ResultadoDoAtalho.EmUso, g.Aplicar(AtalhoTeclado.Padrao, avisar: true));
        Assert.Equal("O atalho Ctrl+Alt+D já está em uso por outro programa. Escolha outro em Configurações > Digitalização.", g.Conflito);
        Assert.Equal(g.Conflito, Assert.Single(notif.Avisos));
        Assert.Null(g.Ativo);
        // sem aviso: só o texto da aba
        g.Aplicar(AtalhoTeclado.Padrao, avisar: false);
        Assert.Single(notif.Avisos);
    }

    [Fact]
    public void Atalho_ReRegistraQuandoMuda_EDesregistraAoDesligarESair()
    {
        var fake = new AtalhoGlobalFake();
        var g = new GerenciadorDeAtalho(fake, null);
        g.Aplicar(AtalhoTeclado.Padrao, false);
        var novo = new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.F9);
        g.Aplicar(novo, false);
        Assert.Equal(novo, fake.Registrado);
        Assert.Equal(["registrar Ctrl+Alt+D", "desregistrar", "registrar Ctrl+Shift+F9"], fake.Chamadas.Skip(1).ToList());
        g.Aplicar(novo, false); // o mesmo: não mexe
        Assert.Equal(4, fake.Chamadas.Count);
        g.Aplicar(null, false);
        Assert.Null(fake.Registrado);
        g.Aplicar(novo, false);
        g.Dispose();
        Assert.Null(fake.Registrado);
        Assert.Equal("desregistrar", fake.Chamadas[^1]);
    }

    [Fact]
    public void Atalho_Disponibilidade_ONossoContaComoLivre()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, null);
        g.Aplicar(AtalhoTeclado.Padrao, false);
        fake.Ocupados.Add(AtalhoTeclado.Padrao); // o Windows diria "em uso" — mas é nosso
        Assert.True(g.EstaDisponivel(AtalhoTeclado.Padrao));
        var outro = new AtalhoTeclado(ModificadoresDoAtalho.Win | ModificadoresDoAtalho.Shift, Key.S);
        fake.Ocupados.Add(outro);
        Assert.False(g.EstaDisponivel(outro));
    }

    // Revisão final I12: com a caixa de captura em foco o atalho sai do Windows (a tecla chega à caixa e não dispara
    // uma digitalização); ao sair volta. Continua "nosso" para a disponibilidade.
    [Fact]
    public void Atalho_Suspender_Desregistra_Retomar_RegistraDeNovo()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, null);
        int disparos = 0;
        g.Pressionado += () => disparos++;
        g.Aplicar(AtalhoTeclado.Padrao, false);

        g.Suspender();
        Assert.Null(fake.Registrado);
        Assert.Equal(AtalhoTeclado.Padrao, g.Ativo);
        Assert.True(g.EstaDisponivel(AtalhoTeclado.Padrao));
        g.Suspender();
        Assert.Equal(2, fake.Chamadas.Count(c => c == "desregistrar")); // 1 do Aplicar inicial + 1 da suspensão (não 2)

        g.Retomar();
        Assert.Equal(AtalhoTeclado.Padrao, fake.Registrado);
        g.Retomar();
        Assert.Equal(2, fake.Chamadas.Count(c => c == "registrar Ctrl+Alt+D"));
        fake.Apertar();
        Assert.Equal(1, disparos);
    }

    [Fact]
    public void Atalho_Retomar_OutroProgramaPegouNoMeio_ViraConflito()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, new NotificadorFake());
        g.Aplicar(AtalhoTeclado.Padrao, false);
        g.Suspender();
        fake.Ocupados.Add(AtalhoTeclado.Padrao);
        g.Retomar();
        Assert.Null(g.Ativo);
        Assert.Equal(GerenciadorDeAtalho.MensagemDeConflito(AtalhoTeclado.Padrao), g.Conflito);
    }

    // Salvar com a caixa ainda suspensa (Enter/atalho de teclado): o Aplicar do MESMO atalho registra de verdade.
    [Fact]
    public void Atalho_AplicarOMesmoDuranteASuspensao_RegistraDeVerdade()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, null);
        g.Aplicar(AtalhoTeclado.Padrao, false);
        g.Suspender();
        Assert.Equal(ResultadoDoAtalho.Registrado, g.Aplicar(AtalhoTeclado.Padrao, false));
        Assert.Equal(AtalhoTeclado.Padrao, fake.Registrado);
        g.Retomar(); // não registra 2x
        Assert.Equal(2, fake.Chamadas.Count(c => c == "registrar Ctrl+Alt+D"));
    }

    [Fact]
    public void Atalho_SuspenderSemAtalho_NaoFazNada()
    {
        var fake = new AtalhoGlobalFake();
        using var g = new GerenciadorDeAtalho(fake, null);
        g.Suspender();
        g.Retomar();
        Assert.Empty(fake.Chamadas);
    }

    // ---------------------------------------------------------------- notificações

    [Fact]
    public void Toast_Salva_TituloComNome_BotoesAbrirArquivoEAbrirPasta()
    {
        var toast = new ExibidorDeToastFake();
        var balao = new BalaoFake();
        new NotificadorDigitalizacao(toast, balao, _ => { }).Salva(@"C:\Scans\Digitalização 2026-12-04 14h32.pdf", null);
        var c = Assert.Single(toast.Mostrados);
        Assert.Equal("Digitalização salva — Digitalização 2026-12-04 14h32.pdf", c.Titulo);
        Assert.Equal(["Abrir arquivo", "Abrir pasta"], c.Botoes.Select(b => b.Rotulo).ToList());
        Assert.Equal((AcaoDoToast.AbrirArquivo, @"C:\Scans\Digitalização 2026-12-04 14h32.pdf"), ArgumentosDoToast.Ler(c.Botoes[0].Argumento));
        Assert.Equal((AcaoDoToast.AbrirPasta, @"C:\Scans\Digitalização 2026-12-04 14h32.pdf"), ArgumentosDoToast.Ler(c.Botoes[1].Argumento));
        Assert.Equal(AcaoDoToast.AbrirArquivo, ArgumentosDoToast.Ler(c.ArgumentoAoClicar).Acao); // clicar no corpo abre o arquivo
        Assert.Empty(balao.Mostrados);
    }

    [Fact]
    public void Toast_ErroEAviso_TambemPorToast()
    {
        var toast = new ExibidorDeToastFake();
        var n = new NotificadorDigitalizacao(toast, new BalaoFake(), _ => { });
        n.Erro("A câmera não foi encontrada.");
        n.Aviso(ServicoDigitalizacaoRapida.MensagemEmAndamento);
        Assert.Equal(["A câmera não foi encontrada.", ServicoDigitalizacaoRapida.MensagemEmAndamento],
            toast.Mostrados.Select(m => m.Linhas.Single()).ToList());
    }

    [Fact]
    public void Toast_Desligado_UsaOBalaoDaBandeja_ComAPastaNoClique()
    {
        var toast = new ExibidorDeToastFake { Disponivel = false };
        var balao = new BalaoFake();
        var n = new NotificadorDigitalizacao(toast, balao, _ => { });
        n.Salva(@"C:\Scans\a.pdf", "Não foi possível salvar em \"X\".");
        n.Erro("falhou");
        Assert.Empty(toast.Mostrados);
        Assert.Equal(("Digitalização salva", "a.pdf\nNão foi possível salvar em \"X\".", false, (string?)@"C:\Scans\a.pdf"), balao.Mostrados[0]);
        Assert.True(balao.Mostrados[1].Erro);
    }

    [Fact]
    public void Toast_QueFalha_CaiNoBalao_ERegistra()
    {
        var falhas = new List<Exception>();
        var toast = new ExibidorDeToastFake { Falha = new InvalidOperationException("COM") };
        var balao = new BalaoFake();
        new NotificadorDigitalizacao(toast, balao, falhas.Add).Aviso("oi");
        Assert.Single(balao.Mostrados);
        Assert.Single(falhas);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("lixo sem chave")]
    [InlineData("acao=abrirArquivo;caminho=relativo.pdf")]
    [InlineData("acao=formatarDisco;caminho=C:\\x.pdf")]
    [InlineData("acao=abrirArquivo")]
    public void Toast_ArgumentosRuins_ViramNenhuma(string? arg) =>
        Assert.Equal(AcaoDoToast.Nenhuma, ArgumentosDoToast.Ler(arg).Acao);

    [Fact]
    public void Toast_Argumentos_CaminhoComPontoEVirgulaEIgual_IdaEVolta()
    {
        var caminho = @"C:\Pasta;com=coisas\Digitalização (2).pdf";
        Assert.Equal((AcaoDoToast.AbrirPasta, caminho), ArgumentosDoToast.Ler(ArgumentosDoToast.Montar(AcaoDoToast.AbrirPasta, caminho)));
    }

    // ---------------------------------------------------------------- início / instância única / ativação

    [Fact]
    public void Inicio_Argumentos()
    {
        Assert.Equal(new ArgumentosDeInicio(true, false, false, false), ArgumentosDeInicio.Ler(["--bandeja"]));
        Assert.Equal(new ArgumentosDeInicio(false, true, false, false), ArgumentosDeInicio.Ler(["--DIGITALIZAR"]));
        Assert.Equal(new ArgumentosDeInicio(false, false, true, false), ArgumentosDeInicio.Ler(["-ToastActivated", "-Embedding"]));
        Assert.Equal(new ArgumentosDeInicio(false, false, false, true), ArgumentosDeInicio.Ler(["--limpar-notificacoes"]));
        Assert.Equal(new ArgumentosDeInicio(false, false, false, false), ArgumentosDeInicio.Ler([@"C:\a.pdf"]));
    }

    [Fact]
    public void Inicio_SecundariaEncaminhaAPrimaria_BandejaEDigitalizar()
    {
        Assert.Equal("?bandeja|", ArgumentosDeInicio.Ler(["--bandeja"]).LinhaParaPrimaria);
        Assert.Equal("?digitalizar|", ArgumentosDeInicio.Ler(["--digitalizar"]).LinhaParaPrimaria);
        Assert.Equal("?digitalizar|", ArgumentosDeInicio.Ler(["--bandeja", "--digitalizar"]).LinhaParaPrimaria);
        // Abrir o mPDF de novo (sem argumento) com a primária escondida no ícone: pede para MOSTRAR a janela.
        Assert.Equal("?mostrar|", ArgumentosDeInicio.Ler([]).LinhaParaPrimaria);
        Assert.True(ProtocoloInstanciaUnica.TryParse("?mostrar|", out var m));
        Assert.Equal(new ComandoInstancia(VerboInstancia.Mostrar, ""), m);
    }

    [Fact]
    public void Protocolo_VerbosSemCaminho_IdaEVolta_ERecusaCaminhoSobrando()
    {
        Assert.True(ProtocoloInstanciaUnica.TryParse("?bandeja|", out var b));
        Assert.Equal(new ComandoInstancia(VerboInstancia.Bandeja, ""), b);
        Assert.True(ProtocoloInstanciaUnica.TryParse("?DIGITALIZAR|", out var d));
        Assert.Equal(VerboInstancia.Digitalizar, d.Verbo);
        Assert.False(ProtocoloInstanciaUnica.TryParse(@"?bandeja|C:\x.pdf", out _));
        Assert.False(ProtocoloInstanciaUnica.TryParse("?bandeja", out _));
        Assert.Throws<ArgumentException>(() => ProtocoloInstanciaUnica.MontarLinha(VerboInstancia.Assinar));
        // o /assinar continua exigindo caminho absoluto
        Assert.False(ProtocoloInstanciaUnica.TryParse("?assinar|", out _));
        Assert.True(ProtocoloInstanciaUnica.TryParse(@"?assinar|C:\x.pdf", out _));
    }

    [Fact]
    public void AtivacaoDoToast_AbrirArquivo_PassaPelaInstanciaUnica_AbrirPasta_SoExplorer()
    {
        var arq = @"C:\Scans\a.pdf";
        var abrir = RoteadorDeAtivacaoDoToast.Decidir(ArgumentosDoToast.Montar(AcaoDoToast.AbrirArquivo, arq));
        Assert.Equal(arq, abrir.LinhaParaPrimaria); // caminho puro: o mesmo protocolo de abrir um .pdf
        Assert.Null(abrir.PastaParaMostrar);
        Assert.True(System.IO.Path.IsPathRooted(abrir.LinhaParaPrimaria));
        var pasta = RoteadorDeAtivacaoDoToast.Decidir(ArgumentosDoToast.Montar(AcaoDoToast.AbrirPasta, arq));
        Assert.Null(pasta.LinhaParaPrimaria);
        Assert.Equal(arq, pasta.PastaParaMostrar);
        Assert.Equal("/select,\"C:\\Scans\\a.pdf\"", RoteadorDeAtivacaoDoToast.ArgumentosDoExplorer(arq));
        Assert.Equal(new RoteadorDeAtivacaoDoToast.Decisao(null, null), RoteadorDeAtivacaoDoToast.Decidir("lixo"));
    }

    [Fact]
    public void AtivacaoDoToast_ComOAppFechado_ALinhaChegaNaPrimariaPeloPipeReal()
    {
        // A linha decidida pelo roteador atravessa o pipe da instância única de verdade (nomes únicos deste teste).
        var nome = "mpdf-teste-toast-" + Guid.NewGuid().ToString("N");
        using var primaria = new SingleInstanceService(nome + "-m", nome + "-p");
        var recebido = new TaskCompletionSource<string>();
        primaria.PathReceived += p => recebido.TrySetResult(p);
        Assert.True(primaria.TryAcquire(null));
        var linha = RoteadorDeAtivacaoDoToast.Decidir(ArgumentosDoToast.Montar(AcaoDoToast.AbrirArquivo, @"C:\Scans\a.pdf")).LinhaParaPrimaria;
        using var secundaria = new SingleInstanceService(nome + "-m", nome + "-p");
        Assert.False(SingleInstanceLaunchGate.ShouldContinueLaunch(secundaria, linha, _ => { }));
        Assert.True(recebido.Task.Wait(5000));
        Assert.Equal(@"C:\Scans\a.pdf", recebido.Task.Result);
    }

    [Fact]
    public void Bandeja_ComandoPeloPipeReal_ChegaComoComando()
    {
        var nome = "mpdf-teste-bandeja-" + Guid.NewGuid().ToString("N");
        using var primaria = new SingleInstanceService(nome + "-m", nome + "-p");
        var recebidos = new List<ComandoInstancia>();
        var dois = new CountdownEvent(2);
        primaria.CommandReceived += c => { lock (recebidos) recebidos.Add(c); dois.Signal(); };
        Assert.True(primaria.TryAcquire(null));
        foreach (var args in new[] { new[] { "--bandeja" }, new[] { "--digitalizar" } })
        {
            using var s = new SingleInstanceService(nome + "-m", nome + "-p");
            Assert.False(s.TryAcquire(ArgumentosDeInicio.Ler(args).LinhaParaPrimaria));
        }
        Assert.True(dois.Wait(5000));
        lock (recebidos)
            Assert.Equal([VerboInstancia.Bandeja, VerboInstancia.Digitalizar], recebidos.Select(r => r.Verbo).ToList());
    }

    [Fact]
    public void Politica_EsconderAoFechar_SoComIniciarComWindows()
    {
        Assert.False(PoliticaDaBandeja.EsconderAoFechar(ConfigRapida.Padrao, temIcone: true));
        Assert.True(PoliticaDaBandeja.EsconderAoFechar(ConfigRapida.Padrao with { IniciarComWindows = true }, temIcone: true));
        // revisão final I8: sem ícone nunca esconde (seria um processo invisível)
        Assert.False(PoliticaDaBandeja.EsconderAoFechar(ConfigRapida.Padrao with { IniciarComWindows = true }, temIcone: false));
    }

    // ---------------------------------------------------------------- bandeja (VM)

    private static BandejaViewModel Vm(DigitalizacaoRapidaFake s, List<string> acoes, AtalhoTeclado? atalho = null) =>
        new(s, () => acoes.Add("abrir"), () => acoes.Add("config"), () => { acoes.Add("sair"); return Task.CompletedTask; },
            () => atalho ?? AtalhoTeclado.Padrao);

    [Fact]
    public void BandejaVm_DicaMostraOEstado_EOContadorDoLote()
    {
        var s = new DigitalizacaoRapidaFake();
        var vm = Vm(s, []);
        Assert.Equal("mPDF — Digitalização rápida\nClique para digitalizar (Ctrl+Alt+D)", vm.Dica);
        Assert.False(vm.Ocupado);
        s.Mudar(EstadoDaDigitalizacaoRapida.Digitalizando);
        Assert.Equal("mPDF — digitalizando…", vm.Dica);
        Assert.True(vm.Ocupado);
        s.Mudar(EstadoDaDigitalizacaoRapida.LoteAtivo, 1);
        Assert.Equal("mPDF — lote: 1 página\nClique para finalizar", vm.Dica);
        Assert.True(vm.LoteAtivo);
        s.Mudar(EstadoDaDigitalizacaoRapida.LoteAtivo, 4);
        Assert.Equal("mPDF — lote: 4 páginas\nClique para finalizar", vm.Dica);
        s.Mudar(EstadoDaDigitalizacaoRapida.Salvando);
        Assert.Equal("mPDF — salvando o PDF…", vm.Dica);
        Assert.False(vm.LoteAtivo);
        // T7 (revisão M3): a prévia do "Testar agora" aberta não é uma digitalização em curso — dica própria; o ícone
        // continua "ocupado" (o clique recebe "em andamento" enquanto a prévia segura a câmera).
        s.Mudar(EstadoDaDigitalizacaoRapida.Testando);
        Assert.Equal("mPDF — testando a digitalização", vm.Dica);
        Assert.True(vm.Ocupado);
        Assert.Equal("mPDF — Digitalização rápida\nClique para digitalizar", BandejaViewModel.TextoDaDica(EstadoDaDigitalizacaoRapida.Ocioso, 0, null));
        Assert.All(Enum.GetValues<EstadoDaDigitalizacaoRapida>(), e => Assert.True(BandejaViewModel.TextoDaDica(e, 9999, AtalhoTeclado.Padrao).Length <= 127));
    }

    [Fact]
    public async Task BandejaVm_Comandos()
    {
        var s = new DigitalizacaoRapidaFake();
        var acoes = new List<string>();
        var vm = Vm(s, acoes);
        await vm.DigitalizarAgoraCommand.ExecuteAsync(null);
        Assert.Equal(1, s.Acionamentos);
        Assert.False(vm.CancelarLoteCommand.CanExecute(null));
        s.Mudar(EstadoDaDigitalizacaoRapida.LoteAtivo, 2);
        Assert.True(vm.CancelarLoteCommand.CanExecute(null));
        await vm.CancelarLoteCommand.ExecuteAsync(null);
        Assert.Equal(1, s.Cancelamentos);
        vm.AbrirMpdfCommand.Execute(null);
        vm.ConfiguracoesCommand.Execute(null);
        await vm.SairCommand.ExecuteAsync(null);
        Assert.Equal(["abrir", "config", "sair"], acoes);
    }

    // Revisão final, Minor 4: com um diálogo modal aberto, "Configurações" e "Sair" do ícone ficam desabilitados.
    [Fact]
    public async Task BandejaVm_ComModalAberto_ConfiguracoesESairDesabilitados()
    {
        var s = new DigitalizacaoRapidaFake();
        var acoes = new List<string>();
        bool modal = true;
        var vm = new BandejaViewModel(s, () => acoes.Add("abrir"), () => acoes.Add("config"),
            () => { acoes.Add("sair"); return Task.CompletedTask; }, () => AtalhoTeclado.Padrao, modalAberto: () => modal);
        vm.AoAbrirMenu();
        Assert.False(vm.ConfiguracoesCommand.CanExecute(null));
        Assert.False(vm.SairCommand.CanExecute(null));
        vm.ConfiguracoesCommand.Execute(null); // chamada direta contornando o CanExecute: nada
        await vm.SairCommand.ExecuteAsync(null);
        Assert.Empty(acoes);
        Assert.True(vm.AbrirMpdfCommand.CanExecute(null)); // "Abrir mPDF" só mostra a janela: continua
        modal = false;
        vm.AoAbrirMenu();
        Assert.True(vm.SairCommand.CanExecute(null));
    }

    [Fact]
    public async Task BandejaVm_SairConcorrente_UmaSoSaida()
    {
        var s = new DigitalizacaoRapidaFake();
        var segura = new TaskCompletionSource();
        int saidas = 0;
        var vm = new BandejaViewModel(s, () => { }, () => { }, () => { saidas++; return segura.Task; }, () => null);
        var primeira = vm.SairCommand.ExecuteAsync(null);
        Assert.False(vm.SairCommand.CanExecute(null));
        segura.SetResult();
        await primeira;
        Assert.Equal(1, saidas);
    }

    [Theory]
    [InlineData(new[] { "--bandeja" }, false, true, true)]
    [InlineData(new[] { "--digitalizar" }, false, true, true)]
    [InlineData(new[] { "--bandeja" }, true, true, false)]  // com arquivo/comando: mostra
    [InlineData(new[] { "--bandeja" }, false, false, false)] // revisão final I8: sem ícone nunca nasce escondida
    [InlineData(new string[0], false, true, false)]
    public void Politica_IniciarEscondida(string[] args, bool temArquivo, bool temIcone, bool esperado) =>
        Assert.Equal(esperado, PoliticaDaBandeja.IniciarEscondida(ArgumentosDeInicio.Ler(args), temArquivo, temIcone));

    [Fact]
    public void BandejaVm_CliquesSeguidos_ChegamTodosAoMotor()
    {
        // o motor decide a reentrada (aviso "em andamento" / finalizar o lote) — o comando não engole cliques
        var s = new DigitalizacaoRapidaFake();
        var vm = Vm(s, []);
        Assert.True(vm.DigitalizarAgoraCommand.CanExecute(null));
        vm.DigitalizarAgoraCommand.Execute(null);
        vm.DigitalizarAgoraCommand.Execute(null);
        Assert.Equal(2, s.Acionamentos);
    }

    // ---------------------------------------------------------------- bandeja (menu + ícone, STA)

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Menu_ItensNaOrdem_CancelarSoComLote_CoresDoTema(string tema) => Sta(() =>
    {
        _ = Application.Current;
        var s = new DigitalizacaoRapidaFake();
        var acoes = new List<string>();
        var vm = Vm(s, acoes);
        var menu = MenuDaBandeja.Criar(vm);
        var tokens = new ResourceDictionary { Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml") };
        menu.Resources.MergedDictionaries.Add(tokens);
        menu.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/mPdfTheme.xaml") });
        var itens = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Digitalizar agora", "Cancelar lote", "Abrir mPDF", "Configurações de digitalização", "Sair"],
            itens.Select(i => (string)i.Header).ToList());
        Assert.Equal(2, menu.Items.OfType<Separator>().Count());
        var cancelar = itens.Single(i => i.Name == "ItemCancelarLote");
        Assert.Equal(Visibility.Collapsed, cancelar.Visibility);
        s.Mudar(EstadoDaDigitalizacaoRapida.LoteAtivo, 1);
        Assert.Equal(Visibility.Visible, cancelar.Visibility);
        Assert.Same(vm.DigitalizarAgoraCommand, itens[0].Command);
        Assert.Same(vm.SairCommand, itens[^1].Command);
        Assert.Equal(tokens["Cor.Superficie"], menu.Background);
        Assert.Equal(tokens["Cor.TextoPrimario"], itens[0].Foreground);
        itens.Single(i => i.Name == "ItemConfiguracoes").Command.Execute(null);
        Assert.Equal(["config"], acoes);

        // Sonda de render (fora do Popup): o menu com o lote ativo, nas cores do tema.
        menu.ApplyTemplate();
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        Assert.True(menu.ActualWidth >= 230 && menu.ActualHeight > 100, $"menu {menu.ActualWidth}x{menu.ActualHeight}");
        SalvarPng(menu, (int)Math.Ceiling(menu.ActualWidth), (int)Math.Ceiling(menu.ActualHeight), $"bandeja-menu-lote-{tema.ToLowerInvariant()}");
    });

    private static void SalvarPng(Visual v, int w, int h, string nome)
    {
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        if (Environment.GetEnvironmentVariable("MPDF_DIGITALIZAR_SHOTS") is not { Length: > 0 } dir) return;
        System.IO.Directory.CreateDirectory(dir);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = System.IO.File.Create(System.IO.Path.Combine(dir, nome + ".png"));
        enc.Save(fs);
    }

    [Fact]
    public void Icones_NormalEOcupado_32px_EDiferentes() => Sta(() =>
    {
        _ = Application.Current;
        var normal = IconesDaBandeja.Png(false);
        var ocupado = IconesDaBandeja.Png(true);
        Assert.NotEqual(normal, ocupado);
        var d = new PngBitmapDecoder(new System.IO.MemoryStream(ocupado), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Assert.Equal(32, d.Frames[0].PixelWidth);
        using var icone = IconesDaBandeja.Criar(true);
        Assert.Equal(32, icone.Width);
        if (Environment.GetEnvironmentVariable("MPDF_DIGITALIZAR_SHOTS") is { Length: > 0 } dir)
        {
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "bandeja-icone-normal.png"), normal);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "bandeja-icone-ocupado.png"), ocupado);
        }
    });

    [Fact] // teste no aparelho real (Tarefa 7): o TaskbarIcon descarta o Icon antigo a cada troca — voltar ao normal
           // depois de "ocupado" reusava um Icon já descartado (ObjectDisposedException no 2º clique).
    public void Bandeja_OcupadoENormalVariasVezes_NaoReusaIconeDescartado() => Sta(() =>
    {
        // Imita o TaskbarIcon (H.NotifyIcon 2.4.1): ao trocar, lê o Handle do novo e descarta o antigo. O TaskbarIcon
        // real não entra no teste porque se inscreve em Application.Current.Exit (thread da Application da suíte).
        _ = Application.Current;
        var icones = new IconesTrocaveisDaBandeja();
        System.Drawing.Icon? atual = null;
        void Aplicar(System.Drawing.Icon novo) { _ = novo.Handle; atual?.Dispose(); atual = novo; }
        foreach (var ocupado in new[] { false, true, false, true, false }) Aplicar(icones.Para(ocupado));
        atual!.Dispose();
    });

    private static void Sta(Action corpo)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { corpo(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
