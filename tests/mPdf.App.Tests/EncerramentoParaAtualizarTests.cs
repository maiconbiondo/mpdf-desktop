using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using mPdf.App.Services;
using mPdf.App.Tests.DigitalizacaoRapida;

namespace mPdf.App.Tests;

/// Revisão final C1/I1/I2: "sair para atualizar" e as decisões de saída do processo primário — com fakes (nenhum
/// instalador, nenhuma janela, nenhuma câmera). O evento global real só é criado com um nome ÚNICO de teste.
public sealed class EncerramentoParaAtualizarTests
{
    private sealed class SinalFake : ISinalDeEncerramento
    {
        private readonly ManualResetEvent _evento = new(false);
        public bool Liberado;
        public void Sinalizar() => _evento.Set();
        public void Rearmar() => _evento.Reset();
        public bool Esperar(WaitHandle parar) => WaitHandle.WaitAny([_evento, parar]) == 0;
        public bool Sinalizado => _evento.WaitOne(0);
        public void Dispose() { Liberado = true; }
    }

    private static void Esperar(Func<bool> condicao, string oQue)
    {
        for (int i = 0; i < 300 && !condicao(); i++) Thread.Sleep(10);
        Assert.True(condicao(), "não aconteceu: " + oQue);
    }

    // ---------------------------------------------------------------- ouvinte

    [Fact]
    public void Ouvinte_EntregaOSinal_UmaVezPorSinal_ENaoGiraComOEventoLigado()
    {
        var sinal = new SinalFake();
        int chamadas = 0;
        using var ouvinte = new OuvinteDeEncerramento(sinal, () => Interlocked.Increment(ref chamadas));
        sinal.Sinalizar();
        Esperar(() => Volatile.Read(ref chamadas) == 1, "1ª entrega");
        Thread.Sleep(1200); // evento continua ligado (instância que ignorou o pedido): nada de laço
        Assert.Equal(1, Volatile.Read(ref chamadas));
        sinal.Rearmar(); // o instalador rearma
        Thread.Sleep(700);
        sinal.Sinalizar(); // 2ª atualização
        Esperar(() => Volatile.Read(ref chamadas) == 2, "2ª entrega depois do rearme");
    }

    [Fact]
    public void Ouvinte_FalhaNoCallback_VaiParaOLog_ESegueEscutando()
    {
        var sinal = new SinalFake();
        var falhas = new List<Exception>();
        int chamadas = 0;
        using var ouvinte = new OuvinteDeEncerramento(sinal, () =>
        {
            if (Interlocked.Increment(ref chamadas) == 1) throw new InvalidOperationException("x");
        }, e => { lock (falhas) falhas.Add(e); });
        sinal.Sinalizar();
        Esperar(() => { lock (falhas) return falhas.Count == 1; }, "falha registrada");
        sinal.Rearmar();
        Thread.Sleep(700);
        sinal.Sinalizar();
        Esperar(() => Volatile.Read(ref chamadas) == 2, "segue escutando");
    }

    [Fact]
    public void Ouvinte_Dispose_ParaAThread_ELiberaOSinal()
    {
        var sinal = new SinalFake();
        var ouvinte = new OuvinteDeEncerramento(sinal, () => { });
        ouvinte.Dispose();
        Assert.True(sinal.Liberado);
        ouvinte.Dispose(); // idempotente
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void Politica_SoEncerraSemPendenciasNemModal(bool pendentes, bool modal, bool esperado) =>
        Assert.Equal(esperado, PoliticaDeEncerramentoParaAtualizar.PodeEncerrar(pendentes, modal));

    // ---------------------------------------------------------------- evento global real (nome único de teste)

    [Fact]
    public void SinalGlobal_CriaEAbreOMesmoEvento_DesligadoAoNascer()
    {
        var nome = @"Global\mPDF-Teste-Encerrar-" + Guid.NewGuid().ToString("N");
        using var a = SinalDeEncerramentoGlobal.AbrirOuCriar(nome);
        Assert.NotNull(a);
        using var b = SinalDeEncerramentoGlobal.AbrirOuCriar(nome); // 2ª instância (outra sessão): abre com SYNCHRONIZE
        Assert.NotNull(b);
        Assert.False(a!.Sinalizado);
        Assert.False(b!.Sinalizado);
    }

    [Fact]
    public void SinalGlobal_Dacl_SystemEAdminsSinalizam_UsuariosSoEsperam()
    {
        var regras = SinalDeEncerramentoGlobal.Seguranca().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<EventWaitHandleAccessRule>().ToDictionary(r => ((SecurityIdentifier)r.IdentityReference).Value, r => r.EventWaitHandleRights);
        Assert.Equal(EventWaitHandleRights.FullControl, regras[new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value]);
        Assert.Equal(EventWaitHandleRights.FullControl, regras[new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value]);
        var usuarios = regras[new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null).Value];
        Assert.Equal(EventWaitHandleRights.Synchronize, usuarios);
        Assert.False(usuarios.HasFlag(EventWaitHandleRights.Modify), "usuário comum não pode derrubar a instância de outro");
    }

