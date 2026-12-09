using System.IO;
using System.Windows.Input;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Tests.DigitalizacaoRapida;

// Digitalizar (Tarefa 6): padrão do nome do arquivo (tokens, saneamento, nunca sobrescrever), configuração tipada da
// Digitalização rápida (padrões e ida-e-volta com o AppConfig) e o atalho de teclado (texto <-> teclas, validação).
public sealed class NomeEConfigRapidaTests : IDisposable
{
    private static readonly DateTime Quando = new(2026, 12, 4, 14, 32, 7);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-rapida-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ---------------------------------------------------------------- nome

    [Fact]
    public void Expandir_PadraoDefault_DataEHora()
    {
        Assert.Equal("Digitalização 2026-12-04 14h32",
            NomeDeArquivoDigitalizacao.Expandir(ConfigRapida.PadraoNomePadrao, Quando, 1));
    }

    [Theory]
    [InlineData("Doc {seq}", 7, "Doc 007")]
    [InlineData("{DATA}_{Hora}", 1, "2026-12-04_14h32")]
    [InlineData("Scan {seq} de {data}", 1234, "Scan 1234 de 2026-12-04")]
    [InlineData("sem tokens", 1, "sem tokens")]
    [InlineData("{desconhecido} {data}", 1, "{desconhecido} 2026-12-04")]
    public void Expandir_Tokens(string padrao, int seq, string esperado) =>
        Assert.Equal(esperado, NomeDeArquivoDigitalizacao.Expandir(padrao, Quando, seq));

    [Theory]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j", "a-b-c-d-e-f-g-h-i-j")]
    [InlineData("  nome com espaço.  ", "nome com espaço")]
    [InlineData("relatório...", "relatório")]
    [InlineData("CON", "_CON")]
    [InlineData("lpt1", "_lpt1")]
    [InlineData("", "Digitalização")]
    [InlineData("???", "---")]
    [InlineData("   ", "Digitalização")]
    public void Sanitizar_TiraCaracteresInvalidosENomesReservados(string entrada, string esperado) =>
        Assert.Equal(esperado, NomeDeArquivoDigitalizacao.Sanitizar(entrada));

    [Fact]
    public void Sanitizar_NomeEnorme_ECortado()
    {
        var nome = NomeDeArquivoDigitalizacao.Sanitizar(new string('x', 500));
        Assert.True(nome.Length <= NomeDeArquivoDigitalizacao.TamanhoMaximoDoNome);
    }

    [Fact]
    public void Exemplo_MostraONomeFinalComPdf()
    {
        Assert.Equal("Digitalização 2026-12-04 14h32.pdf", NomeDeArquivoDigitalizacao.Exemplo(ConfigRapida.PadraoNomePadrao, Quando));
        // .pdf digitado no padrão não vira ".pdf.pdf"
        Assert.Equal("Nota 2026-12-04.pdf", NomeDeArquivoDigitalizacao.Exemplo("Nota {data}.pdf", Quando));
        // padrão vazio cai no padrão default
        Assert.Equal("Digitalização 2026-12-04 14h32.pdf", NomeDeArquivoDigitalizacao.Exemplo("  ", Quando));
    }

