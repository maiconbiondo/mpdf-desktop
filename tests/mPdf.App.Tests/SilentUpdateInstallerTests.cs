using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using mPdf.App.Services;
using Xunit;

namespace mPdf.App.Tests;

/// Plano 18 (Task 2) — instalação SILENCIOSA + relaunch + mutex `Global\` casado. Cinco frentes:
///   (1) as flags exatas do launch silencioso (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`) e o
///       `ProcessStartInfo` (UseShellExecute=true para o UAC disparar) sobre o MESMO caminho verificado;
///   (2) o delegate de PRODUÇÃO (`MainViewModel.Configuracoes`) realmente usa
///       `SilentUpdateInstaller.BuildStartInfo` (prova textual — senão as flags não chegariam à produção);
///   (3) o `mpdf.iss` tem `AppMutex=`/`CloseApplications=yes`/`RestartApplications=no` e o `[Run]` com
///       `runasoriginaluser` E SEM `skipifsilent` (estrutural — o Inno não roda o relaunch em silencioso
///       se tiver `skipifsilent`);
///   (4) o `AppMutex=` do `.iss` == a constante `SingleInstanceNames.UpdateAppMutexName` do app (se
///       divergir, o Inno não detecta a instância e a troca do .exe em uso falha);
///   (5) o app ADQUIRE de fato o mutex `Global\` nomeado (um 2º open vê `createdNew == false`).
///
/// A guarda "só o VerifiedUpdateFile chega ao Process.Start" e a confinação de rede continuam cobertas,
/// sem alteração, por `ConfiguracoesViewModelTests`/`UpdateNetworkConfinementTests` — este arquivo só
/// ACRESCENTA a cobertura do modo silencioso (nada aqui afrouxa aquelas guardas).
public class SilentUpdateInstallerTests
{
    // ---- descoberta da raiz do repo (mesmo exemplar de UpdateNetworkConfinementTests) ------------------

    private static string RepoRoot => FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "mPdf.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static string IssPath => Path.Combine(RepoRoot, "tools", "installer", "mpdf.iss");
    private static string MainViewModelPath => Path.Combine(RepoRoot, "src", "mPdf.App", "ViewModels", "MainViewModel.cs");

    // ---- (1) flags silenciosas + ProcessStartInfo -------------------------------------------------------

    [Fact]
    public void SilentArguments_SaoExatamenteAsTresFlags()
    {
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", SilentUpdateInstaller.SilentArguments);
    }

    [Fact]
    public void BuildStartInfo_UsaOMesmoCaminhoVerificado_ComFlagsSilenciosas_EShellExecute()
    {
        const string caminhoVerificado = @"C:\Temp\mpdf-update\mPDF-Setup-9.9.9.exe";

        var psi = SilentUpdateInstaller.BuildStartInfo(caminhoVerificado);

        Assert.Equal(caminhoVerificado, psi.FileName); // o MESMO caminho verificado, intocado
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", psi.Arguments);
        Assert.True(psi.UseShellExecute, "UseShellExecute=true é necessário para o UAC/manifesto de admin do instalador disparar a elevação");
    }

    // ---- (1b) modo "sem reabrir" (/NORELAUNCH) para o update do RMM --------------------------------------

    [Fact] // reabrir default (true, botão da UI): as 3 flags de sempre, SEM /NORELAUNCH
    public void BuildStartInfo_Default_NaoInclui_NoRelaunch()
    {
        var psi = SilentUpdateInstaller.BuildStartInfo(@"C:\Temp\mPDF-Setup-9.9.9.exe");
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", psi.Arguments);
        Assert.DoesNotContain("/NORELAUNCH", psi.Arguments);
    }

    [Fact] // reabrir:false (update do RMM): acrescenta /NORELAUNCH, mantendo as 3 flags silenciosas
    public void BuildStartInfo_SemReabrir_Inclui_NoRelaunch()
    {
        var psi = SilentUpdateInstaller.BuildStartInfo(@"C:\Temp\mPDF-Setup-9.9.9.exe", reabrir: false);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NORELAUNCH", psi.Arguments);
        Assert.Equal(SilentUpdateInstaller.ParametroNaoReabrir, "/NORELAUNCH");
        Assert.True(psi.UseShellExecute);
    }

    // Guarda: o update do RMM (SilentUpdateRunner) lança o instalador com reabrir:false — sem isto, o
    // /update reabriria o mPDF em toda estação (uma janela pipocando por máquina no update em massa). O
    // botão da UI (MainViewModel) NÃO passa reabrir:false (prova de que só o RMM é sem-reabrir).
    private static string SilentUpdateRunnerPath => Path.Combine(RepoRoot, "src", "mPdf.App", "Services", "SilentUpdateRunner.cs");

    [Fact]
    public void UpdateDoRmm_LancaInstalador_SemReabrir()
    {
        var runner = File.ReadAllText(SilentUpdateRunnerPath);
        Assert.Contains("BuildStartInfo(p, reabrir: false)", runner);

        var mainVm = File.ReadAllText(MainViewModelPath);
        Assert.DoesNotContain("reabrir: false", mainVm); // o botão da UI continua reabrindo
    }

