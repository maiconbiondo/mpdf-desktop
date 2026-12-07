using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.Documents;

namespace mPdf.App.ViewModels;

/// Digitalizar (Tarefa 6): a aba "Digitalização" das Configurações. Diferente dos toggles da aba Geral (aplicam ao
/// vivo), esta aba tem "Salvar": a pasta precisa ser conferida (gravável) e o Run do HKCU / atalho global são
/// re-aplicados de uma vez. Fechar o diálogo com alterações pendentes pergunta Salvar/Descartar/Cancelar (revisão
/// final, Minor 10 — ver <see cref="ConfiguracoesViewModel.PodeFecharAsync"/>). "Testar agora" usa a config do
/// formulário SEM salvar (T7: numa janela de prévia para o ajuste fino).
public sealed partial class ConfiguracoesDigitalizacaoViewModel : ObservableObject
{
    public const string RotuloAutomatico = "Automático (primeiro aparelho disponível)";
    public const string TextoSemAtalho = "Nenhum";

    private readonly AppConfig _config;
    private readonly ServicosDaConfigDigitalizacao _servicos;
    private readonly Func<DateTime> _agora;
    private ConfigRapida _salva;
    private bool _carregando;

    public ConfiguracoesDigitalizacaoViewModel(AppConfig config, ServicosDaConfigDigitalizacao servicos, Func<DateTime>? agora = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _servicos = servicos ?? throw new ArgumentNullException(nameof(servicos));
        _agora = agora ?? (() => DateTime.Now);
        _salva = ConfigRapida.De(_config.DigitalizacaoRapida);
        Preencher(_salva);
        avisoAtalho = _servicos.ConflitoAtual();
        Carregamento = CarregarAparelhosAsync();
    }

    /// Aba sem dependências injetadas: usa as do App (instância primária) ou as inertes.
    public static ConfiguracoesDigitalizacaoViewModel CriarPadrao(AppConfig config) =>
        new(config, ServicosDaConfigDigitalizacao.Atual ?? ServicosDaConfigDigitalizacao.Inertes());

    /// Listagem dos aparelhos (os testes aguardam por ela).
    public Task Carregamento { get; }

    // ---------------------------------------------------------------- opções dos ComboBoxes

    public ObservableCollection<OpcaoDoDigitalizar<string?>> Aparelhos { get; } = [];

    public IReadOnlyList<OpcaoDoDigitalizar<ModoDeCor>> Modos { get; } =
    [
        new(ModoDeCor.Colorido, "Colorido"),
        new(ModoDeCor.TonsDeCinza, "Tons de cinza"),
        new(ModoDeCor.PretoEBranco, "Preto e branco"),
    ];

    public IReadOnlyList<OpcaoDoDigitalizar<int>> Resolucoes { get; } =
    [
        new(0, "Padrão (200 dpi; 300 em preto e branco)"),
        new(150, "150 dpi"),
        new(200, "200 dpi"),
        new(300, "300 dpi"),
        new(600, "600 dpi"),
    ];

    public IReadOnlyList<OpcaoDoDigitalizar<OrigemDoScanner>> Origens { get; } =
    [
        new(OrigemDoScanner.Vidro, "Vidro"),
        new(OrigemDoScanner.Alimentador, "Alimentador"),
        new(OrigemDoScanner.AlimentadorFrenteEVerso, "Alimentador frente e verso"),
    ];

    public IReadOnlyList<OpcaoDoDigitalizar<PapelEscolhido>> Papeis { get; } =
    [
        new(PapelEscolhido.Automatico, "Automático"),
        new(PapelEscolhido.A4, "A4"),
        new(PapelEscolhido.Carta, "Carta"),
        new(PapelEscolhido.Oficio, "Ofício"),
    ];

    /// T7: "Girar a página" (convenção do Girar do diálogo: à direita = horário).
    public IReadOnlyList<OpcaoDoDigitalizar<GiroDaPagina>> Giros { get; } =
    [
        new(GiroDaPagina.Automatico, "Automático (pelo texto — precisa do OCR)"),
        new(GiroDaPagina.NaoGirar, "Não girar"),
        new(GiroDaPagina.Direita, "90° à direita"),
        new(GiroDaPagina.MeiaVolta, "180°"),
        new(GiroDaPagina.Esquerda, "90° à esquerda"),
    ];

