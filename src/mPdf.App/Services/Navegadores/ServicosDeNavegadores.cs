using System.ComponentModel;
using System.Diagnostics;

namespace mPdf.App.Services.Navegadores;

/// Resultado do comando elevado (UAC). `Cancelado` = a pessoa recusou a permissão do Windows; `TempoEsgotado` = o
/// processo elevado não terminou dentro do prazo (não se sabe o que mudou: quem chama relê o registro).
public sealed record ResultadoElevado(bool Cancelado, int Codigo, bool TempoEsgotado = false);

/// O que as Configurações e o convite precisam do Windows, num pacote substituível. Produção: <see cref="Atual"/> é
/// posto pelo App.OnStartup só no lançamento NORMAL (janela); fora dele (testes, sondas STA que constroem a MainWindow
/// ou o diálogo direto) vale <see cref="Inertes"/> — nada lê o registro real, nada pede UAC, nada abre o Settings.
/// Mesmo padrão de ServicosDaConfigDigitalizacao.
public sealed class ServicosDeNavegadores
{
    public required Func<EstadoDosNavegadores> LerPoliticas { get; init; }
    public required Func<SituacaoLeitorPadrao> LerLeitorPadrao { get; init; }
    /// Roda o comando elevado. O IntPtr é a janela dona do prompt do UAC (zero = sem dona).
    public required Func<ComandoNavegadores, IntPtr, Task<ResultadoElevado>> ExecutarElevado { get; init; }
    public required Action<string> AbrirUri { get; init; }
    public required string UriDaTelaDePadroes { get; init; }

    public static ServicosDeNavegadores? Atual { get; set; }

    public static ServicosDeNavegadores Inertes() => new()
    {
        LerPoliticas = () => EstadoDosNavegadores.Desligado,
        LerLeitorPadrao = () => SituacaoLeitorPadrao.SemAssociacao,
        ExecutarElevado = (_, _) => Task.FromResult(new ResultadoElevado(Cancelado: true, Codigo: -1)),
        AbrirUri = _ => { },
        UriDaTelaDePadroes = "ms-settings:defaultapps",
    };

    public static ServicosDeNavegadores DoWindows()
    {
        var executor = new ExecutorElevado(
            Environment.ProcessPath ?? throw new InvalidOperationException("Caminho do mPDF desconhecido."),
            ProcessoDoWindows.Iniciar, ExecutorElevado.PrazoPadrao);
        return new()
        {
            LerPoliticas = () => new GravadorDePoliticas(new RegistroDaMaquinaWindows()).Ler(),
            LerLeitorPadrao = () => LeitorPadraoPdf.Situacao(new FonteDaAssociacaoPdfWindows()),
            ExecutarElevado = executor.ExecutarAsync,
            AbrirUri = AbrirUriDoWindows,
            UriDaTelaDePadroes = LeitorPadraoPdf.UriDaTelaDePadroes(Environment.OSVersion.Version),
        };
    }

    private static void AbrirUriDoWindows(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Settings bloqueado por política, ou URI com parâmetro desconhecido num Windows antigo: tenta a lista geral.
            CrashLog.Append(ex);
            if (uri != "ms-settings:defaultapps")
            {
                try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
                catch (Exception ex2) when (ex2 is Win32Exception or InvalidOperationException) { CrashLog.Append(ex2); }
            }
        }
    }
}

/// Processo iniciado (fake nos testes; <see cref="ProcessoDoWindows"/> em produção).
public interface IProcessoIniciado : IDisposable
{
    Task EsperarAsync(CancellationToken ct);
    int CodigoDeSaida { get; }
}

/// Roda o PRÓPRIO exe com `--navegadores=...` elevado (UAC). O filho sai antes de qualquer janela/instância única
/// (App.OnStartup — ver LinhaDeComandoNavegadores).
///  - O início vai para FORA da thread que chama (Task.Run): com `runas`, o ShellExecuteEx só volta quando a pessoa
///    responde ao UAC; na thread da UI isso congelava as janelas ("Não está respondendo"). Fora da STA, o .NET usa uma
///    thread STA própria para o ShellExecute.
///  - A janela dona vai no ShellExecuteEx (`ErrorDialog` + `ErrorDialogParentHandle`: é a única forma de o .NET passar o
///    hwnd): sem dona, o prompt do UAC pode abrir atrás e só piscar na barra de tarefas.
///  - Prazo para o filho terminar (<see cref="PrazoPadrao"/>): estourou = `TempoEsgotado` (a chave não fica presa).
public sealed class ExecutorElevado
{
    public static readonly TimeSpan PrazoPadrao = TimeSpan.FromSeconds(60);
    private const int ErroCanceladoPeloUsuario = 1223; // ERROR_CANCELLED: o UAC foi recusado

    private readonly string _exe;
    private readonly Func<ProcessStartInfo, IProcessoIniciado?> _iniciar;
    private readonly TimeSpan _prazo;

    public ExecutorElevado(string exe, Func<ProcessStartInfo, IProcessoIniciado?> iniciar, TimeSpan prazo)
    {
        _exe = exe;
        _iniciar = iniciar;
        _prazo = prazo;
    }

    public static ProcessStartInfo Montar(string exe, ComandoNavegadores comando, IntPtr janelaDona) =>
        new(exe, LinhaDeComandoNavegadores.Argumento(comando))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            ErrorDialog = janelaDona != IntPtr.Zero,
            ErrorDialogParentHandle = janelaDona,
        };

    public async Task<ResultadoElevado> ExecutarAsync(ComandoNavegadores comando, IntPtr janelaDona)
    {
        var psi = Montar(_exe, comando, janelaDona);
        IProcessoIniciado? processo;
        try
        {
            processo = await Task.Run(() => _iniciar(psi));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErroCanceladoPeloUsuario)
        {
            return new ResultadoElevado(Cancelado: true, Codigo: -1);
        }
        if (processo is null) return new ResultadoElevado(Cancelado: true, Codigo: -1);
        using (processo)
        {
            using var cts = new CancellationTokenSource(_prazo);
            try { await processo.EsperarAsync(cts.Token); }
            catch (OperationCanceledException) { return new ResultadoElevado(false, -1, TempoEsgotado: true); }
            return new ResultadoElevado(false, processo.CodigoDeSaida);
        }
    }
}

/// <see cref="IProcessoIniciado"/> sobre System.Diagnostics.Process.
public sealed class ProcessoDoWindows : IProcessoIniciado
{
    private readonly Process _p;
    private ProcessoDoWindows(Process p) => _p = p;

    public static IProcessoIniciado? Iniciar(ProcessStartInfo psi) =>
        Process.Start(psi) is { } p ? new ProcessoDoWindows(p) : null;

    public Task EsperarAsync(CancellationToken ct) => _p.WaitForExitAsync(ct);
    public int CodigoDeSaida => _p.ExitCode;
    public void Dispose() => _p.Dispose();
}
