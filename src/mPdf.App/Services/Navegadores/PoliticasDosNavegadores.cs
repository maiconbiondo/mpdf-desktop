using Microsoft.Win32;

namespace mPdf.App.Services.Navegadores;

/// Registro da máquina (HKLM, visão 64-bit) atrás de uma interface: o gravador de políticas é testado com um registro
/// em memória e nenhum teste toca o HKLM/HKCU de verdade. `chave` é relativa ao HKLM (ex.: `SOFTWARE\Policies\...`).
/// Sem permissão de administrador, as gravações lançam <see cref="UnauthorizedAccessException"/> (ou
/// <see cref="System.Security.SecurityException"/>); quem chama traduz em código de saída.
public interface IRegistroDaMaquina
{
    /// O valor, ou null se a chave ou o valor não existem. DWORD volta como int; REG_MULTI_SZ como string[].
    object? Ler(string chave, string nome);
    void GravarDword(string chave, string nome, int valor);
    void GravarMultiTexto(string chave, string nome, string[] valor);
    /// Apaga o valor; não faz nada se ele (ou a chave) não existe.
    void Apagar(string chave, string nome);
}

/// O registro real. Visão 64-bit explícita: o app é x64, mas a política tem de cair no mesmo lugar que os navegadores
/// leem mesmo se um dia rodar sob WOW64 (SOFTWARE\Policies não é redirecionado, SOFTWARE\mPDF seria).
public sealed class RegistroDaMaquinaWindows : IRegistroDaMaquina
{
    /// Produção: HKLM, visão 64-bit. A colmeia é injetável só para o teste de ida e volta, que usa uma chave descartável
    /// do HKCU (nunca o HKLM).
    public RegistroDaMaquinaWindows(RegistryHive colmeia = RegistryHive.LocalMachine, RegistryView visao = RegistryView.Registry64)
    {
        Colmeia = colmeia;
        Visao = visao;
    }

    public RegistryHive Colmeia { get; }
    public RegistryView Visao { get; }

    private RegistryKey Base() => RegistryKey.OpenBaseKey(Colmeia, Visao);

    public object? Ler(string chave, string nome)
    {
        using var hklm = Base();
        using var k = hklm.OpenSubKey(chave, writable: false);
        return k?.GetValue(nome, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    public void GravarDword(string chave, string nome, int valor)
    {
        using var hklm = Base();
        using var k = hklm.CreateSubKey(chave, writable: true);
        k.SetValue(nome, valor, RegistryValueKind.DWord);
    }

    public void GravarMultiTexto(string chave, string nome, string[] valor)
    {
        using var hklm = Base();
        using var k = hklm.CreateSubKey(chave, writable: true);
        k.SetValue(nome, valor, RegistryValueKind.MultiString);
    }

    public void Apagar(string chave, string nome)
    {
        using var hklm = Base();
        using var leitura = hklm.OpenSubKey(chave, writable: false);
        if (leitura?.GetValue(nome) is null) return;
        using var k = hklm.OpenSubKey(chave, writable: true)!;
        k.DeleteValue(nome, throwOnMissingValue: false);
    }
}

/// Uma política que o mPDF grava. `Principal` = a que faz o navegador baixar o PDF em vez de abri-lo (conta para
/// "ligado"); o `Handlers` do Firefox é um complemento opcional.
public sealed record PoliticaDeNavegador(string Id, string Navegador, string Chave, string Nome, bool Principal)
{
    public bool EhMultiTexto => Nome == PoliticasDosNavegadores.NomeHandlers;
}

/// "PDFs clicados no navegador abrem no mPDF" (v2.22.0): políticas de máquina que fazem os navegadores BAIXAREM o PDF
/// e o entregarem ao leitor padrão do Windows. Caminhos conferidos nas fontes oficiais (relatório
/// .superpowers/sdd/navegadores-report.md):
///  - Edge: SOFTWARE\Policies\Microsoft\Edge\AlwaysOpenPdfExternally (REG_DWORD 1) — Microsoft Learn.
///  - Chrome: SOFTWARE\Policies\Google\Chrome\AlwaysOpenPdfExternally (REG_DWORD 1) — definição da política no
///    Chromium (Miscellaneous/AlwaysOpenPdfExternally.yaml) + caminho do Chrome no writer_configuration.py.
///  - Brave: SOFTWARE\Policies\BraveSoftware\Brave (mesma política do Chromium) — writer_configuration.py do
///    brave-core. Melhor esforço.
///  - Firefox: SOFTWARE\Policies\Mozilla\Firefox\DisableBuiltinPDFViewer (REG_DWORD 1) e Handlers (REG_MULTI_SZ com o
///    JSON) — policy-templates da Mozilla (docs + firefox.admx).
///  - Opera: não lê políticas do Windows — fica de fora.
/// Regra de posse: só cria valores que NÃO existem e anota cada um em SOFTWARE\mPDF\Navegadores; desligar apaga só os
/// anotados (e só se ainda têm o valor do mPDF). Um valor que já existia (de um administrador, mesmo igual ao nosso)
/// nunca é sobrescrito nem apagado.
public static class PoliticasDosNavegadores
{
    public const string ChaveDaPosse = @"SOFTWARE\mPDF\Navegadores";
    /// Marca gravada por "desligar" (app, RMM ou desinstalação): a atualização silenciosa (`instalacao`) não religa.
    public const string ValorDesligadoPeloUsuario = "DesligadoPeloUsuario";
    public const string NomeHandlers = "Handlers";
    /// Onde o instalador (task fileassoc) registra o mPDF; sem esse valor ele nem aparece em "Aplicativos padrão".
    public const string ChaveAplicativosRegistrados = @"SOFTWARE\RegisteredApplications";