    [Fact]
    public void NomeDoEvento_Global_ComOSufixoDoProduto()
    {
        Assert.StartsWith(@"Global\", SingleInstanceNames.EncerrarParaAtualizarEventName);
        Assert.EndsWith("C267C7BD", SingleInstanceNames.EncerrarParaAtualizarEventName);
    }

    // ---------------------------------------------------------------- SaidaDoApp

    private sealed class Roteiro
    {
        public List<string> Passos { get; } = [];
        public bool Confirma = true, Pendentes, Modal, Fecha = true;
        public DigitalizacaoRapidaFake Motor { get; } = new();

        public SaidaDoApp Criar(bool comMotor = true) => new(
            comMotor ? new MotorQueAnota(Motor, Passos) : null,
            () => { Passos.Add("confirmar"); return Confirma; },
            () => Pendentes,
            () => Modal,
            () => { Passos.Add("fechar"); return Fecha; },
            () => Passos.Add("liberar-farol"),
            () => Passos.Add("readquirir-farol"),
            e => Passos.Add("log"));
    }

    private sealed class MotorQueAnota(DigitalizacaoRapidaFake fake, List<string> passos) : mPdf.App.Services.DigitalizacaoRapida.IDigitalizacaoRapida
    {
        public event Action? EstadoMudou { add => fake.EstadoMudou += value; remove => fake.EstadoMudou -= value; }
        public mPdf.App.Services.DigitalizacaoRapida.EstadoDaDigitalizacaoRapida Estado => fake.Estado;
        public int PaginasNoLote => fake.PaginasNoLote;
        public bool LoteAtivo => fake.LoteAtivo;
        public Task AcionarAsync() => fake.AcionarAsync();
        public Task DigitalizarUmaVezAsync(mPdf.App.Services.DigitalizacaoRapida.ConfigRapida? config = null) => fake.DigitalizarUmaVezAsync(config);
        public Task CancelarLoteAsync() => fake.CancelarLoteAsync();
        public Task EncerrarAsync() { passos.Add("encerrar-motor"); return fake.EncerrarAsync(); }
        public void Reabrir() { passos.Add("reabrir-motor"); fake.Reabrir(); }
    }

    // S1 (revisão final, I2): Sair → Cancelar no documento pendente NÃO encerra o motor.
    [Fact]
    public async Task Sair_CanceladoNosDocumentos_NaoEncerraOMotor()
    {
        var r = new Roteiro { Confirma = false };
        var saida = r.Criar();
        Assert.False(await saida.SairAsync());
        Assert.Equal(["confirmar"], r.Passos);
        Assert.Equal(0, r.Motor.Encerramentos);
        Assert.False(saida.Saindo);
        Assert.True(await new Roteiro().Criar().SairAsync()); // e um Sair seguinte funciona
    }

    [Fact]
    public async Task Sair_PerguntaAntes_DepoisEncerraOMotor_DepoisFechaSemPerguntar()
    {
        var r = new Roteiro();
        Assert.True(await r.Criar().SairAsync());
        Assert.Equal(["confirmar", "encerrar-motor", "fechar"], r.Passos);
    }

    [Fact]
    public async Task Sair_JanelaNaoFechou_ReabreOMotor()
    {
        var r = new Roteiro { Fecha = false };
        var saida = r.Criar();
        Assert.False(await saida.SairAsync());
        Assert.Equal(["confirmar", "encerrar-motor", "fechar", "reabrir-motor"], r.Passos);
        Assert.False(saida.Saindo);
    }

    [Fact]
    public async Task Sair_Concorrente_SoUmaSaida()
    {
        var r = new Roteiro();
        var segura = new TaskCompletionSource();
        var saida = new SaidaDoApp(new MotorQueSegura(segura.Task), () => true, () => false, () => false,
            () => { r.Passos.Add("fechar"); return true; }, () => { }, () => { });
        var primeira = saida.SairAsync();
        Assert.False(await saida.SairAsync());
        Assert.False(await saida.AoPedidoDeAtualizacaoAsync());
        segura.SetResult();
        Assert.True(await primeira);
        Assert.Equal(["fechar"], r.Passos);
    }

    private sealed class MotorQueSegura(Task segura) : mPdf.App.Services.DigitalizacaoRapida.IDigitalizacaoRapida
    {
        public event Action? EstadoMudou { add { } remove { } }
        public mPdf.App.Services.DigitalizacaoRapida.EstadoDaDigitalizacaoRapida Estado => default;
        public int PaginasNoLote => 0;
        public bool LoteAtivo => false;
        public Task AcionarAsync() => Task.CompletedTask;
        public Task DigitalizarUmaVezAsync(mPdf.App.Services.DigitalizacaoRapida.ConfigRapida? config = null) => Task.CompletedTask;
        public Task CancelarLoteAsync() => Task.CompletedTask;
        public Task EncerrarAsync() => segura;
        public void Reabrir() { }
    }

    // I1: o botão "Atualizar" encerra o motor e solta o farol ANTES do instalador.
    [Fact]
    public async Task PrepararParaAtualizar_EncerraOMotorELiberaOFarol_NessaOrdem()
    {
        var r = new Roteiro();
        await r.Criar().PrepararParaAtualizarAsync();
        Assert.Equal(["encerrar-motor", "liberar-farol"], r.Passos);
    }

    [Fact]
    public async Task PrepararParaAtualizar_SemMotor_SoLiberaOFarol_EDesfazerVoltaAtras()
    {
        var r = new Roteiro();
        var saida = r.Criar(comMotor: false);
        await saida.PrepararParaAtualizarAsync();
        saida.DesfazerPreparo();
        Assert.Equal(["liberar-farol", "readquirir-farol"], r.Passos);
    }

    // C1: o pedido do instalador numa instância ociosa (escondida no ícone) salva o lote, solta o farol e fecha.
    [Fact]
    public async Task PedidoDoInstalador_InstanciaOciosa_EncerraLiberaEFecha()
    {
        var r = new Roteiro();
        Assert.True(await r.Criar().AoPedidoDeAtualizacaoAsync());
        Assert.Equal(["encerrar-motor", "liberar-farol", "fechar"], r.Passos);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PedidoDoInstalador_ComPendenciaOuModal_Ignora(bool pendentes, bool modal)
    {
        var r = new Roteiro { Pendentes = pendentes, Modal = modal };
        Assert.False(await r.Criar().AoPedidoDeAtualizacaoAsync());
        Assert.Equal(["log"], r.Passos);
        Assert.Equal(0, r.Motor.Encerramentos);
    }

    [Fact]
    public async Task PedidoDoInstalador_JanelaNaoFechou_DesfazOPreparo()
    {
        var r = new Roteiro { Fecha = false };
        var saida = r.Criar();
        Assert.False(await saida.AoPedidoDeAtualizacaoAsync());
        Assert.Equal(["encerrar-motor", "liberar-farol", "fechar", "reabrir-motor", "readquirir-farol"], r.Passos);
        Assert.False(saida.Saindo);
    }
}