    // ---- (6) o .iss honra /NORELAUNCH: função [Code] DeveReabrir + Check no [Run] de relaunch -----------

    [Fact]
    public void Iss_RelaunchTemCheckDeveReabrir_EFuncaoLeNoRelaunch()
    {
        var runLine = IssRelaunchRunLine();
        Assert.NotNull(runLine);
        Assert.Contains("Check: DeveReabrir", runLine!); // o relaunch é pulado quando DeveReabrir=False

        var issTexto = File.ReadAllText(IssPath);
        Assert.Contains("[Code]", issTexto);
        Assert.Contains("function DeveReabrir", issTexto);
        Assert.Contains("/NORELAUNCH", issTexto); // a função compara ParamStr contra /NORELAUNCH
    }

    // ---- (2) o delegate de produção realmente usa BuildStartInfo (prova textual) ------------------------

    // Sem esta guarda, alguém poderia manter `SilentUpdateInstaller.BuildStartInfo` verde em isolamento
    // mas religar a produção ao antigo `new ProcessStartInfo(path) { UseShellExecute = true }` (sem as
    // flags), e o launch de produção voltaria a ser interativo (assistente do Inno) sem quebrar nenhum
    // outro teste. Ancora a fiação de produção ao helper testado acima.
    [Fact]
    public void ProducaoLancaViaBuildStartInfo()
    {
        var texto = File.ReadAllText(MainViewModelPath);
        Assert.Contains("SilentUpdateInstaller.BuildStartInfo(", texto);
    }

    // ---- helpers estruturais do .iss (varredura linha a linha, ignorando comentários `;`) --------------

    // Linhas de comentário do Inno começam (após trim) com ';' — precisam ser ignoradas: o próprio arquivo
    // MENCIONA "skipifsilent" em comentários explicativos, então um `Contains` cru sobre o texto inteiro
    // teria um falso NEGATIVO na guarda (5). Só as DIRETIVAS reais contam.
    private static string[] IssDirectiveLines() =>
        File.ReadAllLines(IssPath)
            .Where(l => !l.TrimStart().StartsWith(";") && l.Trim().Length > 0)
            .ToArray();

    /// Extrai o valor de uma diretiva `Chave=valor` do `[Setup]` (primeira ocorrência não comentada).
    private static string? IssSetupDirectiveValue(string key)
    {
        foreach (var line in IssDirectiveLines())
        {
            var m = Regex.Match(line.Trim(), $@"^{Regex.Escape(key)}\s*=\s*(.+)$");
            if (m.Success) return m.Groups[1].Value.Trim();
        }
        return null;
    }

    /// A linha da diretiva `Filename:` do `[Run]` que relança o app (a que tem `runasoriginaluser`).
    private static string? IssRelaunchRunLine() =>
        IssDirectiveLines().FirstOrDefault(l =>
            l.TrimStart().StartsWith("Filename:", StringComparison.OrdinalIgnoreCase) &&
            l.Contains("runasoriginaluser"));

    // ---- (3) diretivas estruturais do .iss --------------------------------------------------------------

    [Fact]
    public void Iss_SemAppMutex_CloseApplications_RestartApplications()
    {
        // Revisão final C1: o farol é conferido pelo [Code] (depois de pedir às instâncias que saiam). Uma diretiva
        // AppMutex= reintroduzida cancelaria a atualização silenciosa de toda máquina com o mPDF no ícone da bandeja.
        Assert.Null(IssSetupDirectiveValue("AppMutex"));
        Assert.Equal("yes", IssSetupDirectiveValue("CloseApplications"));
        Assert.Equal("no", IssSetupDirectiveValue("RestartApplications"));
    }

    [Fact]
    public void Iss_TemRunDeRelaunch_ComRunAsOriginalUser_SemSkipIfSilent()
    {
        var runLine = IssRelaunchRunLine();
        Assert.NotNull(runLine); // existe um [Run] Filename com runasoriginaluser
        Assert.Contains("runasoriginaluser", runLine!);
        Assert.Contains("nowait", runLine);
        Assert.Contains("postinstall", runLine);
        // A CHAVE do relaunch silencioso: SEM skipifsilent (senão o Inno pula o [Run] no /VERYSILENT e o
        // app não reabre sozinho após a atualização silenciosa).
        Assert.DoesNotContain("skipifsilent", runLine);
        // relança o próprio exe do app (o token {#MyAppExeName} é definido no topo do .iss).
        Assert.Contains("{#MyAppExeName}", runLine);
    }

    // ---- (4) o AppMutex do .iss == a constante do app ---------------------------------------------------

    private static string IssCode()
    {
        var texto = File.ReadAllText(IssPath);
        int i = texto.IndexOf("[Code]", System.StringComparison.Ordinal);
        Assert.True(i >= 0, "mpdf.iss deveria ter uma seção [Code]");
        return texto[i..];
    }

