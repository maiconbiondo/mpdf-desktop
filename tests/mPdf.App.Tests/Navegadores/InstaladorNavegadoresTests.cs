using System.IO;
using System.Text.RegularExpressions;
using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// Varredura estrutural do `mpdf.iss` (estilo de InstaladorContextPrintTests/SilentUpdateInstallerTests): a task
/// "navegadores" existe e vem MARCADA (sem `unchecked`/`checkedonce`: o Inno dá a uma task nova, ausente das listas
/// "Selected/Deselected Tasks" da instalação anterior, o estado padrão — inclusive no /VERYSILENT do RMM); o `[Run]`
/// aplica pelo próprio exe (`instalacao`, que respeita quem desligou) elevado e escondido; o `[UninstallRun]` desliga;
/// a chave da posse sai na desinstalação.
public class InstaladorNavegadoresTests
{
    private static string[] Diretivas() =>
        File.ReadAllLines(Path.Combine(LeitorPadraoPdfTests.Raiz(), "tools", "installer", "mpdf.iss"))
            .Where(l => !l.TrimStart().StartsWith(";") && l.Trim().Length > 0)
            .ToArray();

    private static string Secao(string nome)
    {
        var linhas = Diretivas();
        int ini = Array.FindIndex(linhas, l => l.Trim() == $"[{nome}]");
        Assert.True(ini >= 0, $"seção [{nome}] não encontrada");
        var corpo = linhas.Skip(ini + 1).TakeWhile(l => !Regex.IsMatch(l.Trim(), @"^\[[A-Za-z]+\]$"));
        return string.Join("\n", corpo);
    }

    [Fact]
    public void Task_Navegadores_ExisteMarcadaPorPadrao()
    {
        var linha = Secao("Tasks").Split('\n').Single(l => l.Contains("Name: \"navegadores\""));
        Assert.Contains("Abrir PDFs clicados no navegador com o mPDF (Chrome, Edge, Firefox, Brave)", linha);
        Assert.DoesNotContain("unchecked", linha);
        Assert.DoesNotContain("checkedonce", linha);
    }

    [Fact] // um único lugar aplica: o exe, com o argumento que o parser reconhece, elevado (sem runasoriginaluser)
    public void Run_AplicaPeloExe_ComATask()
    {
        var linha = Secao("Run").Split('\n').Single(l => l.Contains("Tasks: navegadores"));
        var arg = LinhaDeComandoNavegadores.Argumento(ComandoNavegadores.Instalacao);
        Assert.Contains($"Parameters: \"{arg}\"", linha);
        Assert.Equal(ComandoNavegadores.Instalacao, LinhaDeComandoNavegadores.Ler([arg]));
        Assert.Contains("{app}\\{#MyAppExeName}", linha);
        // revisão (I3): só com a task fileassoc (o mPDF registrado como leitor)
        Assert.Contains("Tasks: navegadores and fileassoc", linha);
        Assert.Contains("runhidden", linha);
        Assert.Contains("waituntilterminated", linha);
        Assert.DoesNotContain("runasoriginaluser", linha); // HKLM: precisa da elevação do instalador
        Assert.DoesNotContain("postinstall", linha);       // não é caixinha da tela final: roda sempre que a task vale
        Assert.DoesNotContain("skipifsilent", linha);      // vale na atualização silenciosa do RMM
    }

    [Fact] // aplicar antes do relaunch (o app reaberto já encontra as políticas)
    public void Run_NavegadoresAntesDoRelaunch()
    {
        var run = Secao("Run").Split('\n');
        int iNav = Array.FindIndex(run, l => l.Contains("Tasks: navegadores"));
        int iRelaunch = Array.FindIndex(run, l => l.Contains("runasoriginaluser"));
        Assert.True(iNav >= 0 && iRelaunch >= 0 && iNav < iRelaunch);
    }

    [Fact] // desinstalar desliga SEMPRE (pode ter sido ligado depois pelo app/RMM); só apaga o que é do mPDF
    public void UninstallRun_Desliga()
    {
        var linha = Secao("UninstallRun").Split('\n').Single(l => l.Contains("--navegadores"));
        var arg = LinhaDeComandoNavegadores.Argumento(ComandoNavegadores.Desligar);
        Assert.Contains($"Parameters: \"{arg}\"", linha);
        Assert.Contains("runhidden", linha);
        Assert.Contains("waituntilterminated", linha);
        Assert.Contains("RunOnceId:", linha);
        Assert.DoesNotContain("Tasks:", linha);
    }

    [Fact] // a chave da posse (com a marca "desligado") sai na desinstalação, mesmo sem a task fileassoc
    public void Registry_ChaveDaPosse_SaiNaDesinstalacao()
    {
        var linha = Secao("Registry").Split('\n').Single(l => l.Contains(@"Software\mPDF\Navegadores"));
        Assert.Equal(PoliticasDosNavegadores.ChaveDaPosse, @"SOFTWARE\mPDF\Navegadores");
        Assert.Contains("uninsdeletekey", linha);
        Assert.Contains("dontcreatekey", linha);
        Assert.DoesNotContain("Tasks:", linha);
    }
}
