using System.IO;
using System.Text.RegularExpressions;
using mPdf.App.Services;
using Xunit;

namespace mPdf.App.Tests;

/// Abrir imagens e textos, Task 6 (2026-10-17): varredura estrutural do `tools/installer/mpdf.iss` para o verbo
/// clássico "Converter em PDF com mPDF" do menu do botão direito. A lista de extensões é DERIVADA do classificador
/// (`ImportacaoDeArquivos.ExtensoesConvertiveis`, a mesma tabela de Abrir/Arrastar/Juntar/filtros) — um tipo novo no
/// classificador sem o verbo no instalador (ou um verbo sobrando para um tipo que saiu) deixa estes testes vermelhos.
/// Verificação FINAL (menu real do Explorer) é manual — ver .superpowers/sdd/abrir-validacao-roteiro.md.
public class InstaladorConverterPdfTests
{
    private const string Task = "converterpdf";
    private const string Verbo = "mPDFConverter";

    private static string Iss()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "mPdf.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "tools", "installer", "mpdf.iss"));
    }

    /// Linhas da seção [Registry] (sem comentários), até a próxima seção.
    private static string[] LinhasRegistry()
    {
        var linhas = Iss().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        int ini = Array.FindIndex(linhas, l => l.Trim().Equals("[Registry]", StringComparison.OrdinalIgnoreCase));
        Assert.True(ini >= 0, "seção [Registry] não encontrada no mpdf.iss");
        return linhas.Skip(ini + 1)
            .TakeWhile(l => !l.TrimStart().StartsWith('['))
            .Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith(';'))
            .ToArray();
    }

    private static string Chave(string ext) => $@"Software\Classes\SystemFileAssociations\{ext}\shell\{Verbo}";

    private static string? Campo(string linha, string nome)
    {
        // Inno: Nome: "valor com ""aspas"" dobradas"; ... ou Nome: valor-sem-aspas
        var m = Regex.Match(linha, $@"(?:^|;)\s*{nome}:\s*(""(?:[^""]|"""")*""|[^;]*)");
        if (!m.Success) return null;
        var v = m.Groups[1].Value.Trim();
        return v.StartsWith('"') ? v[1..^1].Replace("\"\"", "\"") : v;
    }

    private static IEnumerable<string> LinhasDaChave(string subkey) =>
        LinhasRegistry().Where(l => string.Equals(Campo(l, "Subkey"), subkey, StringComparison.OrdinalIgnoreCase));

    public static TheoryData<string> Extensoes()
    {
        var d = new TheoryData<string>();
        foreach (var e in ImportacaoDeArquivos.ExtensoesConvertiveis) d.Add(e);
        return d;
    }

    [Fact] // a lista derivada é a do plano (todos os tipos convertíveis, sem .pdf) — sanidade do próprio oráculo
    public void ExtensoesConvertiveis_SaoAsDoClassificadorSemPdf()
    {
        var esperadas = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif",
            ".svg", ".svgz", ".txt", ".csv", ".rtf" };
        Assert.Equal(esperadas.OrderBy(x => x), ImportacaoDeArquivos.ExtensoesConvertiveis.OrderBy(x => x));
        Assert.All(ImportacaoDeArquivos.ExtensoesConvertiveis, e => Assert.True(ImportacaoDeArquivos.PrecisaConverter("a" + e)));
    }

    [Fact] // task nova, marcada por padrão (sem "unchecked"), descrição pt-BR no grupo "Integração com o Windows:"
    public void Task_ConverterPdf_Existe_MarcadaPorPadrao()
    {
        var linha = Assert.Single(Iss().Split('\n').Select(l => l.TrimEnd('\r')), l => Campo(l, "Name") == Task && l.TrimStart().StartsWith("Name:"));
        Assert.Equal("Adicionar \"Converter em PDF com mPDF\" ao menu do botão direito em imagens e textos", Campo(linha, "Description"));
        Assert.Equal("Integração com o Windows:", Campo(linha, "GroupDescription"));
        Assert.DoesNotContain("unchecked", Campo(linha, "Flags") ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// Validação 6b (upgrade a partir da 2.17.0, que não tinha esta task): o Inno (`UsePreviousTasks=yes`, padrão) lê
    /// "Inno Setup: Selected Tasks"/"Deselected Tasks" da instalação anterior; uma task que não está em NENHUMA das
    /// duas listas fica no estado PADRÃO da linha [Tasks] (código do Inno: `Setup.WizardForm.pas`, CreateTaskButtons —
    /// só quem está numa das listas é sobrescrito). Logo "converterpdf" chega MARCADA no upgrade, interativo e
    /// silencioso (o updater passa /VERYSILENT sem /TASKS). Os dois flags que quebrariam isso: `unchecked` (desmarcada
    /// para todos) e `checkedonce` (desmarcada quando há versão anterior instalada — o oposto do que se quer).
    [Fact]
    public void Task_ConverterPdf_ChegaMarcadaNoUpgrade_SemUncheckedNemCheckedOnce()
    {
        var iss = Iss().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var linha = Assert.Single(iss, l => Campo(l, "Name") == Task && l.TrimStart().StartsWith("Name:"));
        var flags = (Campo(linha, "Flags") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain(flags, f => f.Equals("unchecked", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(flags, f => f.Equals("checkedonce", StringComparison.OrdinalIgnoreCase));
        // UsePreviousTasks fica no padrão (yes): quem DESMARCOU a task numa instalação anterior continua sem ela.
        Assert.DoesNotContain(iss, l => Regex.IsMatch(l, @"^\s*UsePreviousTasks\s*=", RegexOptions.IgnoreCase));
    }

    [Fact] // o updater (UI e RMM) não passa /TASKS (desmarcaria toda task não listada) nem /MERGETASKS
    public void Updater_NaoEscolheTasks()
    {
        foreach (var reabrir in new[] { true, false })
        {
            var args = SilentUpdateInstaller.BuildStartInfo(@"C:\x\mPDF-Setup.exe", reabrir).Arguments;
            Assert.DoesNotContain("/TASKS", args, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/MERGETASKS", args, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("/VERYSILENT", args);
        }
    }

    [Theory] // cada extensão: MUIVerb + Icon na chave do verbo, command em \command — tudo preso à task
    [MemberData(nameof(Extensoes))]
    public void Verbo_Registrado_ParaCadaExtensao(string ext)
    {
        var raiz = LinhasDaChave(Chave(ext)).ToArray();
        var comando = Assert.Single(LinhasDaChave(Chave(ext) + @"\command"));

        var mui = Assert.Single(raiz, l => Campo(l, "ValueName") == "MUIVerb");
        Assert.Equal("Converter em PDF com mPDF", Campo(mui, "ValueData"));
        var icone = Assert.Single(raiz, l => Campo(l, "ValueName") == "Icon");
        Assert.Equal("{app}\\{#MyAppExeName},0", Campo(icone, "ValueData"));
        Assert.Equal("", Campo(comando, "ValueName"));
        Assert.Equal("\"{app}\\{#MyAppExeName}\" \"%1\"", Campo(comando, "ValueData"));

        Assert.All(raiz.Append(comando), l =>
        {
            Assert.Equal("HKLM", Campo(l, "Root"));
            Assert.Equal("string", Campo(l, "ValueType"));
            Assert.Equal(Task, Campo(l, "Tasks"));
        });
        Assert.Equal(2, raiz.Length);
    }

    [Theory] // desinstalação limpa: a chave RAIZ do verbo leva uninsdeletekey (a remoção leva \command junto)
    [MemberData(nameof(Extensoes))]
    public void Verbo_DesinstalaLimpo(string ext)
    {
        var comFlag = LinhasDaChave(Chave(ext)).Where(l => (Campo(l, "Flags") ?? "").Contains("uninsdeletekey")).ToArray();
        Assert.Single(comFlag);
    }

    [Fact] // nenhum verbo sobrando: o conjunto de extensões com o verbo == o do classificador; 3 linhas por extensão
    public void Verbo_SoParaAsExtensoesDoClassificador()
    {
        var comVerbo = LinhasRegistry()
            .Select(l => Regex.Match(Campo(l, "Subkey") ?? "", $@"^Software\\Classes\\SystemFileAssociations\\(\.[^\\]+)\\shell\\{Verbo}(\\command)?$", RegexOptions.IgnoreCase))
            .Where(m => m.Success).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().OrderBy(x => x);
        Assert.Equal(ImportacaoDeArquivos.ExtensoesConvertiveis.OrderBy(x => x), comVerbo);

        int presas = LinhasRegistry().Count(l => Campo(l, "Tasks") == Task);
        Assert.Equal(3 * ImportacaoDeArquivos.ExtensoesConvertiveis.Count, presas);
        Assert.All(LinhasRegistry().Where(l => Campo(l, "Tasks") == Task),
            l => Assert.Contains($@"\shell\{Verbo}", Campo(l, "Subkey")));
    }

    [Theory] // NÃO vira padrão nem "Abrir com": nada em Software\Classes\.<ext> (OpenWithProgids, ProgID, shell...)
    [MemberData(nameof(Extensoes))]
    public void NaoMexeNaAssociacaoPadrao_NemEmAbrirCom(string ext)
    {
        string baseExt = $@"Software\Classes\{ext}";
        Assert.DoesNotContain(LinhasRegistry(), l =>
        {
            var sub = Campo(l, "Subkey") ?? "";
            return sub.Equals(baseExt, StringComparison.OrdinalIgnoreCase)
                || sub.StartsWith(baseExt + @"\", StringComparison.OrdinalIgnoreCase);
        });
        Assert.DoesNotContain(LinhasRegistry(), l =>
            (Campo(l, "Subkey") ?? "").Contains("OpenWithProgids", StringComparison.OrdinalIgnoreCase)
            && (Campo(l, "Subkey") ?? "").Contains(ext + @"\", StringComparison.OrdinalIgnoreCase));
        // Capabilities\FileAssociations só tem o .pdf.
        Assert.DoesNotContain(LinhasRegistry(), l =>
            (Campo(l, "Subkey") ?? "").EndsWith(@"Capabilities\FileAssociations", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Campo(l, "ValueName"), ext, StringComparison.OrdinalIgnoreCase));
    }

    [Fact] // controle positivo do parser: ele ENXERGA o OpenWithProgids do .pdf e a chave de verbo do contextprint
    public void Parser_EnxergaAsLinhasExistentesDoPdf()
    {
        Assert.Single(LinhasRegistry(), l => Campo(l, "Subkey") == @"Software\Classes\.pdf\OpenWithProgids");
        var cmd = Assert.Single(LinhasDaChave(@"Software\Classes\SystemFileAssociations\.pdf\shell\mPDFImprimir\command"));
        Assert.Equal("\"{app}\\{#MyAppExeName}\" /print \"%1\"", Campo(cmd, "ValueData"));
        Assert.Equal("contextprint", Campo(cmd, "Tasks"));
    }
}
