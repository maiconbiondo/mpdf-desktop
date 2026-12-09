using mPdf.Documents;
using Xunit;

namespace mPdf.Documents.Tests;

// Task 3 (Plano 3a): exemplar de RecentFilesStoreTests (mPdf.App.Tests) — diretório injetável no
// construtor, nunca toca %AppData%\mPDF real durante os testes.
public class AppConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-cfg-{Guid.NewGuid():N}");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // Revisão final (Minor 13): o atalho global e o fechar-para-a-bandeja leem o config enquanto as Configurações
    // gravam. Uma leitura no meio de uma gravação não pode cair no padrão (IniciarComWindows=false fecharia o mPDF em
    // vez de escondê-lo) nem lançar IOException no WndProc do atalho.
    [Fact]
    public void LeiturasDuranteGravacoes_NuncaCaemNoPadrao_NemLancam()
    {
        var escritor = new AppConfig(_dir);
        escritor.Autor = "inicial";
        var leitor = new AppConfig(_dir);
        Exception? erro = null;
        int padroes = 0;
        using var parar = new CancellationTokenSource();
        var leitura = Task.Run(() =>
        {
            try
            {
                while (!parar.IsCancellationRequested)
                    if (leitor.Autor is null) Interlocked.Increment(ref padroes);
            }
            catch (Exception ex) { erro = ex; }
        });
        for (int i = 0; i < 300; i++) escritor.Autor = "autor " + i; // cada gravação reescreve o arquivo inteiro
        parar.Cancel();
        leitura.Wait(TimeSpan.FromSeconds(30));
        Assert.Null(erro);
        Assert.Equal(0, padroes);
        Assert.Equal("autor 299", new AppConfig(_dir).Autor);
        Assert.Equal(["config.json"], Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).ToArray()); // sem .tmp
    }

    [Fact]
    public void ArquivoTravadoPorOutroProcesso_LeituraDevolveOUltimoValorBom_EmVezDoPadrao()
    {
        var c = new AppConfig(_dir);
        c.CriarBackup = false;
        Assert.False(c.CriarBackup); // lido com sucesso: vira o último valor bom
        using (new FileStream(Path.Combine(_dir, "config.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(c.CriarBackup); // padrão seria true
    }

    [Fact] // default seguro: CriarBackup=true mesmo sem config.json existente ainda (1º uso do app)
    public void CriarBackup_DefaultsToTrue_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.True(config.CriarBackup);
    }

    [Fact] // set persiste entre INSTÂNCIAS diferentes (mesmo padrão de RecentFilesStore.Add/Load)
    public void CriarBackup_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.CriarBackup = false;

        var c2 = new AppConfig(_dir);
        Assert.False(c2.CriarBackup);
    }

    [Fact] // set true -> false -> true de novo (garante que o valor não fica "preso" na 1ª mudança)
    public void CriarBackup_CanBeToggledBackAndForth()
    {
        var config = new AppConfig(_dir);
        config.CriarBackup = false;
        Assert.False(config.CriarBackup);
        config.CriarBackup = true;
        Assert.True(config.CriarBackup);
    }

    [Fact] // arquivo corrompido -> default seguro (true), nunca lança (mesmo tratamento de RecentFilesStore.Load)
    public void CriarBackup_CorruptedFile_ReturnsDefaultTrue_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);

        Assert.True(config.CriarBackup);
    }

    // ---- Task 6 (Plano 3a): Autor -----------------------------------------------------------------

    [Fact] // default: sem config.json ainda -> Environment.UserName (nunca um literal fixo/vazio)
    public void Autor_DefaultsToEnvironmentUserName_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.Equal(Environment.UserName, config.Autor);
    }

    [Fact] // set persiste entre INSTÂNCIAS diferentes (mesmo padrão de CriarBackup acima)
    public void Autor_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.Autor = "Fulano de Tal";

        var c2 = new AppConfig(_dir);
        Assert.Equal("Fulano de Tal", c2.Autor);
    }

    [Fact] // arquivo corrompido -> default seguro (Environment.UserName), nunca lança
    public void Autor_CorruptedFile_ReturnsDefaultUserName_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);

        Assert.Equal(Environment.UserName, config.Autor);
    }

    // ---- Task 1 (Plano 5): tetos de undo (RAM/disco) -- NÃO exposto na UI v1 (brief), mas persistido
    // como qualquer outra config, MESMO exemplar de CriarBackup/Autor acima.

    [Fact] // default: sem config.json ainda -> DocumentSession.DefaultMaxUndoRamBytes (256 MB)
    public void MaxUndoRamBytes_DefaultsToDocumentSessionDefault_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.Equal(DocumentSession.DefaultMaxUndoRamBytes, config.MaxUndoRamBytes);
    }

    [Fact]
    public void MaxUndoRamBytes_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.MaxUndoRamBytes = 123_456;

        var c2 = new AppConfig(_dir);
        Assert.Equal(123_456, c2.MaxUndoRamBytes);
    }

    [Fact] // default: sem config.json ainda -> DocumentSession.DefaultMaxUndoSpillBytes (2 GB)
    public void MaxUndoSpillBytes_DefaultsToDocumentSessionDefault_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.Equal(DocumentSession.DefaultMaxUndoSpillBytes, config.MaxUndoSpillBytes);
    }

    [Fact]
    public void MaxUndoSpillBytes_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.MaxUndoSpillBytes = 987_654_321;

        var c2 = new AppConfig(_dir);
        Assert.Equal(987_654_321, c2.MaxUndoSpillBytes);
    }

    [Fact] // arquivo corrompido -> defaults seguros, nunca lança (mesmo tratamento de CriarBackup/Autor)
    public void MaxUndoCeilings_CorruptedFile_ReturnDefaults_NeverThrow()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);

        Assert.Equal(DocumentSession.DefaultMaxUndoRamBytes, config.MaxUndoRamBytes);
        Assert.Equal(DocumentSession.DefaultMaxUndoSpillBytes, config.MaxUndoSpillBytes);
    }

    [Fact] // config.json ANTIGO (de antes desta task, só CriarBackup/Autor) continua legível -- os 2
    // campos NOVOS caem no default (System.Text.Json usa o valor default do record pra propriedade
    // ausente no JSON), sem exigir migração nem quebrar a leitura do que já existia.
    public void MaxUndoCeilings_OldConfigFileWithoutNewFields_FallsBackToDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"CriarBackup":false,"Autor":"Fulano"}""");

        var config = new AppConfig(_dir);

        Assert.False(config.CriarBackup); // campo antigo continua lendo certo
        Assert.Equal("Fulano", config.Autor);
        Assert.Equal(DocumentSession.DefaultMaxUndoRamBytes, config.MaxUndoRamBytes); // campo novo -> default
        Assert.Equal(DocumentSession.DefaultMaxUndoSpillBytes, config.MaxUndoSpillBytes);
    }

    // ---- Rider (revisão da Task 1, Plano 5): clamp Math.Max(1, ...) nos getters -----------------------
    //
    // Achado real (não hipotético): um config.json editado à mão com um teto 0 (ou negativo) fazia TODA
    // abertura de documento lançar `ArgumentOutOfRangeException` dentro de `SnapshotStack`/`SpillableStack`
    // (ver doc XML de `SnapshotStack` — "É preciso... pelo menos 1 byte") — `MainViewModel.OpenPath` passa
    // `config.MaxUndoRamBytes`/`MaxUndoSpillBytes` direto pra `DocumentSession.OpenAsync`, sem nenhum
    // gate no meio. Os testes abaixo gravam o JSON diretamente (mesmo padrão de
    // `MaxUndoCeilings_OldConfigFileWithoutNewFields_FallsBackToDefaults` acima) — `AppConfig` não tem
    // setter capaz de gravar um valor inválido de propósito (o próprio setter aceita qualquer long, mas
    // nenhum teste de produção jamais chamaria `config.MaxUndoRamBytes = 0`; o cenário real é edição
    // manual do arquivo).

    [Fact] // 0 no arquivo -> getter devolve 1 (nunca o valor cru que faria SnapshotStack lançar)
    public void MaxUndoRamBytes_ZeroInFile_ClampsToOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoRamBytes":0}""");

        var config = new AppConfig(_dir);

        Assert.Equal(1, config.MaxUndoRamBytes);
    }

    [Fact] // negativo no arquivo -> mesmo clamp pra 1 (não só o caso 0)
    public void MaxUndoRamBytes_NegativeInFile_ClampsToOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoRamBytes":-500}""");

        var config = new AppConfig(_dir);

        Assert.Equal(1, config.MaxUndoRamBytes);
    }

    [Fact] // mesmo clamp pro teto de disco (0 no arquivo -> 1)
    public void MaxUndoSpillBytes_ZeroInFile_ClampsToOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoSpillBytes":0}""");

        var config = new AppConfig(_dir);

        Assert.Equal(1, config.MaxUndoSpillBytes);
    }

    [Fact] // Rider (revisão desta task): faltava o espelho do caso negativo pro teto de disco -- mesmo
    // par que MaxUndoRamBytes já tinha (Zero + Negativo), agora simétrico pros 2 campos.
    public void MaxUndoSpillBytes_NegativeInFile_ClampsToOne()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoSpillBytes":-500}""");

        var config = new AppConfig(_dir);

        Assert.Equal(1, config.MaxUndoSpillBytes);
    }

    [Fact] // valor válido (> 1) no arquivo passa direto -- o clamp não interfere no caminho normal
    public void MaxUndoRamBytes_ValidValueInFile_PassesThroughUnclamped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoRamBytes":999}""");

        var config = new AppConfig(_dir);

        Assert.Equal(999, config.MaxUndoRamBytes);
    }

    [Fact] // Rider (revisão desta task): mesmo espelho pro teto de disco -- fechando o trio completo
    // (Zero/Negativo/Válido) pros 2 campos, não só pra MaxUndoRamBytes.
    public void MaxUndoSpillBytes_ValidValueInFile_PassesThroughUnclamped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"MaxUndoSpillBytes":999}""");

        var config = new AppConfig(_dir);

        Assert.Equal(999, config.MaxUndoSpillBytes);
    }

    // ---- Task 2 (Plano 13): NitidezExtra -- mesmo trio de provas de CriarBackup/Autor acima ------------

    [Fact] // default seguro: DESLIGADO mesmo sem config.json existente ainda (1º uso do app) -- ao
    // contrário de CriarBackup (default true), aqui o default seguro é NÃO gastar memória/CPU extra pra
    // ninguém (ver doc XML de AppConfig.NitidezExtra).
    public void NitidezExtra_DefaultsToFalse_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.False(config.NitidezExtra);
    }

    [Fact] // set persiste entre INSTÂNCIAS diferentes (mesmo padrão de CriarBackup/Autor)
    public void NitidezExtra_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.NitidezExtra = true;

        var c2 = new AppConfig(_dir);
        Assert.True(c2.NitidezExtra);
    }

    [Fact] // true -> false -> true de novo (garante que o valor não fica "preso" na 1ª mudança)
    public void NitidezExtra_CanBeToggledBackAndForth()
    {
        var config = new AppConfig(_dir);
        config.NitidezExtra = true;
        Assert.True(config.NitidezExtra);
        config.NitidezExtra = false;
        Assert.False(config.NitidezExtra);
    }

    [Fact] // arquivo corrompido -> default seguro (false), nunca lança (mesmo tratamento de CriarBackup/Autor)
    public void NitidezExtra_CorruptedFile_ReturnsDefaultFalse_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);

        Assert.False(config.NitidezExtra);
    }

    [Fact] // config.json ANTIGO (de antes desta task, sem o campo NitidezExtra) continua legível -- o
    // campo NOVO cai no default `false` (System.Text.Json usa o default do parâmetro do record pra
    // propriedade AUSENTE no JSON), sem exigir migração nem quebrar a leitura do que já existia -- mesmo
    // mecanismo já provado por MaxUndoCeilings_OldConfigFileWithoutNewFields_FallsBackToDefaults.
    public void NitidezExtra_OldConfigFileWithoutField_FallsBackToFalse()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"CriarBackup":false,"Autor":"Fulano"}""");

        var config = new AppConfig(_dir);

        Assert.False(config.NitidezExtra);
        Assert.False(config.CriarBackup); // campos antigos continuam lendo certo
        Assert.Equal("Fulano", config.Autor);
    }

    // ---- Plano 14 (Task 1): ThemeMode -- default ESCURO + round-trip, mesmo trio das provas acima -------

    [Fact] // DECISÃO DO PLANO 14: o app abre no tema ESCURO por padrão (AppConfig novo -> Escuro).
    public void ThemeMode_DefaultsToEscuro_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.Equal(ThemeMode.Escuro, config.ThemeMode);
    }

    [Fact] // troca pro claro persiste entre instâncias (o toggle de Sobre salva a escolha)
    public void ThemeMode_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.ThemeMode = ThemeMode.Claro;

        var c2 = new AppConfig(_dir);
        Assert.Equal(ThemeMode.Claro, c2.ThemeMode);
    }

    [Fact] // Escuro -> Claro -> Escuro (round-trip completo, valor não fica preso)
    public void ThemeMode_CanBeToggledBackAndForth()
    {
        var config = new AppConfig(_dir);
        config.ThemeMode = ThemeMode.Claro;
        Assert.Equal(ThemeMode.Claro, config.ThemeMode);
        config.ThemeMode = ThemeMode.Escuro;
        Assert.Equal(ThemeMode.Escuro, config.ThemeMode);
    }

    [Fact] // arquivo corrompido -> default seguro (Escuro), nunca lança
    public void ThemeMode_CorruptedFile_ReturnsDefaultEscuro_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);
        Assert.Equal(ThemeMode.Escuro, config.ThemeMode);
    }

    [Fact] // config.json ANTIGO (sem o campo ThemeMode) cai no default Escuro -- suíte pré-existente que
    // não conhece ThemeMode continua lendo os campos que conhece; nenhuma migração de schema.
    public void ThemeMode_OldConfigFileWithoutField_FallsBackToEscuro()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"CriarBackup":false,"Autor":"Fulano","NitidezExtra":true}""");

        var config = new AppConfig(_dir);

        Assert.Equal(ThemeMode.Escuro, config.ThemeMode);
        Assert.False(config.CriarBackup); // campos antigos continuam lendo certo
        Assert.Equal("Fulano", config.Autor);
        Assert.True(config.NitidezExtra);
    }

    // ---- Plano 17 (Task 3): PosicaoMenuAnotacao -- default FLUTUANTE + round-trip, mesmo trio das provas acima

    [Fact] // DECISÃO DO PLANO 17: o menu de anotação começa FLUTUANTE (comportamento de hoje) -> AppConfig
    // novo -> Flutuante.
    public void PosicaoMenuAnotacao_DefaultsToFlutuante_WhenNoConfigFileExists()
    {
        var config = new AppConfig(_dir);
        Assert.Equal(PosicaoMenuAnotacao.Flutuante, config.PosicaoMenuAnotacao);
    }

    [Fact] // trocar pra barra lateral persiste entre instâncias (a opção do diálogo Configurações salva a escolha)
    public void PosicaoMenuAnotacao_SetPersistsAcrossInstances()
    {
        var c1 = new AppConfig(_dir);
        c1.PosicaoMenuAnotacao = PosicaoMenuAnotacao.BarraLateral;

        var c2 = new AppConfig(_dir);
        Assert.Equal(PosicaoMenuAnotacao.BarraLateral, c2.PosicaoMenuAnotacao);
    }

    [Fact] // Flutuante -> BarraLateral -> Flutuante (round-trip completo, valor não fica preso)
    public void PosicaoMenuAnotacao_CanBeToggledBackAndForth()
    {
        var config = new AppConfig(_dir);
        config.PosicaoMenuAnotacao = PosicaoMenuAnotacao.BarraLateral;
        Assert.Equal(PosicaoMenuAnotacao.BarraLateral, config.PosicaoMenuAnotacao);
        config.PosicaoMenuAnotacao = PosicaoMenuAnotacao.Flutuante;
        Assert.Equal(PosicaoMenuAnotacao.Flutuante, config.PosicaoMenuAnotacao);
    }

    [Fact] // arquivo corrompido -> default seguro (Flutuante), nunca lança
    public void PosicaoMenuAnotacao_CorruptedFile_ReturnsDefaultFlutuante_NeverThrows()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ isto não é json válido");

        var config = new AppConfig(_dir);
        Assert.Equal(PosicaoMenuAnotacao.Flutuante, config.PosicaoMenuAnotacao);
    }

    [Fact] // config.json ANTIGO (sem o campo PosicaoMenuAnotacao) cai no default Flutuante -- nenhuma
    // migração de schema; os campos que a versão antiga conhecia continuam lendo certo.
    public void PosicaoMenuAnotacao_OldConfigFileWithoutField_FallsBackToFlutuante()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"CriarBackup":false,"Autor":"Fulano","ThemeMode":1}""");

        var config = new AppConfig(_dir);

        Assert.Equal(PosicaoMenuAnotacao.Flutuante, config.PosicaoMenuAnotacao);
        Assert.False(config.CriarBackup); // campos antigos continuam lendo certo
        Assert.Equal("Fulano", config.Autor);
        Assert.Equal(ThemeMode.Claro, config.ThemeMode);
    }

    // Digitalizar (Tarefa 4): opções do diálogo (modo MANUAL) — separadas das do modo rápido (Tarefa 6).
    [Fact]
    public void DigitalizacaoManual_DefaultsSemConfig_OcrLigadoEResto_Nulo()
    {
        var o = new AppConfig(_dir).DigitalizacaoManual;
        Assert.True(o.Ocr);
        Assert.Null(o.DispositivoId);
        Assert.Null(o.Origem);
        Assert.Null(o.Modo);
        Assert.Equal(0, o.Dpi);
        Assert.Null(o.Papel);
    }

    [Fact]
    public void DigitalizacaoManual_PersisteEntreInstancias_SemMexerNosOutrosCampos()
    {
        var c1 = new AppConfig(_dir) { ThemeMode = ThemeMode.Claro };
        c1.DigitalizacaoManual = new OpcoesDigitalizacaoManual("cam-1", "Alimentador", "PretoEBranco", 300, "Carta", false);
        var c2 = new AppConfig(_dir);
        Assert.Equal(new OpcoesDigitalizacaoManual("cam-1", "Alimentador", "PretoEBranco", 300, "Carta", false), c2.DigitalizacaoManual);
        Assert.Equal(ThemeMode.Claro, c2.ThemeMode);
    }

    [Fact]
    public void DigitalizacaoManual_ConfigAntigoSemOCampo_CaiNoPadrao()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{\"CriarBackup\":false}");
        var c = new AppConfig(_dir);
        Assert.True(c.DigitalizacaoManual.Ocr);
        Assert.False(c.CriarBackup);
    }

    [Fact]
    public void UltimaPastaSalvar_NuloSemConfigEAntigo_PersisteSemMexerNosOutros()
    {
        Assert.Null(new AppConfig(_dir).UltimaPastaSalvar);
        var c1 = new AppConfig(_dir) { ThemeMode = ThemeMode.Claro };
        c1.UltimaPastaSalvar = @"C:\Pasta\Salvos";
        var c2 = new AppConfig(_dir);
        Assert.Equal(@"C:\Pasta\Salvos", c2.UltimaPastaSalvar);
        Assert.Equal(ThemeMode.Claro, c2.ThemeMode);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{\"CriarBackup\":false}");
        Assert.Null(new AppConfig(_dir).UltimaPastaSalvar);
    }
    // Digitalizar (Tarefa 6): opções da Digitalização rápida — campo PRÓPRIO, separado do modo manual.
    [Fact]
    public void DigitalizacaoRapida_DefaultsSemConfig()
    {
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Null(o.DispositivoId);
        Assert.Null(o.Modo);            // null = Tons de cinza
        Assert.Equal(0, o.Dpi);         // 0 = padrão do modo (scanner)
        Assert.Null(o.Origem);          // null = Vidro
        Assert.Null(o.Papel);           // null = Automático
        Assert.True(o.Ocr);
        Assert.Null(o.Pasta);           // null = Documentos\Digitalizações
        Assert.Null(o.PadraoNome);      // null = "Digitalização {data} {hora}"
        Assert.Null(o.Clique);          // null = 1 clique = 1 PDF
        Assert.False(o.IniciarComWindows);
        Assert.Null(o.Atalho);          // null = Ctrl+Alt+D
        Assert.Null(o.Sensibilidade);   // null = Normal
    }

    [Fact]
    public void DigitalizacaoRapida_PersisteEntreInstancias_SemMexerNoManualNemNosOutros()
    {
        var c1 = new AppConfig(_dir) { ThemeMode = ThemeMode.Claro };
        c1.DigitalizacaoManual = new OpcoesDigitalizacaoManual("cam-1", Modo: "Colorido");
        var r = new OpcoesDigitalizacaoRapida("scan-9", "PretoEBranco", 300, "Alimentador", "Carta", false,
            @"D:\Scans", "Doc {seq}", "Lote", true, "Ctrl+Shift+F9", "Alta");
        c1.DigitalizacaoRapida = r;
        var c2 = new AppConfig(_dir);
        Assert.Equal(r, c2.DigitalizacaoRapida);
        Assert.Equal(new OpcoesDigitalizacaoManual("cam-1", Modo: "Colorido"), c2.DigitalizacaoManual);
        Assert.Equal(ThemeMode.Claro, c2.ThemeMode);
    }

    [Fact]
    public void DigitalizacaoRapida_ConfigAntigoSemOCampo_CaiNoPadrao()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{\"CriarBackup\":false}");
        var c = new AppConfig(_dir);
        Assert.Equal(new OpcoesDigitalizacaoRapida(), c.DigitalizacaoRapida);
        Assert.False(c.CriarBackup);
    }

    // T7 (pedido do teste real): a pasta escolhida — e as outras opções da Digitalização rápida — sobrevivem a uma
    // ATUALIZAÇÃO. O instalador não toca em %AppData%\mPDF (mpdf.iss); o que resta é o formato: um config.json gravado
    // pela versão ANTERIOR (sem os campos novos, como "Giro") tem de ser lido inteiro pela nova, e campos que esta versão
    // não conhece (de uma versão mais nova, ou removidos) não podem zerar a pasta.
    private const string BlocoDaVersaoAnterior = """
        {"CriarBackup":true,"Autor":null,"ThemeMode":1,"DigitalizacaoRapida":{"DispositivoId":"\\\\?\\usb#vid_046d&pid_085b",
        "Modo":"Colorido","Dpi":300,"Origem":null,"Papel":"Carta","Ocr":false,"Pasta":"D:\\Scans\\Contratos",
        "PadraoNome":"Contrato {seq}","Clique":"Lote","IniciarComWindows":true,"Atalho":"Ctrl+Shift+F9","Sensibilidade":"Alta"}}
        """;

    [Fact]
    public void DigitalizacaoRapida_ConfigDaVersaoAnterior_MantemAPastaETodasAsOpcoes()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), BlocoDaVersaoAnterior);
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Equal(new OpcoesDigitalizacaoRapida(@"\\?\usb#vid_046d&pid_085b", "Colorido", 300, null, "Carta", false,
            @"D:\Scans\Contratos", "Contrato {seq}", "Lote", true, "Ctrl+Shift+F9", "Alta", Giro: null), o);
    }

    [Fact]
    public void DigitalizacaoRapida_CamposDesconhecidosEFaltando_NaoZeramAPasta()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """
            {"CampoDoFuturo":[1,2],"DigitalizacaoRapida":{"Pasta":"E:\\Digitalizações","OpcaoDoFuturo":{"x":1},
            "Giro":"Esquerda","PadraoNome":"Nota {data}"}}
            """);
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Equal(@"E:\Digitalizações", o.Pasta);
        Assert.Equal("Nota {data}", o.PadraoNome);
        Assert.Equal("Esquerda", o.Giro);
        Assert.True(o.Ocr);     // faltando = padrão do parâmetro (OCR ligado), não false
        Assert.Null(o.Atalho);  // faltando = Ctrl+Alt+D, não "sem atalho"
    }

    [Fact]
    public void DigitalizacaoRapida_GravarOutraOpcaoDepoisDaAtualizacao_NaoPerdeOBloco()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), BlocoDaVersaoAnterior);
        var c = new AppConfig(_dir) { ThemeMode = ThemeMode.Escuro, UltimaPastaSalvar = @"C:\Saidas" };
        c.DigitalizacaoManual = new OpcoesDigitalizacaoManual(Modo: "PretoEBranco");
        var o = new AppConfig(_dir).DigitalizacaoRapida;
        Assert.Equal(@"D:\Scans\Contratos", o.Pasta);
        Assert.Equal("Contrato {seq}", o.PadraoNome);
        Assert.Equal("Ctrl+Shift+F9", o.Atalho);
        Assert.True(o.IniciarComWindows);
        // o campo novo grava e volta junto com o resto
        new AppConfig(_dir).DigitalizacaoRapida = o with { Giro = "MeiaVolta" };
        Assert.Equal(o with { Giro = "MeiaVolta" }, new AppConfig(_dir).DigitalizacaoRapida);
    }
    // v2.21.0 (Qualidade da imagem): Resolucao/Realce/Nitidez/Compressao no FIM dos dois blocos, null = padrão. Um
    // config.json da v2.20.0 (sem os campos) carrega com eles nulos e sem mexer em mais nada (a pasta!).
    [Fact]
    public void Qualidade_ConfigDaV2_20_SemOsCampos_FicaNula_EAPastaNaoMuda()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """
            {"DigitalizacaoManual":{"Modo":"Colorido","Dpi":300,"Ocr":false},
            "DigitalizacaoRapida":{"Pasta":"D:\\Scans","Giro":"Direita","Ocr":false}}
            """);
        var c = new AppConfig(_dir);
        var m = c.DigitalizacaoManual;
        Assert.Equal(new OpcoesDigitalizacaoManual(Modo: "Colorido", Dpi: 300, Ocr: false), m);
        Assert.Null(m.Resolucao); Assert.Null(m.Realce); Assert.Null(m.Nitidez); Assert.Null(m.Compressao);
        var r = c.DigitalizacaoRapida;
        Assert.Equal(@"D:\Scans", r.Pasta);
        Assert.Equal("Direita", r.Giro);
        Assert.False(r.Ocr);
        Assert.Null(r.Resolucao); Assert.Null(r.Realce); Assert.Null(r.Nitidez); Assert.Null(r.Compressao);
    }

    [Fact]
    public void Qualidade_IdaEVolta_NosDoisBlocos_SemMisturar()
    {
        var c1 = new AppConfig(_dir);
        c1.DigitalizacaoManual = new OpcoesDigitalizacaoManual(Modo: "Colorido", Resolucao: 300, Realce: "Suave", Nitidez: "Forte", Compressao: "Alta");
        c1.DigitalizacaoRapida = new OpcoesDigitalizacaoRapida(Pasta: @"E:\X", Resolucao: 600, Realce: "Nenhum", Nitidez: "Suave", Compressao: "SemPerdas");
        var c2 = new AppConfig(_dir);
        Assert.Equal(new OpcoesDigitalizacaoManual(Modo: "Colorido", Resolucao: 300, Realce: "Suave", Nitidez: "Forte", Compressao: "Alta"), c2.DigitalizacaoManual);
        Assert.Equal(new OpcoesDigitalizacaoRapida(Pasta: @"E:\X", Resolucao: 600, Realce: "Nenhum", Nitidez: "Suave", Compressao: "SemPerdas"), c2.DigitalizacaoRapida);
    }

    // v2.22.0 (navegadores): convite para escolher o mPDF como leitor padrão. Campos novos no FIM com default.
    [Fact]
    public void ConviteLeitorPadrao_ConfigAntigo_CaiNosPadroes()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), """{"CriarBackup":false,"ThemeMode":1}""");

        var config = new AppConfig(_dir);

        Assert.False(config.NaoConvidarLeitorPadrao);
        Assert.Null(config.ConviteLeitorPadraoAdiadoAte);
        Assert.False(config.CriarBackup);
        Assert.Equal(ThemeMode.Claro, config.ThemeMode);
    }

    [Fact]
    public void ConviteLeitorPadrao_PersisteEntreInstancias()
    {
        var quando = new DateTimeOffset(2026, 12, 12, 9, 30, 0, TimeSpan.FromHours(-3));
        var c1 = new AppConfig(_dir) { NaoConvidarLeitorPadrao = true, ConviteLeitorPadraoAdiadoAte = quando };

        var c2 = new AppConfig(_dir);

        Assert.True(c2.NaoConvidarLeitorPadrao);
        Assert.Equal(quando, c2.ConviteLeitorPadraoAdiadoAte);
    }
}
