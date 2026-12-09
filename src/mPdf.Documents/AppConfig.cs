using System.Text.Json;

namespace mPdf.Documents;

/// Tema visual do app (Plano 14, Task 1) — persistido em `AppConfig.ThemeMode`. **Escuro é o PADRÃO**
/// (o redesenho v2.0); Claro é a paleta do Plano 12, preservada e alternável pelo toggle em Sobre.
/// `Escuro = 0` de propósito (System.Text.Json serializa enum como número por padrão): um `config.json`
/// ANTIGO, sem o campo, cai no default do parâmetro do record (`ThemeMode.Escuro`), mesmo mecanismo que
/// já cobre `NitidezExtra`/tetos de undo pré-existentes — abrir o app pela 1ª vez após atualizar já
/// entrega o tema escuro sem migração de schema.
public enum ThemeMode
{
    Escuro,
    Claro,
}

/// Posição do menu de anotação (Plano 17, Task 3) — persistido em `AppConfig.PosicaoMenuAnotacao`.
/// **Flutuante é o PADRÃO** (comportamento atual: a pílula flutuante no centro-inferior do viewer);
/// `BarraLateral` move as MESMAS ferramentas para uma tira vertical de ícones no rail de 58px, acima do
/// ⚙. `Flutuante = 0` de propósito (System.Text.Json serializa enum como número): um `config.json`
/// ANTIGO, sem o campo, cai no default do parâmetro do record (`Flutuante`) — mesmo mecanismo já usado
/// por `ThemeMode`/`NitidezExtra` (abrir o app após atualizar mantém o comportamento de hoje, sem
/// migração de schema).
public enum PosicaoMenuAnotacao
{
    Flutuante,
    BarraLateral,
}

/// Opções do diálogo Digitalizar no modo manual (Tarefa 4). Os enums da digitalização moram em mPdf.App (que este
/// assembly não pode referenciar), então os campos são texto/número: `Origem` = Vidro/Alimentador/
/// AlimentadorFrenteEVerso, `Modo` = Colorido/TonsDeCinza/PretoEBranco, `Papel` = A4/Carta/Oficio (null =
/// Automático), `Dpi` 0 = padrão do modo. Um valor que o App não reconhece cai no padrão (nunca lança).
/// Qualidade da imagem (v2.21.0, no FIM com default null = o padrão do App, Original/Suave/Suave/Alta; o valor da
/// v2.20.0 escolhido de propósito é gravado por extenso): `Resolucao` = dpi final da
/// câmera (200/300/400/600; null = Original), `Realce` = Nenhum/Suave/Normal/Forte, `Nitidez` = Nenhuma/Suave/Forte,
/// `Compressao` = Economica/Normal/Alta/SemPerdas.
public sealed record OpcoesDigitalizacaoManual(
    string? DispositivoId = null,
    string? Origem = null,
    string? Modo = null,
    int Dpi = 0,
    string? Papel = null,
    bool Ocr = true,
    int? Resolucao = null,
    string? Realce = null,
    string? Nitidez = null,
    string? Compressao = null);

