using System.ComponentModel;
using System.Diagnostics;
using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// O executor do UAC com um "iniciar" falso que reproduz o ShellExecuteEx(runas) SÍNCRONO (só volta quando a pessoa
/// responde): a chamada não pode prender a thread que chama (a da UI), e o hwnd da janela dona vai no ShellExecute.
public class ExecutorElevadoTests
{
    private sealed class ProcessoFalso(int codigo, bool nuncaTermina = false) : IProcessoIniciado
    {
        public bool Descartado { get; private set; }
        public Task EsperarAsync(CancellationToken ct) => nuncaTermina ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        public int CodigoDeSaida => codigo;
        public void Dispose() => Descartado = true;
    }

    [Fact] // o "UAC" segura o início: quem chama recebe a Task na hora e o início roda em OUTRA thread
    public async Task Iniciar_ForaDaThreadQueChama_ENaoBloqueia()
    {
        using var respondeu = new ManualResetEventSlim();
        int threadDoInicio = -1;
        var exec = new ExecutorElevado("mpdf.exe", psi =>
        {
            threadDoInicio = Environment.CurrentManagedThreadId;
            respondeu.Wait(TimeSpan.FromSeconds(10)); // ShellExecuteEx esperando a resposta do UAC
            return new ProcessoFalso(0);
        }, TimeSpan.FromSeconds(5));

        var sw = Stopwatch.StartNew();
        var tarefa = exec.ExecutarAsync(ComandoNavegadores.Ligar, IntPtr.Zero);
        sw.Stop();

        Assert.False(tarefa.IsCompleted);
        Assert.True(sw.ElapsedMilliseconds < 2000, "a chamada prendeu a thread que chama");
        respondeu.Set();
        var r = await tarefa;
        Assert.NotEqual(Environment.CurrentManagedThreadId, threadDoInicio);
        Assert.Equal(new ResultadoElevado(false, 0), r);
    }

    [Fact] // runas, argumento certo, janela dona passada (ErrorDialog é o único jeito do .NET entregar o hwnd)
    public void Montar_RunasComJanelaDona()
    {
        var psi = ExecutorElevado.Montar(@"C:\mPDF\mPdf.App.exe", ComandoNavegadores.Desligar, new IntPtr(0x1234));
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.Equal("--navegadores=desligar", psi.Arguments);
        Assert.True(psi.ErrorDialog);
        Assert.Equal(new IntPtr(0x1234), psi.ErrorDialogParentHandle);
    }

    [Fact]
    public async Task UacRecusado_Cancelado()
    {
        var exec = new ExecutorElevado("x", _ => throw new Win32Exception(1223), TimeSpan.FromSeconds(5));
        Assert.True((await exec.ExecutarAsync(ComandoNavegadores.Ligar, IntPtr.Zero)).Cancelado);
    }

    [Fact] // outra falha do Win32 sobe para a VM (que mostra mensagem e loga)
    public async Task OutraFalha_Propaga()
    {
        var exec = new ExecutorElevado("x", _ => throw new Win32Exception(2), TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<Win32Exception>(() => exec.ExecutarAsync(ComandoNavegadores.Ligar, IntPtr.Zero));
    }

    [Fact]
    public async Task Codigo_DoProcesso_EDescarta()
    {
        var p = new ProcessoFalso(5);
        var exec = new ExecutorElevado("x", _ => p, TimeSpan.FromSeconds(5));
        Assert.Equal(5, (await exec.ExecutarAsync(ComandoNavegadores.Ligar, IntPtr.Zero)).Codigo);
        Assert.True(p.Descartado);
    }

    [Fact] // filho travado: estoura o prazo em vez de prender a chave para sempre
    public async Task FilhoTravado_TempoEsgotado()
    {
        var exec = new ExecutorElevado("x", _ => new ProcessoFalso(0, nuncaTermina: true), TimeSpan.FromMilliseconds(100));
        var r = await exec.ExecutarAsync(ComandoNavegadores.Ligar, IntPtr.Zero);
        Assert.True(r.TempoEsgotado);
        Assert.False(r.Cancelado);
    }

    [Fact]
    public void PrazoPadrao_UmMinuto() => Assert.Equal(TimeSpan.FromSeconds(60), ExecutorElevado.PrazoPadrao);
}