    [Fact]
    public void CaminhoLivre_NuncaSobrescreve_AcrescentaSufixo()
    {
        var existentes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(@"C:\Scans", "Digitalização 2026-12-04 14h32.pdf"),
            Path.Combine(@"C:\Scans", "Digitalização 2026-12-04 14h32 (2).pdf"),
        };
        var c = NomeDeArquivoDigitalizacao.CaminhoLivre(@"C:\Scans", ConfigRapida.PadraoNomePadrao, Quando, existentes.Contains);
        Assert.Equal(Path.Combine(@"C:\Scans", "Digitalização 2026-12-04 14h32 (3).pdf"), c);
    }

    [Fact]
    public void CaminhoLivre_LivreNaPrimeira_SemSufixo()
    {
        var c = NomeDeArquivoDigitalizacao.CaminhoLivre(@"C:\Scans", ConfigRapida.PadraoNomePadrao, Quando, _ => false);
        Assert.Equal(Path.Combine(@"C:\Scans", "Digitalização 2026-12-04 14h32.pdf"), c);
    }

    [Fact]
    public void CaminhoLivre_ComSeq_UsaOProximoNumeroLivre_SemSufixo()
    {
        var existentes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(@"C:\Scans", "Doc 001.pdf"), Path.Combine(@"C:\Scans", "Doc 002.pdf"),
        };
        Assert.Equal(Path.Combine(@"C:\Scans", "Doc 003.pdf"),
            NomeDeArquivoDigitalizacao.CaminhoLivre(@"C:\Scans", "Doc {seq}", Quando, existentes.Contains));
    }

    // Revisão final (Minor 6, sonda S5): num padrão longo o teto de 120 caracteres corta o {seq} — todo número dava o
    // MESMO nome e o laço fazia ~1 milhão de File.Exists (minutos numa pasta de rede). Agora percebe a repetição e cai
    // no sufixo " (n)" na hora.
    [Fact]
    public void CaminhoLivre_SeqCortadoPeloTeto_NaoVarreUmMilhaoDeNomes()
    {
        var padrao = new string('x', 130) + " {seq}";
        var primeiro = Path.Combine(@"C:\Scans", new string('x', NomeDeArquivoDigitalizacao.TamanhoMaximoDoNome) + ".pdf");
        int consultas = 0;
        var c = NomeDeArquivoDigitalizacao.CaminhoLivre(@"C:\Scans", padrao, Quando, p => { consultas++; return p == primeiro; });
        Assert.Equal(Path.Combine(@"C:\Scans", new string('x', NomeDeArquivoDigitalizacao.TamanhoMaximoDoNome) + " (2).pdf"), c);
        Assert.True(consultas < 10, $"{consultas} consultas ao disco");
    }

    [Theory]
    [InlineData("Doc {seq}")]
    [InlineData("Doc")]
    public void CaminhoLivre_PastaComTudoOcupado_DesisteComErroPtBr_EmTempoLimitado(string padrao)
    {
        int consultas = 0;
        var ex = Assert.Throws<IOException>(() =>
            NomeDeArquivoDigitalizacao.CaminhoLivre(@"C:\Scans", padrao, Quando, _ => { consultas++; return true; }));
        Assert.StartsWith("Há arquivos demais com esse nome na pasta \"C:\\Scans\"", ex.Message);
        Assert.True(consultas <= 2 * NomeDeArquivoDigitalizacao.TetoDeTentativas + 2, $"{consultas} consultas ao disco");
    }

    [Fact]
    public void CaminhoLivre_ComparaSemDiferenciarMaiusculas_NoDiscoReal()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "DIGITALIZAÇÃO 2026-12-04 14H32.pdf"), [1]);
        var c = NomeDeArquivoDigitalizacao.CaminhoLivre(_dir, ConfigRapida.PadraoNomePadrao, Quando, File.Exists);
        Assert.EndsWith(" (2).pdf", c);
    }

    // ---------------------------------------------------------------- config tipada

    [Fact]
    public void Config_Padroes()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida());
        Assert.Null(c.DispositivoId);
        Assert.Equal(ModoDeCor.TonsDeCinza, c.Modo);
        Assert.Equal(200, c.DpiEfetivo);
        Assert.Equal(OrigemDoScanner.Vidro, c.Origem);
        Assert.Equal(PapelEscolhido.Automatico, c.Papel);
        Assert.Null(c.PapelPreferido);
        Assert.True(c.Ocr);
        Assert.Equal(ConfigRapida.PastaPadrao, c.Pasta);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Digitalizações"), ConfigRapida.PastaPadrao);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "mPDF", "Digitalizações"), ConfigRapida.PastaReserva);
        Assert.Equal("Digitalização {data} {hora}", c.PadraoNome);
        Assert.Equal(ComportamentoDoClique.UmClique, c.Clique);
        Assert.False(c.IniciarComWindows);
        Assert.Equal(AtalhoTeclado.Padrao, c.Atalho);
        Assert.Equal("Ctrl+Alt+D", c.Atalho!.ToString());
        Assert.Equal(SensibilidadeDoLote.Normal, c.Sensibilidade);
    }

    [Fact]
    public void Config_PretoEBranco_DpiPadrao300_EDpiExplicitoVence()
    {
        Assert.Equal(300, ConfigRapida.De(new OpcoesDigitalizacaoRapida(Modo: "PretoEBranco")).DpiEfetivo);
        Assert.Equal(600, ConfigRapida.De(new OpcoesDigitalizacaoRapida(Modo: "PretoEBranco", Dpi: 600)).DpiEfetivo);
    }

    [Fact]
    public void Config_ValoresDesconhecidos_CaemNoPadrao_SemLancar()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida(Modo: "Sepia", Origem: "Bandeja", Papel: "A0",
            Clique: "Triplo", Atalho: "Ctrl+Nada", Sensibilidade: "Máxima", Pasta: "   ", PadraoNome: " ", Dpi: -5));
        Assert.Equal(ModoDeCor.TonsDeCinza, c.Modo);
        Assert.Equal(OrigemDoScanner.Vidro, c.Origem);
        Assert.Equal(PapelEscolhido.Automatico, c.Papel);
        Assert.Equal(ComportamentoDoClique.UmClique, c.Clique);
        Assert.Equal(AtalhoTeclado.Padrao, c.Atalho);
        Assert.Equal(SensibilidadeDoLote.Normal, c.Sensibilidade);
        Assert.Equal(ConfigRapida.PastaPadrao, c.Pasta);
        Assert.Equal(ConfigRapida.PadraoNomePadrao, c.PadraoNome);
        Assert.Equal(200, c.DpiEfetivo);
    }

    [Fact]
    public void Config_AtalhoVazio_SemAtalho()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida(Atalho: ""));
        Assert.Null(c.Atalho);
        Assert.Equal("", c.ParaOpcoes().Atalho);
    }

    [Fact]
    public void Config_IdaEVolta_PeloAppConfig()
    {
        var c = ConfigRapida.De(new OpcoesDigitalizacaoRapida()) with
        {
            DispositivoId = "scan-1", Modo = ModoDeCor.Colorido, Dpi = 300, Origem = OrigemDoScanner.Alimentador,
            Papel = PapelEscolhido.Oficio, Ocr = false, Pasta = @"D:\Scans", PadraoNome = "Doc {seq}",
            Clique = ComportamentoDoClique.Lote, IniciarComWindows = true,
            Atalho = new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.F9),
            Sensibilidade = SensibilidadeDoLote.Alta,
        };
        var cfg = new AppConfig(_dir) { DigitalizacaoRapida = c.ParaOpcoes() };
        var lido = ConfigRapida.De(new AppConfig(_dir).DigitalizacaoRapida);
        Assert.Equal(c, lido);
        Assert.Equal(PapelDaFolha.Oficio, lido.PapelPreferido);
        Assert.Equal("Ctrl+Shift+F9", cfg.DigitalizacaoRapida.Atalho);
    }

    [Fact]
    public void Config_PadroesGravamNulo_ParaSeguirAPastaDocumentosDoUsuario()
    {
        var o = ConfigRapida.De(new OpcoesDigitalizacaoRapida()).ParaOpcoes();
        Assert.Equal(new OpcoesDigitalizacaoRapida(), o);
    }

    // ---------------------------------------------------------------- atalho

    [Theory]
    [InlineData("Ctrl+Alt+D", ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt, Key.D)]
    [InlineData("ctrl + shift + f9", ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Shift, Key.F9)]
    [InlineData("Win+Shift+1", ModificadoresDoAtalho.Win | ModificadoresDoAtalho.Shift, Key.D1)]
    [InlineData("Alt+Ctrl+PageDown", ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt, Key.PageDown)]
    public void Atalho_TryParse(string texto, ModificadoresDoAtalho mods, Key tecla)
    {
        Assert.True(AtalhoTeclado.TryParse(texto, out var a));
        Assert.Equal(new AtalhoTeclado(mods, tecla), a);
    }

    [Theory]
    [InlineData("")]
    [InlineData("D")]                // sem modificador
    [InlineData("Shift+D")]          // só Shift não serve (roubaria a letra maiúscula)
    [InlineData("Ctrl+Alt")]         // sem tecla
    [InlineData("Ctrl+Alt+Nada")]
    [InlineData("Ctrl+Alt+D+E")]
    public void Atalho_TryParse_Invalidos(string texto) => Assert.False(AtalhoTeclado.TryParse(texto, out _));

    [Fact]
    public void Atalho_Texto_OrdemFixa_EDigitos()
    {
        Assert.Equal("Ctrl+Alt+Shift+Win+F12",
            new AtalhoTeclado(ModificadoresDoAtalho.Win | ModificadoresDoAtalho.Shift | ModificadoresDoAtalho.Alt | ModificadoresDoAtalho.Ctrl, Key.F12).ToString());
        Assert.Equal("Ctrl+Alt+5", new AtalhoTeclado(ModificadoresDoAtalho.Ctrl | ModificadoresDoAtalho.Alt, Key.D5).ToString());
        Assert.Equal(0x44, AtalhoTeclado.Padrao.CodigoVirtual); // VK 'D'
        Assert.Equal(0x0001 | 0x0002, (int)AtalhoTeclado.Padrao.Modificadores); // MOD_ALT | MOD_CONTROL
    }

    [Fact]
    public void Atalho_DaCaptura_TeclaDeModificadorSozinha_AindaCapturando()
    {
        var r = AtalhoTeclado.DaCaptura(ModifierKeys.Control, Key.LeftCtrl);
        Assert.Null(r.Atalho);
        Assert.Null(r.Erro);
        Assert.Equal("Ctrl+…", r.Parcial);
    }

    [Fact]
    public void Atalho_DaCaptura_SemModificador_DaErroPtBr()
    {
        var r = AtalhoTeclado.DaCaptura(ModifierKeys.None, Key.D);
        Assert.Null(r.Atalho);
        Assert.Equal("Use Ctrl, Alt ou Win junto com a tecla.", r.Erro);
        var s = AtalhoTeclado.DaCaptura(ModifierKeys.Shift, Key.D);
        Assert.Equal("Use Ctrl, Alt ou Win junto com a tecla.", s.Erro);
    }

    [Theory] // atalhos da própria janela do mPDF: o atalho global os roubaria do app sem aviso (ex.: Ctrl+G = Ir para a página)
    [InlineData(ModifierKeys.Control, Key.G)]
    [InlineData(ModifierKeys.Control, Key.O)]
    [InlineData(ModifierKeys.Control, Key.F)]
    [InlineData(ModifierKeys.Control, Key.Z)]
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, Key.S)]
    [InlineData(ModifierKeys.Control | ModifierKeys.Shift, Key.D)]
    public void Atalho_DaCaptura_AtalhoDoProprioApp_DaErro(ModifierKeys mods, Key tecla)
    {
        var r = AtalhoTeclado.DaCaptura(mods, tecla);
        Assert.Null(r.Atalho);
        Assert.Contains("atalho do próprio mPDF", r.Erro);
    }

    [Fact]
    public void Atalho_DaCaptura_CtrlAltG_Continua()
        => Assert.NotNull(AtalhoTeclado.DaCaptura(ModifierKeys.Control | ModifierKeys.Alt, Key.G).Atalho);

    [Fact]
    public void Atalho_DaCaptura_Completo()
    {
        var r = AtalhoTeclado.DaCaptura(ModifierKeys.Control | ModifierKeys.Alt, Key.D);
        Assert.Equal(AtalhoTeclado.Padrao, r.Atalho);
        Assert.Null(r.Erro);
    }
}