/// Opções da Digitalização rápida (Tarefa 6) — modo sem janela, disparado pelo ícone da bandeja ou pelo atalho global.
/// Campo PRÓPRIO, separado de <see cref="OpcoesDigitalizacaoManual"/> (o diálogo). Mesma regra de texto/número (os enums
/// moram em mPdf.App) e mesma tolerância: null/valor desconhecido = padrão, nunca lança.
/// Padrões: `Modo` null = TonsDeCinza; `Dpi` 0 = padrão do modo (scanner); `Origem` null = Vidro; `Papel` null =
/// Automático; OCR ligado; `Pasta` null = Documentos\Digitalizações (criada no 1º uso); `PadraoNome` null =
/// "Digitalização {data} {hora}"; `Clique` null = "UmClique" (1 clique = 1 PDF; a outra opção é "Lote"); Iniciar com o
/// Windows desligado; `Atalho` null = "Ctrl+Alt+D" ("" = sem atalho); `Sensibilidade` null = "Normal" (Baixa/Alta, só
/// para a captura automática do Lote); `Giro` null = "Automatico" (pelo texto, só com OCR; os giros fixos são
/// NaoGirar/Direita/MeiaVolta/Esquerda — T7). Campo novo no FIM com default: um config.json antigo sem ele continua
/// valendo (System.Text.Json usa o default do parâmetro), e nenhum outro campo (a pasta!) muda. Qualidade da imagem
/// (v2.21.0): `Resolucao`/`Realce`/`Nitidez`/`Compressao`, mesmos valores de <see cref="OpcoesDigitalizacaoManual"/>,
/// null = padrão.
public sealed record OpcoesDigitalizacaoRapida(
    string? DispositivoId = null,
    string? Modo = null,
    int Dpi = 0,
    string? Origem = null,
    string? Papel = null,
    bool Ocr = true,
    string? Pasta = null,
    string? PadraoNome = null,
    string? Clique = null,
    bool IniciarComWindows = false,
    string? Atalho = null,
    string? Sensibilidade = null,
    string? Giro = null,
    int? Resolucao = null,
    string? Realce = null,
    string? Nitidez = null,
    string? Compressao = null);

/// Configuração persistida do app (Task 3, Plano 3a) — JSON em `%AppData%\mPDF\config.json`, mesmo
/// exemplar de `RecentFilesStore` (mPdf.App.Services): diretório injetável no construtor (testes usam
/// um `TemporaryDirectory` próprio, nunca tocam no config real da máquina), `DefaultDirectory` estático
/// para produção. Mora em `mPdf.Documents` (não em `mPdf.App`) porque `DocumentSession.Save` — que
/// consulta `CriarBackup` — mora aqui e `mPdf.Documents` não pode referenciar `mPdf.App` (seria
/// circular: `mPdf.App` já referencia `mPdf.Documents`).
public sealed class AppConfig
{
    private readonly string _file;

    public AppConfig(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = Path.Combine(directory, "config.json");
    }