    private const string ChaveFirefox = @"SOFTWARE\Policies\Mozilla\Firefox";

    /// JSON da política Handlers do Firefox: PDF (por tipo MIME e por extensão) vai para o leitor padrão do sistema,
    /// sem perguntar.
    public const string HandlersJson =
        "{\"mimeTypes\":{\"application/pdf\":{\"action\":\"useSystemDefault\",\"ask\":false}}," +
        "\"extensions\":{\"pdf\":{\"action\":\"useSystemDefault\",\"ask\":false}}}";

    public static IReadOnlyList<PoliticaDeNavegador> Todas { get; } =
    [
        new("Edge", "Edge", @"SOFTWARE\Policies\Microsoft\Edge", "AlwaysOpenPdfExternally", true),
        new("Chrome", "Chrome", @"SOFTWARE\Policies\Google\Chrome", "AlwaysOpenPdfExternally", true),
        new("Brave", "Brave", @"SOFTWARE\Policies\BraveSoftware\Brave", "AlwaysOpenPdfExternally", true),
        new("Firefox", "Firefox", ChaveFirefox, "DisableBuiltinPDFViewer", true),
        new("FirefoxHandlers", "Firefox", ChaveFirefox, NomeHandlers, false),
    ];
}

/// Resultado de ligar/desligar (ids das políticas). `Ignorado` = `instalacao` com a marca de desligado: nada mudou.
public sealed record ResultadoDaGravacao(
    IReadOnlyList<string> Criados,
    IReadOnlyList<string> JaEramDoMpdf,
    IReadOnlyList<string> DeOutroDono,
    IReadOnlyList<string> Removidos,
    bool Ignorado = false,
    bool NaoRegistrado = false);

/// Situação lida do registro. `Ligado` = pelo menos uma política principal tem o valor que faz o navegador baixar o PDF
/// (seja do mPDF, seja de um administrador). `NavegadoresBloqueados` = navegadores com a política contrária posta por
/// outro dono (o mPDF não a altera). `MpdfRegistrado` = o instalador registrou o mPDF como leitor (task fileassoc): sem
/// isso não adianta ligar nem convidar — o navegador baixaria o PDF para o leitor antigo e o mPDF nem aparece na tela.
public sealed record EstadoDosNavegadores(bool Ligado, IReadOnlyList<string> NavegadoresBloqueados, bool DesligadoPeloUsuario,
    bool MpdfRegistrado = true)
{
    public static EstadoDosNavegadores Desligado { get; } = new(false, [], false, MpdfRegistrado: false);
}

public sealed class GravadorDePoliticas
{
    private readonly IRegistroDaMaquina _reg;

    public GravadorDePoliticas(IRegistroDaMaquina registro) => _reg = registro;