    public const string DicaGiroSemOcr = "Sem o OCR, o Automático não gira a página. Ligue o OCR ou escolha um giro fixo.";

    /// v2.21.0 "Qualidade da imagem" (as mesmas listas do diálogo e da prévia).
    public IReadOnlyList<OpcaoDoDigitalizar<int>> ResolucoesFinais => OpcoesDeQualidade.Resolucoes;
    public IReadOnlyList<OpcaoDoDigitalizar<RealceDaFolha>> Realces => OpcoesDeQualidade.Realces;
    public IReadOnlyList<OpcaoDoDigitalizar<NitidezDaFolha>> Nitidezes => OpcoesDeQualidade.Nitidezes;
    public IReadOnlyList<OpcaoDoDigitalizar<CompressaoDaPagina>> Compressoes => OpcoesDeQualidade.Compressoes;

    public IReadOnlyList<OpcaoDoDigitalizar<ComportamentoDoClique>> Cliques { get; } =
    [
        new(ComportamentoDoClique.UmClique, "1 clique = 1 PDF"),
        new(ComportamentoDoClique.Lote, "Lote (captura cada folha nova; 2º clique finaliza)"),
    ];

    public IReadOnlyList<OpcaoDoDigitalizar<SensibilidadeDoLote>> Sensibilidades { get; } =
    [
        new(SensibilidadeDoLote.Baixa, "Baixa"),
        new(SensibilidadeDoLote.Normal, "Normal"),
        new(SensibilidadeDoLote.Alta, "Alta"),
    ];

    // ---------------------------------------------------------------- campos

