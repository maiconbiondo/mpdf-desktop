using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace mPdf.App.Services;

/// Revisão final C1 — "sair para atualizar". Com "Iniciar com o Windows", uma instância escondida no ícone da bandeja
/// segura o farol `Global\mPDF-Update-Mutex-…` (<see cref="SingleInstanceNames.UpdateAppMutexName"/>) desde o login; a
/// atualização silenciosa (`/update` do RMM) e a desinstalação silenciosa encontravam o farol e CANCELAVAM.
///
/// Mecanismo: um evento nomeado GLOBAL (<see cref="SingleInstanceNames.EncerrarParaAtualizarEventName"/>, manual-reset)
/// que TODA instância de TODA sessão escuta (<see cref="OuvinteDeEncerramento"/>). O `[Code]` do mpdf.iss (InitializeSetup
/// e InitializeUninstall) abre o evento, sinaliza, espera o farol sumir (prazo limitado) e o rearma (ResetEvent). Cada
/// instância, ao sinal, decide por <see cref="PoliticaDeEncerramentoParaAtualizar"/>: sem documento pendente nem janela
/// modal, salva o lote aberto (o motor nunca perde páginas), solta câmera/atalho/farol e sai (ver
/// <see cref="SaidaDoApp.AoPedidoDeAtualizacaoAsync"/>). Com documento pendente, ignora — perder trabalho não salvo é
/// pior que adiar a atualização (o instalador interativo pede para fechar; o silencioso falha e o RMM tenta de novo).
public interface ISinalDeEncerramento : IDisposable
{
    /// Bloqueia até o sinal (true) ou até `parar` ser sinalizado (false).
    bool Esperar(WaitHandle parar);

    /// O sinal ainda está ligado (o instalador ainda não rearmou).
    bool Sinalizado { get; }
}

/// O evento global real. DACL explícita: SYSTEM e Administradores podem sinalizar (o instalador roda elevado ou como
/// SYSTEM); usuários autenticados só podem ESPERAR (abrir com SYNCHRONIZE) — um usuário comum não derruba a instância de
/// outro usuário. Quem cria primeiro (qualquer sessão) define a DACL; as demais instâncias abrem com SYNCHRONIZE.
public sealed class SinalDeEncerramentoGlobal : ISinalDeEncerramento
{
    private readonly EventWaitHandle _evento;

    private SinalDeEncerramentoGlobal(EventWaitHandle evento) => _evento = evento;

    /// Melhor esforço: null se o evento não pôde ser aberto nem criado (o app abre do mesmo jeito; só perde o
    /// encerramento pedido pelo instalador nesta sessão). Nunca lança.
    public static SinalDeEncerramentoGlobal? AbrirOuCriar(string nome, Action<Exception>? registrarFalha = null)
    {
        // Abrir primeiro (outra sessão pode ter criado com a DACL restrita: criar por cima pede acesso total e é negado);
        // a corrida "sumiu entre o abrir e o criar" ganha mais duas voltas.
        for (int tentativa = 0; ; tentativa++)
        {
            try
            {
                if (EventWaitHandleAcl.TryOpenExisting(nome, EventWaitHandleRights.Synchronize, out var existente))
                    return new SinalDeEncerramentoGlobal(existente!);
                return new SinalDeEncerramentoGlobal(EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, nome, out _, Seguranca()));
            }
            catch (UnauthorizedAccessException) when (tentativa < 2) { /* criado por outra sessão no meio: abre de novo */ }
            catch (Exception ex)
            {
                (registrarFalha ?? CrashLog.Append)(ex);
                return null;
            }
        }
    }

    internal static EventWaitHandleSecurity Seguranca()
    {
        var s = new EventWaitHandleSecurity();
        s.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            EventWaitHandleRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        return s;
    }

    public bool Esperar(WaitHandle parar) => WaitHandle.WaitAny([_evento, parar]) == 0;

    public bool Sinalizado => _evento.WaitOne(0);

    public void Dispose() => _evento.Dispose();
}

/// Thread de fundo que escuta o sinal e chama `aoSinal` (quem chama leva para a UI). Depois de um sinal, espera o
/// instalador rearmar o evento antes de escutar de novo — uma instância que IGNOROU o pedido (documento pendente) não
/// gira em laço sobre um evento que continua ligado.
public sealed class OuvinteDeEncerramento : IDisposable
{
    public static readonly TimeSpan IntervaloAteORearme = TimeSpan.FromMilliseconds(500);

    private readonly ISinalDeEncerramento _sinal;
    private readonly Action _aoSinal;
    private readonly Action<Exception> _registrarFalha;
    private readonly ManualResetEvent _parar = new(false);
    private readonly Thread _thread;
    private int _liberado;

    public OuvinteDeEncerramento(ISinalDeEncerramento sinal, Action aoSinal, Action<Exception>? registrarFalha = null)
    {
        _sinal = sinal ?? throw new ArgumentNullException(nameof(sinal));
        _aoSinal = aoSinal ?? throw new ArgumentNullException(nameof(aoSinal));
        _registrarFalha = registrarFalha ?? CrashLog.Append;
        _thread = new Thread(Laco) { IsBackground = true, Name = "mPDF: encerrar para atualizar" };
        _thread.Start();
    }

    /// Quantos sinais já foram entregues (testes/diagnóstico).
    public int Entregues { get; private set; }

    private void Laco()
    {
        try
        {
            while (_sinal.Esperar(_parar))
            {
                Entregues++;
                try { _aoSinal(); }
                catch (Exception ex) { _registrarFalha(ex); }
                while (_sinal.Sinalizado)
                    if (_parar.WaitOne(IntervaloAteORearme)) return;
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or AbandonedMutexException) { _registrarFalha(ex); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _liberado, 1) == 1) return;
        _parar.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
        _sinal.Dispose();
        _parar.Dispose();
    }
}

/// Decisão pura do pedido de encerramento vindo do instalador.
public static class PoliticaDeEncerramentoParaAtualizar
{
    /// Sai só sem nada que exija o usuário: documento pendente (sujo/convertido/salvando) ou janela modal aberta
    /// (Digitalizar com páginas, assinatura, configurações) = ignora o pedido.
    public static bool PodeEncerrar(bool documentosPendentes, bool janelaModalAberta) => !documentosPendentes && !janelaModalAberta;
}