    public ResultadoDaGravacao Ligar()
    {
        // Sem o mPDF registrado como leitor (task fileassoc), ligar só pioraria: recusa sem gravar nada.
        if (!MpdfRegistrado()) return new([], [], [], [], NaoRegistrado: true);
        // A marca de "desligado" sai PRIMEIRO: se uma gravação falhar no meio, as políticas já ligadas não ficam
        // escondidas atrás de uma marca que faria a atualização responder "mantido desligado". Ausente = nenhuma escrita.
        _reg.Apagar(PoliticasDosNavegadores.ChaveDaPosse, PoliticasDosNavegadores.ValorDesligadoPeloUsuario);
        List<string> criados = [], nossos = [], deOutro = [];
        foreach (var p in PoliticasDosNavegadores.Todas)
        {
            var atual = _reg.Ler(p.Chave, p.Nome);
            bool doMpdf = EhDoMpdf(p);
            if (atual is null)
            {
                // A posse é anotada ANTES do valor: sem admin, esta é a 1ª gravação e falha sem deixar nada pela metade;
                // e uma queda entre as duas nunca deixa um valor nosso sem dono.
                _reg.GravarDword(PoliticasDosNavegadores.ChaveDaPosse, p.Id, 1);
                if (p.EhMultiTexto) _reg.GravarMultiTexto(p.Chave, p.Nome, [PoliticasDosNavegadores.HandlersJson]);
                else _reg.GravarDword(p.Chave, p.Nome, 1);
                criados.Add(p.Id);
            }
            else if (doMpdf && TemOValorDoMpdf(p, atual)) nossos.Add(p.Id);
            else
            {
                if (doMpdf) _reg.Apagar(PoliticasDosNavegadores.ChaveDaPosse, p.Id); // alguém trocou: deixou de ser nosso
                deOutro.Add(p.Id);
            }
        }
        return new(criados, nossos, deOutro, []);
    }

    public ResultadoDaGravacao Desligar()
    {
        // A marca vem primeiro: sem admin, falha antes de apagar qualquer coisa.
        _reg.GravarDword(PoliticasDosNavegadores.ChaveDaPosse, PoliticasDosNavegadores.ValorDesligadoPeloUsuario, 1);
        List<string> removidos = [];
        foreach (var p in PoliticasDosNavegadores.Todas)
        {
            if (!EhDoMpdf(p)) continue;
            var atual = _reg.Ler(p.Chave, p.Nome);
            if (atual is not null && TemOValorDoMpdf(p, atual))
            {
                _reg.Apagar(p.Chave, p.Nome);
                removidos.Add(p.Id);
            }
            _reg.Apagar(PoliticasDosNavegadores.ChaveDaPosse, p.Id);
        }
        return new([], [], [], removidos);
    }

    /// O `[Run]` do instalador (inclusive a atualização silenciosa pelo RMM): liga, a não ser que alguém tenha desligado.
    public ResultadoDaGravacao AplicarNaInstalacao() =>
        DesligadoPeloUsuario() ? new([], [], [], [], Ignorado: true) : Ligar();

    /// O instalador gravou HKLM\SOFTWARE\RegisteredApplications\mPDF (task fileassoc)?
    public bool MpdfRegistrado() =>
        _reg.Ler(PoliticasDosNavegadores.ChaveAplicativosRegistrados, LeitorPadraoPdf.NomeRegistrado) is string s
        && !string.IsNullOrWhiteSpace(s);

    public EstadoDosNavegadores Ler()
    {
        bool ligado = false;
        List<string> bloqueados = [];
        foreach (var p in PoliticasDosNavegadores.Todas.Where(p => p.Principal))
        {
            var atual = _reg.Ler(p.Chave, p.Nome);
            if (atual is null) continue;
            if (TemOValorDoMpdf(p, atual)) ligado = true;
            // Só é "o contrário" um número diferente de 1; um tipo que não sabemos ler não vira acusação.
            else if (ComoNumero(atual) is not null && !bloqueados.Contains(p.Navegador)) bloqueados.Add(p.Navegador);
        }
        return new(ligado, bloqueados, DesligadoPeloUsuario(), MpdfRegistrado());
    }

    private bool DesligadoPeloUsuario() =>
        ComoNumero(_reg.Ler(PoliticasDosNavegadores.ChaveDaPosse, PoliticasDosNavegadores.ValorDesligadoPeloUsuario)) == 1;

    private bool EhDoMpdf(PoliticaDeNavegador p) => ComoNumero(_reg.Ler(PoliticasDosNavegadores.ChaveDaPosse, p.Id)) == 1;

    private static bool TemOValorDoMpdf(PoliticaDeNavegador p, object atual) =>
        p.EhMultiTexto
            ? atual is string[] linhas && string.Concat(linhas) == PoliticasDosNavegadores.HandlersJson
            : ComoNumero(atual) == 1;

    /// DWORD (int), QWORD (long) ou REG_SZ numérico ("1"): o Chromium também converte texto numérico em booleano.
    private static long? ComoNumero(object? v) => v switch
    {
        int i => i,
        long l => l,
        string s when long.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };
}
