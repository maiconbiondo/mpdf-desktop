using Microsoft.Win32;
using mPdf.App.Services.Navegadores;
using Xunit;

namespace mPdf.App.Tests.Navegadores;

/// A classe REAL do registro, contra uma chave DESCARTÁVEL do HKCU (criada e apagada pelo teste). Nunca o HKLM.
/// Pega troca de visão (Registry32), de tipo (MultiString -> String, DWord -> QWord) e Apagar/Ler de coisa ausente.
public sealed class RegistroDaMaquinaWindowsTests : IDisposable
{
    private readonly string _raiz = $@"Software\mPDF-Tests\{Guid.NewGuid():N}";
    private readonly RegistroDaMaquinaWindows _reg = new(RegistryHive.CurrentUser, RegistryView.Registry64);

    public void Dispose()
    {
        using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        try { hkcu.DeleteSubKeyTree(_raiz, throwOnMissingSubKey: false); } catch (UnauthorizedAccessException) { }
        try
        {
            using var pai = hkcu.OpenSubKey(@"Software\mPDF-Tests", writable: false);
            if (pai is { SubKeyCount: 0, ValueCount: 0 }) hkcu.DeleteSubKey(@"Software\mPDF-Tests", throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException) { }
    }

    private RegistryValueKind Tipo(string chave, string nome)
    {
        using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var k = hkcu.OpenSubKey(chave)!;
        return k.GetValueKind(nome);
    }

    [Fact] // produção: HKLM na visão 64-bit
    public void Padrao_EHklm64()
    {
        var reg = new RegistroDaMaquinaWindows();
        Assert.Equal(RegistryHive.LocalMachine, reg.Colmeia);
        Assert.Equal(RegistryView.Registry64, reg.Visao);
    }

    [Fact]
    public void Dword_IdaEVolta_ComOTipoCerto()
    {
        var chave = _raiz + @"\Policies\X";
        _reg.GravarDword(chave, "AlwaysOpenPdfExternally", 1);
        Assert.Equal(1, _reg.Ler(chave, "AlwaysOpenPdfExternally"));
        Assert.Equal(RegistryValueKind.DWord, Tipo(chave, "AlwaysOpenPdfExternally"));
    }

    [Fact]
    public void MultiTexto_IdaEVolta_ComOTipoCerto()
    {
        var chave = _raiz + @"\Policies\Firefox";
        _reg.GravarMultiTexto(chave, "Handlers", [PoliticasDosNavegadores.HandlersJson]);
        Assert.Equal(new[] { PoliticasDosNavegadores.HandlersJson }, _reg.Ler(chave, "Handlers"));
        Assert.Equal(RegistryValueKind.MultiString, Tipo(chave, "Handlers"));
    }

    [Fact]
    public void Ler_ChaveOuValorAusente_Null()
    {
        Assert.Null(_reg.Ler(_raiz + @"\Nao\Existe", "x"));
        _reg.GravarDword(_raiz, "a", 1);
        Assert.Null(_reg.Ler(_raiz, "b"));
    }

    [Fact]
    public void Apagar_Ausente_NaoLanca_EPresente_Apaga()
    {
        _reg.Apagar(_raiz + @"\Nao\Existe", "x");
        _reg.GravarDword(_raiz, "a", 1);
        _reg.Apagar(_raiz, "b");
        _reg.Apagar(_raiz, "a");
        Assert.Null(_reg.Ler(_raiz, "a"));
    }

    [Fact] // o gravador inteiro sobre o registro real (raiz descartável no lugar do HKLM): ligar e desligar
    public void Gravador_SobreORegistroReal_LigaEDesliga()
    {
        var prefixado = new Prefixado(_reg, _raiz);
        prefixado.RegistrarComoInstalador(); // registra o "instalador"
        var g = new GravadorDePoliticas(prefixado);

        g.Ligar();
        Assert.True(g.Ler().Ligado);
        Assert.Equal(RegistryValueKind.DWord, Tipo(_raiz + @"\SOFTWARE\Policies\Google\Chrome", "AlwaysOpenPdfExternally"));
        g.Desligar();
        Assert.False(g.Ler().Ligado);
    }

    /// Põe todas as chaves (relativas ao HKLM) debaixo da raiz descartável.
    private sealed class Prefixado(IRegistroDaMaquina reg, string raiz) : IRegistroDaMaquina
    {
        private string P(string chave) => raiz + "\\" + chave;
        public object? Ler(string chave, string nome) => reg.Ler(P(chave), nome);
        public void GravarDword(string chave, string nome, int valor) => reg.GravarDword(P(chave), nome, valor);
        public void GravarMultiTexto(string chave, string nome, string[] valor) => reg.GravarMultiTexto(P(chave), nome, valor);
        public void Apagar(string chave, string nome) => reg.Apagar(P(chave), nome);

        public void RegistrarComoInstalador()
        {
            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var k = hkcu.CreateSubKey(P(PoliticasDosNavegadores.ChaveAplicativosRegistrados));
            k.SetValue(LeitorPadraoPdf.NomeRegistrado, @"Software\mPDF\Capabilities", RegistryValueKind.String);
        }
    }
}
