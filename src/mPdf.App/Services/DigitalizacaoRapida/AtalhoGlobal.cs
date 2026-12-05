using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace mPdf.App.Services.DigitalizacaoRapida;

public enum ResultadoDoAtalho { Registrado, EmUso, Falhou }

/// Atalho global do Windows atrás de interface — os testes NUNCA registram um atalho de verdade (ele roubaria a
/// combinação de todos os apps da máquina enquanto a suíte roda).
public interface IAtalhoGlobal : IDisposable
{
    /// Troca o atalho registrado por este (desregistra o anterior). EmUso = Win32 1409 (outro programa já tem).
    ResultadoDoAtalho Registrar(AtalhoTeclado atalho);

    void Desregistrar();

    /// Sonda: registra e desregistra num id próprio, sem mexer no atalho ativo.
    bool EstaDisponivel(AtalhoTeclado atalho);

    /// Disparado na thread da UI (o laço de mensagens da janela só-de-mensagens).
    event Action? Pressionado;
}

/// Inerte: o padrão sem serviços de produção (testes/sondas). Nunca chama o Win32.
public sealed class AtalhoGlobalInerte : IAtalhoGlobal
{
    public ResultadoDoAtalho Registrar(AtalhoTeclado atalho) => ResultadoDoAtalho.Registrado;
    public void Desregistrar() { }
    public bool EstaDisponivel(AtalhoTeclado atalho) => true;
    public event Action? Pressionado { add { } remove { } }
    public void Dispose() { }
}

/// Produção: `RegisterHotKey` numa janela SÓ-DE-MENSAGENS (HWND_MESSAGE) da instância primária — independente da
/// MainWindow (que pode nem existir/estar escondida no modo bandeja). WM_HOTKEY chega pelo hook do HwndSource.
/// MOD_NOREPEAT: segurar a tecla não dispara em rajada. Spike A §9.3: conflito = ERROR_HOTKEY_ALREADY_REGISTERED (1409).
public sealed class AtalhoGlobalWin32 : IAtalhoGlobal
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
    private const int IdAtivo = 0x6D50; // "mP"
    private const int IdSonda = 0x6D51;

    private readonly HwndSource _janela;
    private bool _registrado, _liberado;

    public AtalhoGlobalWin32()
    {
        _janela = new HwndSource(new HwndSourceParameters("mPDF-atalho-global")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        });
        _janela.AddHook(Gancho);
    }

    public event Action? Pressionado;

    public ResultadoDoAtalho Registrar(AtalhoTeclado atalho)
    {
        Desregistrar();
        if (RegisterHotKey(_janela.Handle, IdAtivo, (uint)atalho.Modificadores | MOD_NOREPEAT, (uint)atalho.CodigoVirtual))
        {
            _registrado = true;
            return ResultadoDoAtalho.Registrado;
        }
        return Marshal.GetLastWin32Error() == ERROR_HOTKEY_ALREADY_REGISTERED ? ResultadoDoAtalho.EmUso : ResultadoDoAtalho.Falhou;
    }

    public void Desregistrar()
    {
        if (!_registrado) return;
        UnregisterHotKey(_janela.Handle, IdAtivo);
        _registrado = false;
    }

    public bool EstaDisponivel(AtalhoTeclado atalho)
    {
        if (!RegisterHotKey(_janela.Handle, IdSonda, (uint)atalho.Modificadores | MOD_NOREPEAT, (uint)atalho.CodigoVirtual))
            return false;
        UnregisterHotKey(_janela.Handle, IdSonda);
        return true;
    }

    private IntPtr Gancho(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == IdAtivo)
        {
            handled = true;
            Pressionado?.Invoke();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_liberado) return;
        _liberado = true;
        Desregistrar();
        _janela.RemoveHook(Gancho);
        _janela.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

/// Digitalizar (Tarefa 6): o atalho global da config — registra, avisa conflito (notificação pt-BR + aviso na aba de
/// configurações via <see cref="Conflito"/>), re-registra quando a config muda e desregistra no Sair.
public sealed class GerenciadorDeAtalho : IDisposable
{
    private readonly IAtalhoGlobal _atalho;
    private readonly INotificadorDigitalizacao? _notificador;

    public GerenciadorDeAtalho(IAtalhoGlobal atalho, INotificadorDigitalizacao? notificador)
    {
        _atalho = atalho ?? throw new ArgumentNullException(nameof(atalho));
        _notificador = notificador;
        _atalho.Pressionado += AoPressionar;
    }

    public event Action? Pressionado;

    /// Atalho registrado com sucesso agora (null = nenhum).
    public AtalhoTeclado? Ativo { get; private set; }

    /// Frase pt-BR do conflito do atalho da config (null = sem conflito).
    public string? Conflito { get; private set; }

    public static string MensagemDeConflito(AtalhoTeclado a) =>
        $"O atalho {a} já está em uso por outro programa. Escolha outro em Configurações > Digitalização.";

    public static string MensagemDeFalha(AtalhoTeclado a) =>
        $"Não foi possível ativar o atalho {a}. Escolha outro em Configurações > Digitalização.";

    /// Registra o atalho da config (null = sem atalho). `avisar` = notificação do Windows no conflito (na inicialização
    /// e ao salvar; a aba mostra o aviso de qualquer forma).
    public ResultadoDoAtalho? Aplicar(AtalhoTeclado? atalho, bool avisar)
    {
        if (atalho is not null && atalho == Ativo && !_suspenso) { Conflito = null; return ResultadoDoAtalho.Registrado; }
        _suspenso = false;
        _atalho.Desregistrar();
        Ativo = null;
        Conflito = null;
        if (atalho is null) return null;
        var r = _atalho.Registrar(atalho);
        if (r == ResultadoDoAtalho.Registrado) { Ativo = atalho; return r; }
        Conflito = r == ResultadoDoAtalho.EmUso ? MensagemDeConflito(atalho) : MensagemDeFalha(atalho);
        if (avisar) _notificador?.Aviso(Conflito);
        return r;
    }

    /// Para a caixa de captura: o atalho que JÁ é nosso conta como disponível.
    public bool EstaDisponivel(AtalhoTeclado atalho) => atalho == Ativo || _atalho.EstaDisponivel(atalho);

    private bool _suspenso;

    /// Revisão final I12: a caixa de captura das Configurações ganhou o foco. Com o `RegisterHotKey` ativo, o Windows
    /// consome a combinação como WM_HOTKEY: a caixa não a recebe e uma Digitalização rápida dispara (a câmera liga).
    /// Solta o registro sem esquecer o atalho (<see cref="Ativo"/> continua "nosso" para a disponibilidade).
    public void Suspender()
    {
        if (_suspenso || Ativo is null) return;
        _atalho.Desregistrar();
        _suspenso = true;
    }

    /// A caixa perdeu o foco (ou o diálogo fechou): registra de novo. Outro programa pegou a combinação no meio =
    /// conflito, como na inicialização (o aviso aparece na aba).
    public void Retomar()
    {
        if (!_suspenso) return;
        _suspenso = false;
        if (Ativo is not { } atalho) return;
        if (_atalho.Registrar(atalho) == ResultadoDoAtalho.Registrado) return;
        Ativo = null;
        Conflito = MensagemDeConflito(atalho);
    }

    private void AoPressionar() => Pressionado?.Invoke();

    public void Dispose()
    {
        _atalho.Pressionado -= AoPressionar;
        _atalho.Desregistrar();
        Ativo = null;
    }
}
