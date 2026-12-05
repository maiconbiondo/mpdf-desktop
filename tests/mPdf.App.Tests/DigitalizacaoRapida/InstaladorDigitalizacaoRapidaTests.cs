using System.IO;
using System.Text.RegularExpressions;
using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): guarda estrutural do mpdf.iss — a desinstalação apaga o valor `mPDF` do Run do HKCU
/// ("Iniciar com o Windows") e roda `--limpar-notificacoes` (registro do toast). Nomes vêm das constantes do código,
/// para o instalador e o app não divergirem.
public sealed class InstaladorDigitalizacaoRapidaTests
{
    private static string Iss()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "mPdf.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "tools", "installer", "mpdf.iss"));
    }

    private static string Secao(string iss, string nome)
    {
        var m = Regex.Match(iss, @"^\[" + Regex.Escape(nome) + @"\]\s*$(?<corpo>.*?)(?=^\[[A-Za-z]+\]\s*$|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(m.Success, $"seção [{nome}] ausente");
        return m.Groups["corpo"].Value;
    }

    private static IEnumerable<string> Linhas(string corpo) =>
        corpo.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith(';'));

    [Fact]
    public void Desinstalar_ApagaOValorDoRun_SemCriarNada()
    {
        var registro = Secao(Iss(), "Registry");
        var linha = Assert.Single(Linhas(registro), l => l.Contains(@"CurrentVersion\Run", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("Root: HKCU;", linha);
        Assert.Contains("Subkey: \"" + RegistroRunHkcu.Chave + "\"", linha);
        Assert.Contains("ValueName: \"" + InicializacaoComWindows.NomeDoValor + "\"", linha);
        Assert.Contains("ValueType: none", linha);           // a instalação não grava nada: quem liga é o app
        Assert.Matches(@"Flags:[^;]*\buninsdeletevalue\b", linha);
        Assert.Matches(@"Flags:[^;]*\bdontcreatekey\b", linha);
        Assert.DoesNotContain("Tasks:", linha);              // vale para toda instalação
    }

    [Fact]
    public void Desinstalar_LimpaONotificador()
    {
        var corpo = Secao(Iss(), "UninstallRun");
        var linha = Assert.Single(Linhas(corpo), l => l.Contains(ArgumentosDeInicio.ArgLimpar, StringComparison.Ordinal));
        Assert.Contains("Filename: \"{app}\\{#MyAppExeName}\"", linha);
        Assert.Contains("Parameters: \"" + ArgumentosDeInicio.ArgLimpar + "\"", linha);
        Assert.Matches(@"Flags:[^;]*\brunhidden\b", linha);
        Assert.Matches(@"RunOnceId: ""[^""]+""", linha);
    }
}