    // Revisão final C1: o evento que o [Code] sinaliza é o MESMO que o app escuta (OuvinteDeEncerramento).
    [Fact]
    public void EventoDeEncerrarNoCodeDoIssCasaComAConstante()
    {
        var m = Regex.Match(IssCode(), @"^\s*MPDF_EVENTO_ENCERRAR\s*=\s*'([^']+)'\s*;", RegexOptions.Multiline);
        Assert.True(m.Success, "o [Code] do mpdf.iss deveria declarar MPDF_EVENTO_ENCERRAR");
        Assert.Equal(SingleInstanceNames.EncerrarParaAtualizarEventName, m.Groups[1].Value);
    }

    [Fact]
    public void Code_InstalarEDesinstalar_PedemParaSair_EEsperamOFarol()
    {
        var code = IssCode();
        Assert.Contains("external 'OpenEventW@kernel32.dll stdcall'", code);
        Assert.Contains("SetEvent(Evento)", code);
        Assert.Contains("ResetEvent(Evento)", code); // rearma: uma instância aberta depois não sai sozinha
        Assert.Contains("CheckForMutexes(MPDF_FAROL)", code);
        Assert.Matches(@"function InitializeSetup\(\): Boolean;\s*begin\s*Result := MpdfLiberado\(\);", code);
        Assert.Matches(@"function InitializeUninstall\(\): Boolean;\s*begin\s*Result := MpdfLiberado\(\);", code);
        // Silencioso: a caixa suprimida responde Cancelar (não instala por cima de um mPDF com documento aberto).
        Assert.Matches(@"SuppressibleMsgBox\([\s\S]*?MB_RETRYCANCEL,\s*IDCANCEL\)", code);
    }

    // A espera do instalador cobre o prazo que o motor tem para salvar o lote ao sair (com folga para o resto da saída).
    [Fact]
    public void Code_EsperaCobreOPrazoDeSalvarAoSair()
    {
        var m = Regex.Match(IssCode(), @"^\s*ESPERA_MS\s*=\s*(\d+)\s*;", RegexOptions.Multiline);
        Assert.True(m.Success);
        var espera = System.TimeSpan.FromMilliseconds(int.Parse(m.Groups[1].Value));
        Assert.True(espera >= 2 * mPdf.App.Services.DigitalizacaoRapida.ServicoDigitalizacaoRapida.PrazoParaSalvarAoSair,
            $"ESPERA_MS ({espera}) deveria ser >= 2x PrazoParaSalvarAoSair");
    }

    // Revisão final (Minor 19): o mínimo do instalador casa com o SupportedOSPlatformVersion do app.
    [Fact]
    public void MinVersionDoIss_CasaComOCsproj()
    {
        var csproj = File.ReadAllText(Path.Combine(RepoRoot, "src", "mPdf.App", "mPdf.App.csproj"));
        var m = Regex.Match(csproj, @"<SupportedOSPlatformVersion>([\d.]+)</SupportedOSPlatformVersion>");
        Assert.True(m.Success);
        var esperado = System.Version.Parse(m.Groups[1].Value);
        var noIss = System.Version.Parse(IssSetupDirectiveValue("MinVersion") ?? "0.0");
        Assert.Equal(new System.Version(esperado.Major, esperado.Minor, esperado.Build), noIss);
    }

    [Fact]
    public void FarolNoCodeDoIssCasaComAConstante()
    {
        var m = Regex.Match(File.ReadAllText(IssPath), @"^\s*MPDF_FAROL\s*=\s*'([^']+)'\s*;", RegexOptions.Multiline);
        Assert.True(m.Success, "o [Code] do mpdf.iss deveria declarar MPDF_FAROL");
        Assert.Equal(SingleInstanceNames.UpdateAppMutexName, m.Groups[1].Value);
    }

    [Fact]
    public void ConstanteDoMutex_EGlobal() // sanidade: precisa ser Global\ para o instalador ELEVADO enxergar
    {
        Assert.StartsWith(@"Global\", SingleInstanceNames.UpdateAppMutexName);
    }

    // ---- (5) o app adquire de fato o mutex Global nomeado ----------------------------------------------

    [Fact]
    public void AcquireAppMutex_TornaOObjetoNomeadoExistente()
    {
        // Enquanto ESTE handle estiver vivo, o objeto nomeado existe — um 2º open com o MESMO nome não é
        // o criador (createdNew == false). É exatamente o que o instalador (AppMutex=) observa: a
        // EXISTÊNCIA do mutex nomeado enquanto o app roda. (Independente de o app real estar aberto ou não
        // na máquina: se estiver, o objeto já existe e a asserção também vale.)
        using var held = SilentUpdateInstaller.AcquireAppMutex();
        using var probe = new Mutex(initiallyOwned: false, SingleInstanceNames.UpdateAppMutexName, out bool createdNew);
        Assert.False(createdNew, "o mutex Global nomeado deveria já existir (segurado por AcquireAppMutex) — o Inno detecta a instância por essa existência");
    }
}
