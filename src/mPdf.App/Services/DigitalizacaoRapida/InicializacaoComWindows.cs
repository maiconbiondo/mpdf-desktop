using Microsoft.Win32;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// O pedaço do registro que o "Iniciar com o Windows" toca — atrás de interface para os testes NUNCA escreverem no
/// HKCU\…\Run real da máquina.
public interface IRegistroDeInicializacao
{
    string? Ler(string nome);

    void Gravar(string nome, string valor);

    void Apagar(string nome);
}

/// Produção: HKCU\Software\Microsoft\Windows\CurrentVersion\Run (por usuário, sem elevação).
public sealed class RegistroRunHkcu : IRegistroDeInicializacao
{
    public const string Chave = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Ler(string nome)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Chave, writable: false);
        return k?.GetValue(nome) as string;
    }

    public void Gravar(string nome, string valor)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Chave, writable: true);
        k.SetValue(nome, valor, RegistryValueKind.String);
    }

    public void Apagar(string nome)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Chave, writable: true);
        k?.DeleteValue(nome, throwOnMissingValue: false);
    }
}

/// Registro em memória — o padrão quando não há serviços de produção (testes, sondas): nada toca o registro real.
public sealed class RegistroEmMemoria : IRegistroDeInicializacao
{
    public Dictionary<string, string> Valores { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Ler(string nome) => Valores.TryGetValue(nome, out var v) ? v : null;
    public void Gravar(string nome, string valor) => Valores[nome] = valor;
    public void Apagar(string nome) => Valores.Remove(nome);
}

/// Digitalizar (Tarefa 6): "Iniciar com o Windows" — valor `mPDF` = `"&lt;exe&gt;" --bandeja` no Run do HKCU. O app escreve
/// ao ligar a opção e apaga ao desligar; na inicialização <see cref="Sincronizar"/> reescreve o valor se o .exe mudou
/// de lugar (reinstalação em outra pasta) e apaga um valor que sobrou com a opção desligada. A desinstalação apaga o
/// valor pelo Inno (`[Registry] … uninsdeletevalue`, ver mpdf.iss).
public sealed class InicializacaoComWindows
{
    public const string NomeDoValor = "mPDF";
    public const string ArgumentoBandeja = "--bandeja";

    private readonly IRegistroDeInicializacao _registro;
    private readonly string _exe;

    public InicializacaoComWindows(IRegistroDeInicializacao registro, string caminhoDoExe)
    {
        _registro = registro ?? throw new ArgumentNullException(nameof(registro));
        if (string.IsNullOrWhiteSpace(caminhoDoExe)) throw new ArgumentException("Caminho do executável vazio.", nameof(caminhoDoExe));
        _exe = caminhoDoExe;
    }

    public string ValorEsperado => $"\"{_exe}\" {ArgumentoBandeja}";

    public bool Ligado => _registro.Ler(NomeDoValor) is not null;

    /// Liga/desliga. Devolve true se o registro mudou.
    public bool Aplicar(bool ligar)
    {
        var atual = _registro.Ler(NomeDoValor);
        if (ligar)
        {
            if (string.Equals(atual, ValorEsperado, StringComparison.OrdinalIgnoreCase)) return false;
            _registro.Gravar(NomeDoValor, ValorEsperado);
            return true;
        }
        if (atual is null) return false;
        _registro.Apagar(NomeDoValor);
        return true;
    }

    /// Na inicialização: deixa o registro de acordo com a config (corrige o caminho de um .exe que mudou de lugar).
    /// Nunca lança — falha de registro vai para o registro de falhas e o app segue.
    /// Revisão final (Minor 14): só a cópia INSTALADA (`esteExeEhOInstalado`) reescreve o Run — um build de bin\Debug ou
    /// uma cópia portátil com o config compartilhado não pode apontar o login do usuário para si. Uma cópia não
    /// instalada só apaga um valor que aponta para um .exe que não existe mais (sobra de desinstalação por outro usuário).
    public bool Sincronizar(bool ligadoNaConfig, bool esteExeEhOInstalado, Func<string, bool> arquivoExiste,
        Action<Exception>? registrarFalha = null)
    {
        ArgumentNullException.ThrowIfNull(arquivoExiste);
        try
        {
            if (esteExeEhOInstalado) return Aplicar(ligadoNaConfig);
            var atual = _registro.Ler(NomeDoValor);
            if (atual is null || ExeDoValor(atual) is not { } exe || arquivoExiste(exe)) return false;
            _registro.Apagar(NomeDoValor);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            (registrarFalha ?? CrashLog.Append)(ex);
            return false;
        }
    }

    /// O .exe de um valor `"C:\…\mPdf.App.exe" --bandeja` (entre aspas) ou sem aspas até o 1º espaço.
    internal static string? ExeDoValor(string valor)
    {
        var v = valor.Trim();
        if (v.StartsWith('"'))
        {
            int fim = v.IndexOf('"', 1);
            return fim > 1 ? v[1..fim] : null;
        }
        int espaco = v.IndexOf(' ');
        return espaco > 0 ? v[..espaco] : v.Length > 0 ? v : null;
    }

    /// A cópia instalada pelo Inno tem o desinstalador ao lado (`unins000.exe` em `{app}`).
    public static bool EhCopiaInstalada(string caminhoDoExe) =>
        System.IO.Path.GetDirectoryName(caminhoDoExe) is { } pasta && System.IO.File.Exists(System.IO.Path.Combine(pasta, "unins000.exe"));

    /// Forma antiga (testes antigos): trata este .exe como o instalado.
    public bool Sincronizar(bool ligadoNaConfig, Action<Exception>? registrarFalha = null)
    {
        try { return Aplicar(ligadoNaConfig); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            (registrarFalha ?? CrashLog.Append)(ex);
            return false;
        }
    }
}