    [ObservableProperty] private string? dispositivoId;
    [ObservableProperty] private ModoDeCor modo;
    [ObservableProperty] private int dpi;
    [ObservableProperty] private OrigemDoScanner origem;
    [ObservableProperty] private PapelEscolhido papel;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvisoGiro))]
    private bool ocr;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvisoGiro))]
    private GiroDaPagina giro;
    [ObservableProperty] private string pasta = "";

    // v2.21.0: resolução final (câmera; 0 = Original), realce, nitidez (câmera) e compressão (câmera e scanner).
    [ObservableProperty] private int resolucaoFinal = QualidadeDaImagem.Padrao.Resolucao;
    [ObservableProperty] private RealceDaFolha realce = QualidadeDaImagem.Padrao.Realce;
    [ObservableProperty] private NitidezDaFolha nitidez = QualidadeDaImagem.Padrao.Nitidez;
    [ObservableProperty] private CompressaoDaPagina compressao = QualidadeDaImagem.Padrao.Compressao;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Exemplo))]
    private string padraoNome = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EhLote))]
    private ComportamentoDoClique clique;

    [ObservableProperty] private SensibilidadeDoLote sensibilidade;
    [ObservableProperty] private bool iniciarComWindows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDoAtalho))]
    private AtalhoTeclado? atalho;

    /// Texto parcial enquanto o usuário segura só os modificadores ("Ctrl+…"); null = mostra o atalho.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoDoAtalho))]
    private string? capturaParcial;

    /// Conflito ou atalho recusado (pt-BR).
    [ObservableProperty] private string? avisoAtalho;

    /// Erro do Salvar (pasta sem gravação etc.).
    [ObservableProperty] private string? erro;

    /// "Salvo." depois de um Salvar bem-sucedido; some na próxima alteração.
    [ObservableProperty] private string? mensagem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestarAgoraCommand))]
    private bool testando;

    /// Conferindo a pasta (fora da thread da UI — uma pasta de rede fora do ar leva o timeout do SMB).
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SalvarAlteracoesCommand))]
    private bool salvando;

    public bool EhLote => Clique == ComportamentoDoClique.Lote;

    /// Automático sem OCR = não gira (não há motor para ler o texto): a aba avisa perto do combo.
    public string? AvisoGiro => Giro == GiroDaPagina.Automatico && !Ocr ? DicaGiroSemOcr : null;

    public string Exemplo => "Exemplo: " + NomeDeArquivoDigitalizacao.Exemplo(PadraoNome, _agora());

    public string TextoDoAtalho => CapturaParcial ?? Atalho?.ToString() ?? TextoSemAtalho;

    public bool TemAlteracoes => Montar() != _salva;

    private static readonly HashSet<string> NaoSaoCampos =
    [
        nameof(TemAlteracoes), nameof(Exemplo), nameof(TextoDoAtalho), nameof(CapturaParcial), nameof(AvisoAtalho),
        nameof(Erro), nameof(Mensagem), nameof(Testando), nameof(EhLote), nameof(Salvando), nameof(AvisoGiro),
    ];

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_carregando || e.PropertyName is null || NaoSaoCampos.Contains(e.PropertyName)) return;
        Mensagem = null;
        base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(TemAlteracoes)));
    }

    /// A config que o formulário representa agora.
    public ConfigRapida Montar() => new(
        string.IsNullOrWhiteSpace(DispositivoId) ? null : DispositivoId,
        Modo, Dpi, Origem, Papel, Ocr,
        string.IsNullOrWhiteSpace(Pasta) ? "" : Pasta.Trim(),
        string.IsNullOrWhiteSpace(PadraoNome) ? ConfigRapida.PadraoNomePadrao : PadraoNome.Trim(),
        Clique, IniciarComWindows, Atalho, Sensibilidade, Giro)
    {
        Qualidade = new QualidadeDaImagem(ResolucaoFinal, Realce, Nitidez, Compressao),
    };

    private void Preencher(ConfigRapida c)
    {
        _carregando = true;
        try
        {
            DispositivoId = c.DispositivoId;
            Modo = c.Modo;
            Dpi = c.Dpi;
            Origem = c.Origem;
            Papel = c.Papel;
            Ocr = c.Ocr;
            Giro = c.Giro;
            ResolucaoFinal = c.Qualidade.Resolucao;
            Realce = c.Qualidade.Realce;
            Nitidez = c.Qualidade.Nitidez;
            Compressao = c.Qualidade.Compressao;
            Pasta = c.Pasta;
            PadraoNome = c.PadraoNome;
            Clique = c.Clique;
            Sensibilidade = c.Sensibilidade;
            IniciarComWindows = c.IniciarComWindows;
            Atalho = c.Atalho;
            CapturaParcial = null;
        }
        finally { _carregando = false; }
        OnPropertyChanged(nameof(TemAlteracoes));
    }

    private async Task CarregarAparelhosAsync()
    {
        Aparelhos.Add(new(null, RotuloAutomatico));
        IReadOnlyList<DispositivoDeDigitalizacao> lista;
        try { lista = await _servicos.Catalogo.ListarAsync(); }
        catch (Exception ex) when (ex is DigitalizacaoException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            lista = [];
        }
        foreach (var d in lista)
            Aparelhos.Add(new(d.Id, $"{(d.Tipo == TipoDeFonte.Camera ? "Câmera" : "Scanner")}: {d.Nome}"));
        // Aparelho salvo que não está conectado agora: continua escolhido (a Digitalização rápida avisa ao usar).
        var salvo = _salva.DispositivoId;
        if (salvo is not null && Aparelhos.All(a => a.Valor != salvo))
            Aparelhos.Add(new(salvo, "Aparelho salvo (não conectado agora)"));
        // O ComboBox pode ter zerado a seleção enquanto o item não existia: restaura sem marcar alteração.
        if (DispositivoId != salvo && !TemAlteracoesAlemDoAparelho())
        {
            _carregando = true;
            try { DispositivoId = salvo; } finally { _carregando = false; }
            OnPropertyChanged(nameof(TemAlteracoes));
        }
    }

    private bool TemAlteracoesAlemDoAparelho() => Montar() with { DispositivoId = _salva.DispositivoId } != _salva;

    // ---------------------------------------------------------------- atalho

    /// Tecla apertada na caixa de captura (code-behind já trocou Key.System por SystemKey). Devolve true = tratada.
    public bool CapturarTecla(ModifierKeys modificadores, Key tecla)
    {
        if (modificadores == ModifierKeys.None && tecla is Key.Tab) return false;           // deixa navegar
        if (modificadores == ModifierKeys.None && tecla is Key.Escape) { FimDaCaptura(); return false; }
        var c = AtalhoTeclado.DaCaptura(modificadores, tecla);
        if (c.Parcial is not null)
        {
            CapturaParcial = c.Parcial;
            return true;
        }
        CapturaParcial = null;
        if (c.Erro is not null)
        {
            AvisoAtalho = c.Erro;
            return true;
        }
        var novo = c.Atalho!;
        if (!_servicos.AtalhoDisponivel(novo))
        {
            AvisoAtalho = $"O atalho {novo} já está em uso por outro programa. Escolha outro.";
            return true;
        }
        AvisoAtalho = null;
        Atalho = novo;
        return true;
    }

    /// Modificadores soltos sem tecla, ou a caixa perdeu o foco: volta a mostrar o atalho atual.
    public void FimDaCaptura() => CapturaParcial = null;

    private bool _atalhoSuspenso;

    /// Revisão final I12: a caixa de captura ganhou o foco — o atalho global sai do Windows para a combinação chegar
    /// aqui (senão o atalho atual dispara uma digitalização e um atalho de outro programa nunca chega à caixa).
    public void EntrouNaCaixaDoAtalho()
    {
        if (_atalhoSuspenso) return;
        _atalhoSuspenso = true;
        _servicos.SuspenderAtalho();
    }

    /// A caixa perdeu o foco (ou o diálogo fechou): o atalho volta. Idempotente.
    public void SaiuDaCaixaDoAtalho()
    {
        FimDaCaptura();
        if (!_atalhoSuspenso) return;
        _atalhoSuspenso = false;
        _servicos.RetomarAtalho();
    }

    [RelayCommand]
    private void LimparAtalho()
    {
        CapturaParcial = null;
        AvisoAtalho = null;
        Atalho = null;
    }

    [RelayCommand]
    private void RestaurarAtalhoPadrao()
    {
        CapturaParcial = null;
        if (!_servicos.AtalhoDisponivel(AtalhoTeclado.Padrao))
        {
            AvisoAtalho = $"O atalho {AtalhoTeclado.Padrao} já está em uso por outro programa. Escolha outro.";
            return;
        }
        AvisoAtalho = null;
        Atalho = AtalhoTeclado.Padrao;
    }

    // ---------------------------------------------------------------- ações

    [RelayCommand]
    private void EscolherPasta()
    {
        var escolhida = _servicos.EscolherPasta(string.IsNullOrWhiteSpace(Pasta) ? null : Pasta);
        if (!string.IsNullOrWhiteSpace(escolhida)) Pasta = escolhida;
    }

    /// Confere a pasta, grava no config.json e aplica Run + atalho. false = não salvou (ver <see cref="Erro"/>).
    /// Revisão final (Minor 9): a conferência (grava e apaga um arquivo-sonda) roda FORA da thread da UI — uma pasta de
    /// rede fora do ar congelava o diálogo pelo timeout do SMB (20–60 s). Grava a config que estava no formulário no
    /// clique.
    public async Task<bool> SalvarAsync()
    {
        if (Salvando) return false;
        var cfg = Montar();
        Salvando = true;
        try
        {
            var verificar = _servicos.VerificarPasta;
            Erro = await Task.Run(() => verificar(cfg.Pasta));
        }
        finally { Salvando = false; }
        if (Erro is not null) return false;
        _config.DigitalizacaoRapida = cfg.ParaOpcoes();
        _salva = cfg;
        AvisoAtalho = _servicos.Aplicar(cfg);
        OnPropertyChanged(nameof(TemAlteracoes));
        Mensagem = "Configurações de digitalização salvas.";
        return true;
    }

    private bool PodeSalvar() => !Salvando;

    [RelayCommand(CanExecute = nameof(PodeSalvar))]
    private Task SalvarAlteracoes() => SalvarAsync();

    [RelayCommand]
    public void Descartar()
    {
        Erro = null;
        Preencher(_salva);
        AvisoAtalho = _servicos.ConflitoAtual();
    }

    private bool PodeTestar() => !Testando;

    /// T7: abre a prévia do teste (câmera ao vivo / scanner + resultado processado) com os valores do formulário, SEM
    /// salvar a config; a prévia ajusta Cor/Papel/Girar aqui mesmo. Só grava um PDF se o usuário pedir "Salvar este teste".
    [RelayCommand(CanExecute = nameof(PodeTestar))]
    private async Task TestarAgora()
    {
        Testando = true;
        try { await _servicos.Testar(this); }
        finally { Testando = false; }
    }
}
