using System.Windows.Input;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// Modificadores do atalho global — os valores SÃO os de `RegisterHotKey` (MOD_ALT 1, MOD_CONTROL 2, MOD_SHIFT 4,
/// MOD_WIN 8), então passam direto para o Win32.
[Flags]
public enum ModificadoresDoAtalho
{
    Nenhum = 0,
    Alt = 0x1,
    Ctrl = 0x2,
    Shift = 0x4,
    Win = 0x8,
}

/// Resultado de uma tecla apertada na caixa de captura do atalho (aba Digitalização): ou um atalho completo, ou um
/// erro pt-BR, ou ainda capturando (só o modificador foi apertado até agora — `Parcial` = "Ctrl+…").
public sealed record CapturaDeAtalho(AtalhoTeclado? Atalho, string? Erro, string? Parcial);

/// Digitalizar (Tarefa 6): atalho global da Digitalização rápida. Texto canônico "Ctrl+Alt+Shift+Win+Tecla" (ordem fixa)
/// é o que vai para o AppConfig. Exige Ctrl, Alt ou Win: Shift sozinho roubaria a letra maiúscula de todos os apps.
public sealed record AtalhoTeclado(ModificadoresDoAtalho Modificadores, Key Tecla)
{
    public const string ErroSemModificador = "Use Ctrl, Alt ou Win junto com a tecla.";

    /// Atalhos da própria janela do mPDF (MainWindow): registrados como atalho GLOBAL, o Windows consumiria a tecla
    /// antes do app e o comando do mPDF pararia de funcionar sem aviso (ex.: Ctrl+G = Ir para a página).
    public static IReadOnlyCollection<AtalhoTeclado> AtalhosDoApp { get; } = new[]
    {
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.O),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.S),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.P),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.F),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.G),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.Z),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.Y),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.C),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl, Key.V),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.S),
        new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.D),
    };

    public static string ErroAtalhoDoApp(AtalhoTeclado a) => $"{a} é um atalho do próprio mPDF. Escolha outro.";

    /// Ctrl+Alt+D (decisão aprovada; Ctrl+Shift+D fica para o atalho interno "Digitalizar…" da janela).
    public static AtalhoTeclado Padrao { get; } = new(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt, Key.D);

    public int CodigoVirtual => KeyInterop.VirtualKeyFromKey(Tecla);

    public static bool Valido(ModificadoresDoAtalho mods, Key tecla) =>
        (mods & (ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt | ModificadoresDoAtalho.Win)) != 0
        && tecla != Key.None && !EhModificador(tecla) && KeyInterop.VirtualKeyFromKey(tecla) != 0;

    public override string ToString()
    {
        var partes = new List<string>(5);
        if (Modificadores.HasFlag(ModificadoresDoAtalho.Ctrl)) partes.Add("Ctrl");
        if (Modificadores.HasFlag(ModificadoresDoAtalho.Alt)) partes.Add("Alt");
        if (Modificadores.HasFlag(ModificadoresDoAtalho.Shift)) partes.Add("Shift");
        if (Modificadores.HasFlag(ModificadoresDoAtalho.Win)) partes.Add("Win");
        partes.Add(NomeDaTecla(Tecla));
        return string.Join("+", partes);
    }

    public static bool TryParse(string? texto, out AtalhoTeclado atalho)
    {
        atalho = Padrao;
        if (string.IsNullOrWhiteSpace(texto)) return false;
        var mods = ModificadoresDoAtalho.Nenhum;
        Key? tecla = null;
        foreach (var bruta in texto.Split('+'))
        {
            var p = bruta.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModificadoresDoAtalho.Ctrl; continue;
                case "alt": mods |= ModificadoresDoAtalho.Alt; continue;
                case "shift": mods |= ModificadoresDoAtalho.Shift; continue;
                case "win": case "windows": mods |= ModificadoresDoAtalho.Win; continue;
            }
            if (tecla is not null || !TeclaDoNome(p, out var k)) return false;
            tecla = k;
        }
        if (tecla is not { } t || !Valido(mods, t)) return false;
        atalho = new AtalhoTeclado(mods, t);
        return true;
    }

    /// Uma tecla apertada na caixa de captura (já normalizada: Key.System -> SystemKey).
    public static CapturaDeAtalho DaCaptura(ModifierKeys teclado, Key tecla)
    {
        var mods = ModificadoresDoAtalho.Nenhum;
        if (teclado.HasFlag(ModifierKeys.Control)) mods |= ModificadoresDoAtalho.Ctrl;
        if (teclado.HasFlag(ModifierKeys.Alt)) mods |= ModificadoresDoAtalho.Alt;
        if (teclado.HasFlag(ModifierKeys.Shift)) mods |= ModificadoresDoAtalho.Shift;
        if (teclado.HasFlag(ModifierKeys.Windows)) mods |= ModificadoresDoAtalho.Win;
        if (EhModificador(tecla) || tecla == Key.None)
        {
            var parcial = new AtalhoTeclado(mods, Key.None).ToString();
            return new CapturaDeAtalho(null, null, parcial.Replace("None", "…", StringComparison.Ordinal));
        }
        if (!Valido(mods, tecla)) return new CapturaDeAtalho(null, ErroSemModificador, null);
        var atalho = new AtalhoTeclado(mods, tecla);
        if (AtalhosDoApp.Contains(atalho)) return new CapturaDeAtalho(null, ErroAtalhoDoApp(atalho), null);
        return new CapturaDeAtalho(atalho, null, null);
    }

    private static bool EhModificador(Key k) => k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    private static string NomeDaTecla(Key k) => k switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (k - Key.D0))).ToString(),
        _ => k.ToString(),
    };

    private static bool TeclaDoNome(string nome, out Key k)
    {
        if (nome.Length == 1 && char.IsDigit(nome[0])) { k = Key.D0 + (nome[0] - '0'); return true; }
        if (Enum.TryParse(nome, true, out k) && Enum.IsDefined(k) && !int.TryParse(nome, out _)) return true;
        k = Key.None;
        return false;
    }
}