    /// Override de ISOLAMENTO DE TESTE (Plano 18) — se `MPDF_CONFIG_DIR` estiver setada (não-vazia), usa
    /// esse diretório em vez de `%AppData%\mPDF`. Mecanismo legítimo de override (não um hack): permite
    /// que TODO o processo de teste (inclusive `ShellTests`/`Task5Tests`, que constroem a `MainWindow` de
    /// PRODUÇÃO e por isso não recebem um `AppConfig` isolado via construtor) leia/grave um config com
    /// DEFAULTS, nunca o `%AppData%\mPDF\config.json` REAL da máquina onde os testes rodam (o usuário
    /// dogfooda o app e muda config real — sem este override, testes que dependem do default divergem
    /// "misteriosamente" nesta máquina). Em PRODUÇÃO a variável nunca é setada -> comportamento IDÊNTICO
    /// ao de sempre (`%AppData%\mPDF`).
    public static string DefaultDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("MPDF_CONFIG_DIR");
            return !string.IsNullOrEmpty(overrideDir)
                ? overrideDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "mPDF");
        }
    }

    /// Cria um `.bak` (`FilePath + ".bak"`) na primeira gravação de cada sessão de documento — default
    /// TRUE (comportamento seguro por padrão: preferir sobrar um backup a nunca ter um). Lido do disco
    /// a cada acesso (arquivo pequeno, poucas leituras por sessão de app — sem cache, para refletir uma
    /// mudança de configuração feita enquanto o app está aberto, se um dia houver UI de settings).
    public bool CriarBackup
    {
        get => Load().CriarBackup;
        set => Save(Load() with { CriarBackup = value });
    }

    /// Autor gravado no `/T` das anotações de marcação criadas pelo usuário (Task 6, Plano 3a — mesmo
    /// campo que `PdfEditor.AddAnnotation`/`ReadAnnotations` já tratam como "autor" via
    /// `PdfMarkupAnnotation.SetTitle`/`GetTitle`, ver doc XML lá). `null` persistido (nunca configurado
    /// pelo usuário ainda) cai no default `Environment.UserName` — mesmo espírito de "default seguro"
    /// de `CriarBackup`, só que aqui o default depende do AMBIENTE (não é um literal fixo), então não
    /// pode virar o valor default do parâmetro do record (seria congelado no momento errado, e mudaria
    /// o "usuário atual" de sessão em sessão sem refletir isso pra quem já salvou um Autor explícito).
    public string Autor
    {
        get => Load().Autor ?? Environment.UserName;
        set => Save(Load() with { Autor = value });
    }

    /// Teto de RAM do histórico de desfazer/refazer (Task 1, Plano 5) — espelha
    /// `DocumentSession.DefaultMaxUndoRamBytes` (256 MB) como default persistido. NÃO exposto na UI v1
    /// (brief) — nenhuma tela de configurações lê/grava isto ainda, mesmo estado de `CriarBackup`/
    /// `Autor` antes de existir uma tela de Settings; existe pra permitir ajuste futuro sem migração de
    /// schema (e pra `MainViewModel.OpenPath` já poder consultar um valor real hoje, em vez de um
    /// literal hardcoded, ao chamar `DocumentSession.OpenAsync`).
    /// Rider (revisão da Task 1, Plano 5): `Math.Max(1, ...)` no getter — `SnapshotStack`/`SpillableStack`
    /// (ver doc XML lá) já REJEITAM `< 1` com `ArgumentOutOfRangeException`. Sem o clamp aqui, um
    /// `config.json` editado à mão com `0` (ou um valor negativo) fazia TODA abertura de documento
    /// lançar dentro de `DocumentSession.OpenAsync` — nenhuma tela de Settings valida a entrada ainda
    /// (v1), então o único portão contra um valor inválido É este getter. Clampar aqui (não no setter)
    /// preserva o valor CRU gravado no disco (`Save`/`Load` continuam simétricos, útil se uma futura UI
    /// de Settings quiser mostrar/corrigir o valor bruto) — só a LEITURA usada por `OpenPath` nunca
    /// devolve um teto inválido.
    public long MaxUndoRamBytes
    {
        get => Math.Max(1, Load().MaxUndoRamBytes);
        set => Save(Load() with { MaxUndoRamBytes = value });
    }

    /// Teto de disco do histórico de desfazer/refazer (Task 1, Plano 5) — espelha
    /// `DocumentSession.DefaultMaxUndoSpillBytes` (2 GB). Mesma justificativa de não-exposição na UI v1
    /// que `MaxUndoRamBytes` acima. Rider (revisão da Task 1, Plano 5): mesmo clamp `Math.Max(1, ...)`
    /// no getter, mesmo motivo — ver doc XML de `MaxUndoRamBytes`.
    public long MaxUndoSpillBytes
    {
        get => Math.Max(1, Load().MaxUndoSpillBytes);
        set => Save(Load() with { MaxUndoSpillBytes = value });
    }

    /// Nitidez extra do texto (Task 2, Plano 13) — liga o SUPERSAMPLING de render (fator 2.0, ver
    /// `PageViewModel.ComputeRenderScale`/`DocumentViewModel.SupersampleFactor`) quando `true`. Default
    /// FALSE (mesmo espírito de "default seguro" de `CriarBackup`, mas na direção OPOSTA: aqui o default
    /// seguro é NÃO gastar memória/CPU extra pra ninguém — a MEDIÇÃO da Task 1 achou só um ganho PEQUENO
    /// de nitidez, e só no fator 2.0 — nunca 1.5 —, contra um custo real de ~4x memória/tempo de render
    /// por página; ligar isto é uma escolha explícita do usuário, não um "quanto mais opções ligadas,
    /// melhor"). Um `config.json` ANTIGO (gravado antes desta task) cai no default `false` do parâmetro
    /// do record — mesmo mecanismo que já cobre `MaxUndoRamBytes`/`MaxUndoSpillBytes` pra configs
    /// pré-Plano-5 (ver doc XML de `ConfigData` abaixo).
    public bool NitidezExtra
    {
        get => Load().NitidezExtra;
        set => Save(Load() with { NitidezExtra = value });
    }

    /// Tema visual persistido (Plano 14, Task 1) — default **Escuro** (ver doc XML de `ThemeMode`).
    /// Lido do disco a cada acesso (sem cache, mesmo espírito de `CriarBackup`/`NitidezExtra` — reflete
    /// uma troca feita com o app aberto, via o toggle em Sobre / ThemeService). Round-trip simétrico
    /// `Save`/`Load`, mesmo mecanismo dos outros campos.
    public ThemeMode ThemeMode
    {
        get => Load().ThemeMode;
        set => Save(Load() with { ThemeMode = value });
    }

    /// Posição do menu de anotação persistida (Plano 17, Task 3) — default **Flutuante** (ver doc XML de
    /// `PosicaoMenuAnotacao`). Lido do disco a cada acesso (sem cache, mesmo espírito de `ThemeMode`/
    /// `NitidezExtra` — reflete uma troca feita com o app aberto, via a opção do diálogo Configurações).
    /// Round-trip simétrico `Save`/`Load`, mesmo mecanismo dos outros campos.
    public PosicaoMenuAnotacao PosicaoMenuAnotacao
    {
        get => Load().PosicaoMenuAnotacao;
        set => Save(Load() with { PosicaoMenuAnotacao = value });
    }

    /// Últimas opções do diálogo Digitalizar (Tarefa 4 — o modo MANUAL, com janela). O modo rápido (Tarefa 6) terá
    /// o seu próprio campo: os dois não se misturam. Sem nada gravado = `new OpcoesDigitalizacaoManual()` (OCR ligado).
    public OpcoesDigitalizacaoManual DigitalizacaoManual
    {
        get => Load().DigitalizacaoManual ?? new OpcoesDigitalizacaoManual();
        set => Save(Load() with { DigitalizacaoManual = value });
    }

    /// Opções da Digitalização rápida (Tarefa 6). Sem nada gravado = `new OpcoesDigitalizacaoRapida()`.
    public OpcoesDigitalizacaoRapida DigitalizacaoRapida
    {
        get => Load().DigitalizacaoRapida ?? new OpcoesDigitalizacaoRapida();
        set => Save(Load() with { DigitalizacaoRapida = value });
    }

    /// Pasta do último "Salvar como" bem-sucedido (Digitalizar, Tarefa 5): o Salvar de uma aba digitalizada (sem
    /// arquivo de origem) sugere esta pasta; null (nunca salvou / config antigo) = Documentos.
    public string? UltimaPastaSalvar
    {
        get => Load().UltimaPastaSalvar;
        set => Save(Load() with { UltimaPastaSalvar = value });
    }

    /// v2.22.0 (navegadores): "Não perguntar de novo" no convite para escolher o mPDF como leitor padrão de PDF.
    public bool NaoConvidarLeitorPadrao
    {
        get => Load().NaoConvidarLeitorPadrao;
        set => Save(Load() with { NaoConvidarLeitorPadrao = value });
    }

    /// v2.22.0 (navegadores): "Agora não" no convite — não convida de novo antes deste momento (null = sem adiamento).
    public DateTimeOffset? ConviteLeitorPadraoAdiadoAte
    {
        get => Load().ConviteLeitorPadraoAdiadoAte;
        set => Save(Load() with { ConviteLeitorPadraoAdiadoAte = value });
    }

    // Task 1 (Plano 5): 2 campos NOVOS com valor default = as constantes de DocumentSession — um
    // config.json ANTIGO (gravado antes desta task, só com CriarBackup/Autor) continua desserializando
    // normalmente: System.Text.Json usa o default do PARÂMETRO do record pra qualquer propriedade
    // AUSENTE no JSON (testado: MaxUndoCeilings_OldConfigFileWithoutNewFields_FallsBackToDefaults).
    // Task 2 (Plano 13): mesmo mecanismo pro campo `NitidezExtra` novo — default `false` do parâmetro
    // cobre qualquer config.json gravado antes desta task.
    private sealed record ConfigData(
        bool CriarBackup = true,
        string? Autor = null,
        long MaxUndoRamBytes = DocumentSession.DefaultMaxUndoRamBytes,
        long MaxUndoSpillBytes = DocumentSession.DefaultMaxUndoSpillBytes,
        bool NitidezExtra = false,
        // Plano 14 (Task 1): default `ThemeMode.Escuro` cobre qualquer config.json gravado antes desta
        // task (mesmo mecanismo dos campos acima) — o app abre no tema escuro por padrão.
        ThemeMode ThemeMode = ThemeMode.Escuro,
        // Plano 17 (Task 3): default `PosicaoMenuAnotacao.Flutuante` (= 0) cobre qualquer config.json
        // gravado antes desta task — o menu de anotação continua flutuante por padrão, sem migração.
        PosicaoMenuAnotacao PosicaoMenuAnotacao = PosicaoMenuAnotacao.Flutuante,
        // Digitalizar (Tarefa 4): null (config antigo) = padrões do diálogo.
        OpcoesDigitalizacaoManual? DigitalizacaoManual = null,
        // Digitalizar (Tarefa 5): null (config antigo / nunca salvou) = Documentos.
        string? UltimaPastaSalvar = null,
        // Digitalizar (Tarefa 6): null (config antigo) = padrões da Digitalização rápida.
        OpcoesDigitalizacaoRapida? DigitalizacaoRapida = null,
        // v2.22.0 (navegadores): convite para escolher o mPDF como leitor padrão. Config antigo = convida.
        bool NaoConvidarLeitorPadrao = false,
        DateTimeOffset? ConviteLeitorPadraoAdiadoAte = null);

    // Revisão final (Minor 13): leitores concorrentes (atalho global, fechar-para-a-bandeja) e gravações das
    // Configurações. A gravação é atômica (arquivo temporário + troca), a leitura abre compartilhando a troca, e uma
    // leitura que ainda assim falhe por E/S (arquivo travado por outro processo, antivírus) devolve o último valor bom
    // lido deste arquivo — nunca o padrão (IniciarComWindows=false fecharia o mPDF em vez de escondê-lo) nem uma
    // exceção no WndProc do atalho.
    private static readonly object TravaDeGravacao = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConfigData> UltimoBom =
        new(StringComparer.OrdinalIgnoreCase);
    private const int TentativasDeEs = 5;
    // A troca falha (acesso negado) enquanto qualquer leitor tem o destino aberto, mesmo com FileShare.Delete; com
    // leitores frequentes 5 tentativas não bastam (falha vista no gate do instalador) — até ~2 s antes de desistir.
    private const int TentativasDeTroca = 25;

    private ConfigData Load()
    {
        for (int tentativa = 1; ; tentativa++)
        {
            try
            {
                if (!File.Exists(_file)) return new ConfigData();
                string json;
                using (var fs = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(fs))
                    json = r.ReadToEnd();
                var data = JsonSerializer.Deserialize<ConfigData>(json) ?? new ConfigData();
                UltimoBom[_file] = data;
                return data;
            }
            catch (JsonException) { return new ConfigData(); } // arquivo corrompido = default seguro, nunca crash
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (tentativa < TentativasDeEs) { Thread.Sleep(15 * tentativa); continue; }
                return UltimoBom.TryGetValue(_file, out var bom) ? bom : new ConfigData();
            }
        }
    }

    private void Save(ConfigData data)
    {
        var json = JsonSerializer.Serialize(data);
        lock (TravaDeGravacao)
        {
            var tmp = _file + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tmp, json);
                for (int tentativa = 1; ; tentativa++)
                {
                    try { File.Move(tmp, _file, overwrite: true); break; }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && tentativa < TentativasDeTroca)
                    {
                        Thread.Sleep(Math.Min(15 * tentativa, 100)); // um leitor de outro processo sem FileShare.Delete
                    }
                }
                UltimoBom[_file] = data;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
