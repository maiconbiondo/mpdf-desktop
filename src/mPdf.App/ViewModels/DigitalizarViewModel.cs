using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.Documents;
using mPdf.Editing;

namespace mPdf.App.ViewModels;

/// O que o painel da direita do diálogo mostra.
public enum EstadoDoDigitalizar
{
    /// Nenhuma câmera nem scanner: mensagem + "Procurar de novo".
    SemDispositivo,
    /// Operação em curso (procurar, ligar a câmera, foto, digitalizar, recorte, montagem, OCR): progresso + Cancelar.
    Ocupado,
    /// Prévia ao vivo + Capturar (Espaço).
    Camera,
    /// Scanner pronto + Digitalizar.
    Scanner,
    /// Revisão da página selecionada (original com os cantos + resultado).
    Pagina,
    /// Falha em pt-BR + Tentar de novo.
    Erro,
    /// Aparelho desligado sem erro (abertura cancelada / janela minimizada): "Ligar de novo".
    Inativo,
}

/// Papel escolhido no diálogo. `Automatico` = o processador encaixa no papel mais próximo (A4/Carta/Ofício).
public enum PapelEscolhido { Automatico, A4, Carta, Oficio }

/// Uma opção de um seletor segmentado (valor + rótulo pt-BR). `ToString` = rótulo (nome acessível do item).
public sealed record OpcaoDoDigitalizar<T>(T Valor, string Rotulo)
{
    public override string ToString() => Rotulo;
}

/// O que o diálogo devolve ao chamador (Tarefa 5 abre a aba / insere as páginas).
/// `OcrFalhou` (revisão final I5): o OCR foi pedido e nenhuma página ganhou texto (o motor real conta as falhas em vez de
/// lançar) — quem abre o resultado avisa que o PDF não é pesquisável.
public sealed record ResultadoDigitalizacao(byte[] Pdf, string NomeSugerido, int Paginas, bool OcrAplicado, bool OcrFalhou = false);

/// Uma página da faixa de baixo: a captura (compactada) + como tratá-la + as imagens de exibição.
public sealed partial class PaginaDigitalizada : ObservableObject
{
    private BitmapSource? _resultadoBase; // sem giro; `Resultado` = base girada

    internal PaginaDigitalizada(PaginaCapturada captura, ModoDeCor modo, PapelDaFolha? papel, BitmapSource? original)
    {
        Captura = captura;
        Modo = modo;
        Papel = papel;
        Original = original;
    }

    public PaginaCapturada Captura { get; }
    public TipoDeFonte Fonte => Captura.Fonte;
    public ModoDeCor Modo { get; }
    public PapelDaFolha? Papel { get; }
    public int LarguraOrigem => Captura.LarguraPx;
    public int AlturaOrigem => Captura.AlturaPx;

    /// Foto original reduzida (só câmera) — fundo do editor de cantos.
    public BitmapSource? Original { get; }

    [ObservableProperty] private BitmapSource? resultado;
    [ObservableProperty] private int rotacao;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NomeAcessivel))] private int numero;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RecorteAlterado))] private IReadOnlyList<PontoDaFolha> cantos = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RecorteAlterado))] private IReadOnlyList<PontoDaFolha> cantosEmEdicao = [];
    [ObservableProperty] private double dpi;
    [ObservableProperty] private string? avisoBorda;
    [ObservableProperty] private string? avisoResolucao;

    /// Cantos escolhidos pelo usuário (Aplicar recorte / Usar imagem inteira); null = detecção automática.
    public IReadOnlyList<PontoDaFolha>? CantosManuais { get; private set; }

    public bool EhDaCamera => Fonte == TipoDeFonte.Camera;

    /// Os cantos arrastados ainda não foram aplicados.
    public bool RecorteAlterado => !CantosEmEdicao.SequenceEqual(Cantos);

    public string NomeAcessivel => $"Página {Numero}";

    /// Página girada à mão (`Rotacao` ≠ 0) não passa pela orientação automática (revisão M5: o usuário já a conferiu).
    public PaginaParaMontar ParaMontar() =>
        new(Captura, new OpcoesDaFolha(Modo, Rotacao, CantosManuais, Papel), OrientacaoAutomatica: Rotacao == 0);

    internal void Aplicar(FolhaProcessada folha, BitmapSource? resultadoBase, IReadOnlyList<PontoDaFolha>? manuais)
    {
        CantosManuais = manuais;
        Cantos = folha.Cantos;
        CantosEmEdicao = folha.Cantos;
        Dpi = folha.Dpi;
        AvisoBorda = folha.BordaNaoEncontrada
            ? "Borda da folha não encontrada — ajuste os cantos ou use a imagem inteira"
            : null;
        AvisoResolucao = folha.ResolucaoBaixaParaOcr ? $"Resolução baixa (≈{folha.Dpi:0} dpi) — o OCR pode falhar" : null;
        _resultadoBase = resultadoBase;
        Resultado = ImagensDaDigitalizacao.Girar(_resultadoBase, Rotacao);
    }

    internal void AplicarDoScanner(BitmapSource? resultadoBase)
    {
        Dpi = Captura.DpiX;
        _resultadoBase = resultadoBase;
        Resultado = ImagensDaDigitalizacao.Girar(_resultadoBase, Rotacao);
    }

    internal void Girar90()
    {
        Rotacao = (Rotacao + 90) % 360;
        Resultado = ImagensDaDigitalizacao.Girar(_resultadoBase, Rotacao);
    }
}

/// Digitalizar (Tarefa 4): VM do diálogo de digitalização (modo manual). Câmera de documentos (prévia ao vivo, foto,
/// cantos ajustáveis) ou scanner WIA (vidro/alimentador); faixa de páginas (girar/apagar/reordenar); Concluir monta o
/// PDF (`MontadorDePdfDigitalizado`) e aplica o OCR (`ServicoDeOcr`) se marcado. Toda falha das fontes chega em pt-BR
/// (`DigitalizacaoException`) e aparece no painel — nunca exceção crua.
///
/// Câmera: aberta ao iniciar e ao trocar de aparelho; liberada ao fechar, ao trocar, em erro e ao minimizar
/// (`SuspenderAsync`). O evento `Falhou` (câmera desconectada no meio da prévia) chega em thread qualquer e é levado
/// à UI por `naUi`.
public sealed partial class DigitalizarViewModel : ObservableObject
{
    public const string DicaPretoEBranco = "Só texto — fotos e carimbos coloridos perdem detalhe.";
    private static readonly int[] ResolucoesPadrao = [150, 200, 300, 600];

    private readonly ICatalogoDeFontes _catalogo;
    private readonly AppConfig _config;
    private readonly Func<string, bool> _confirmar;
    private readonly IProcessamentoDaDigitalizacao _proc;
    private readonly Func<IReadOnlyList<PaginaParaMontar>, bool, IProgress<int>?, CancellationToken, ResultadoDaMontagem> _montar;
    private readonly Func<byte[], IProgress<OcrProgress>?, CancellationToken, Task<ResultadoDoOcrEmPdf>> _ocr;
    private readonly Action<Action> _naUi;
    private readonly Func<DateTime> _agora;
    private readonly Action<Exception> _registrarFalha;

    private IFonteDeDigitalizacao? _fonteAberta;
    private CancellationTokenSource? _op;
    private bool _opDeProcessamento;
    private CapacidadesDoScanner? _capacidades;
    private OrigemDoScanner? _origemSalva;
    private string? _dispositivoSalvo;
    private bool _carregando, _selecionandoInterno, _trocandoDispositivo, _concluido, _suspensa;
    private EstadoDoDigitalizar _estadoAntesDeSuspender;
    private EstadoDoDigitalizar _estadoAntesDeRefazer;

    public DigitalizarViewModel(
        ICatalogoDeFontes catalogo,
        AppConfig config,
        PintorDePrevia pintor,
        Func<string, bool> confirmar,
        IProcessamentoDaDigitalizacao? processamento = null,
        Func<IReadOnlyList<PaginaParaMontar>, bool, IProgress<int>?, CancellationToken, ResultadoDaMontagem>? montar = null,
        Func<byte[], IProgress<OcrProgress>?, CancellationToken, Task<ResultadoDoOcrEmPdf>>? ocr = null,
        Action<Action>? naUi = null,
        Func<DateTime>? agora = null,
        Action<Exception>? registrarFalha = null)
    {
        _catalogo = catalogo ?? throw new ArgumentNullException(nameof(catalogo));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        Pintor = pintor ?? throw new ArgumentNullException(nameof(pintor));
        _confirmar = confirmar ?? throw new ArgumentNullException(nameof(confirmar));
        _proc = processamento ?? ProcessamentoPadrao.Instancia;
        _montar = montar ?? MontarPadrao;
        _ocr = ocr ?? OcrPadraoAsync;
        if (naUi is null)
        {
            var d = Dispatcher.CurrentDispatcher;
            naUi = a => d.BeginInvoke(a);
        }
        _naUi = naUi;
        _agora = agora ?? (() => DateTime.Now);
        _registrarFalha = registrarFalha ?? CrashLog.Append;

        Paginas.CollectionChanged += Paginas_CollectionChanged;
        OpcoesDeModo = new ObservableCollection<OpcaoDoDigitalizar<ModoDeCor>>(TodosOsModos);
        CarregarOpcoes(_config.DigitalizacaoManual);
    }

    /// O aparelho aberto agora (null = nenhum). Trocar avisa o "Refazer" (revisão M1: aparelho com erro, desligado ou
    /// ainda reabrindo = botão desabilitado, não um clique sem efeito).
    private IFonteDeDigitalizacao? FonteAberta
    {
        get => _fonteAberta;
        set
        {
            if (ReferenceEquals(_fonteAberta, value)) return;
            _fonteAberta = value;
            OnPropertyChanged(nameof(PodeRefazer));
            RefazerCommand.NotifyCanExecuteChanged();
        }
    }

    // ---------------------------------------------------------------- estado exposto

    public PintorDePrevia Pintor { get; }
    public ObservableCollection<DispositivoDeDigitalizacao> Dispositivos { get; } = [];
    public ObservableCollection<PaginaDigitalizada> Paginas { get; } = [];
    public ObservableCollection<OpcaoDoDigitalizar<OrigemDoScanner>> Origens { get; } = [];
    public ObservableCollection<OpcaoDoDigitalizar<ModoDeCor>> OpcoesDeModo { get; }
    public ObservableCollection<int> Resolucoes { get; } = [];

    public IReadOnlyList<OpcaoDoDigitalizar<PapelEscolhido>> OpcoesDePapel { get; } =
    [
        new(PapelEscolhido.Automatico, "Automático"),
        new(PapelEscolhido.A4, "A4"),
        new(PapelEscolhido.Carta, "Carta"),
        new(PapelEscolhido.Oficio, "Ofício"),
    ];

    private static readonly OpcaoDoDigitalizar<ModoDeCor>[] TodosOsModos =
    [
        new(ModoDeCor.Colorido, "Colorido"),
        new(ModoDeCor.TonsDeCinza, "Tons de cinza"),
        new(ModoDeCor.PretoEBranco, "Preto e branco"),
    ];

    /// Tarefa da última troca de aparelho disparada sozinha (setter, falha da câmera) — os testes aguardam por ela.
    public Task TrocaEmAndamento { get; private set; } = Task.CompletedTask;

    public ResultadoDigitalizacao? Resultado { get; private set; }

    /// Concluir terminou: a janela fecha com o resultado.
    public event EventHandler<ResultadoDigitalizacao>? Concluido;

    [ObservableProperty] private EstadoDoDigitalizar estado = EstadoDoDigitalizar.Ocupado;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeConcluir), nameof(PodeRefazer))]
    [NotifyCanExecuteChangedFor(nameof(RefazerCommand))]
    private bool ocupado;
    [ObservableProperty] private bool podeCancelarOperacao;
    [ObservableProperty] private string? textoDoProgresso = "Procurando câmeras e scanners…";
    [ObservableProperty] private double? progresso; // null = indeterminado
    [ObservableProperty] private string? mensagemDeErro;
    [ObservableProperty] private string resolucaoDaCamera = "Calculada a cada captura (depende da altura da câmera)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EhCamera), nameof(EhScanner), nameof(TextoInativo), nameof(TextoVoltar), nameof(TemAparelho), nameof(PodeRefazer), nameof(TextoRefazendo))]
    [NotifyCanExecuteChangedFor(nameof(RefazerCommand))]
    private DispositivoDeDigitalizacao? dispositivoSelecionado;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeRefazer))]
    [NotifyCanExecuteChangedFor(nameof(RefazerCommand))]
    private PaginaDigitalizada? selecionada;

    /// "Refazendo a página N" (revisões I1/I2): o painel do aparelho (prévia ao vivo / Digitalizar) está aberto para
    /// SUBSTITUIR esta página — a próxima captura troca ela na mesma posição; Esc/Voltar desiste com a original intacta.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Refazendo), nameof(TextoRefazendo), nameof(PodeRefazer))]
    [NotifyCanExecuteChangedFor(nameof(RefazerCommand))]
    private PaginaDigitalizada? paginaRefazendo;

    /// Aviso de um Refazer pelo scanner (0 folhas lidas; folhas a mais ignoradas) — aparece na revisão da página.
    [ObservableProperty] private string? avisoDoRefazer;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(TextoRefazendo))] private OrigemDoScanner origem = OrigemDoScanner.Vidro;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ModoPretoEBrancoDica))] private ModoDeCor modo = ModoDeCor.TonsDeCinza;
    [ObservableProperty] private int dpi = 200;
    [ObservableProperty] private PapelEscolhido papel = PapelEscolhido.Automatico;
    [ObservableProperty] private bool ocr = true;

    public bool SemDispositivos => Dispositivos.Count == 0;
    public bool EhCamera => DispositivoSelecionado?.Tipo == TipoDeFonte.Camera;
    public bool EhScanner => DispositivoSelecionado?.Tipo == TipoDeFonte.Scanner;
    public bool TemAparelho => DispositivoSelecionado is not null;
    public bool PodeTentarDeNovo => Estado == EstadoDoDigitalizar.Erro;
    public bool PodeConcluir => Paginas.Count > 0 && !Ocupado;

    /// "Refazer captura": há página escolhida, o aparelho escolhido está ABERTO (revisão M1) e nada em curso.
    public bool PodeRefazer => Selecionada is not null && !Ocupado && PaginaRefazendo is null
        && FonteAberta is ICameraDeDocumentos or IScannerDeDocumentos && FonteAberta?.Dispositivo.Id == DispositivoSelecionado?.Id;

    public bool Refazendo => PaginaRefazendo is not null;

    /// A faixa do modo "Refazendo": o que fazer, em pt-BR. Alimentador: lê UMA folha, só a frente (revisão I1 — o verso
    /// nunca é trocado pela frente de outra folha).
    public string? TextoRefazendo => PaginaRefazendo is not { } p ? null
        : EhCamera ? $"Refazendo a página {p.Numero} — posicione a folha e clique em Capturar (Espaço). Esc volta sem trocar."
        : Origem == OrigemDoScanner.Vidro ? $"Refazendo a página {p.Numero} — coloque esta folha no vidro e clique em Digitalizar. Esc volta sem trocar."
        : $"Refazendo a página {p.Numero} — coloque no alimentador só esta folha, com o lado desta página virado como a frente das outras, e clique em Digitalizar (só esse lado é lido). Esc volta sem trocar.";
    public string? ModoPretoEBrancoDica => Modo == ModoDeCor.PretoEBranco ? DicaPretoEBranco : null;
    public string TextoVoltar => EhScanner ? "Digitalizar mais" : "Próxima página (Espaço)";
    public string TextoInativo => EhScanner ? "O scanner foi desconectado." : "A câmera está desligada.";

    public string TextoConcluir => Paginas.Count switch
    {
        0 => "Concluir",
        1 => "Concluir (1 página)",
        var n => $"Concluir ({n} páginas)",
    };

    public string TextoDaFaixa => Paginas.Count == 0
        ? "As páginas capturadas aparecem aqui."
        : Selecionada is { } s ? $"Página {s.Numero} de {Paginas.Count}" : $"{Paginas.Count} páginas";

    partial void OnEstadoChanged(EstadoDoDigitalizar value)
    {
        OnPropertyChanged(nameof(PodeTentarDeNovo));
        // O modo "Refazendo" só vive no painel do aparelho (e na captura em curso): erro, revisão de página, aparelho
        // desligado = desistiu, a original fica.
        if (value is not (EstadoDoDigitalizar.Camera or EstadoDoDigitalizar.Scanner or EstadoDoDigitalizar.Ocupado)) PaginaRefazendo = null;
        if (value != EstadoDoDigitalizar.Pagina) AvisoDoRefazer = null;
    }

    partial void OnSelecionadaChanged(PaginaDigitalizada? value)
    {
        OnPropertyChanged(nameof(TextoDaFaixa));
        AvisoDoRefazer = null;
        if (!_selecionandoInterno && value is not null && !Ocupado) Estado = EstadoDoDigitalizar.Pagina;
    }

    partial void OnDispositivoSelecionadoChanged(DispositivoDeDigitalizacao? value)
    {
        if (_trocandoDispositivo || value is null) return;
        TrocaEmAndamento = TrocarParaAsync(value);
    }

    partial void OnOrigemChanged(OrigemDoScanner value)
    {
        if (_carregando) return;
        AtualizarModosEResolucoes();
    }

    partial void OnModoChanged(ModoDeCor oldValue, ModoDeCor newValue)
    {
        if (_carregando) return;
        // Resolução padrão: 200 (cinza/colorido), 300 (P&B) — só troca se o usuário não escolheu outra.
        if (Dpi == DpiPadrao(oldValue) && Resolucoes.Contains(DpiPadrao(newValue))) Dpi = DpiPadrao(newValue);
        else if (Dpi == DpiPadrao(oldValue) && Resolucoes.Count == 0) Dpi = DpiPadrao(newValue);
    }

    private void Paginas_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        for (int i = 0; i < Paginas.Count; i++) Paginas[i].Numero = i + 1;
        if (PaginaRefazendo is { } r && !Paginas.Contains(r)) PaginaRefazendo = null; // a página a refazer saiu da lista
        OnPropertyChanged(nameof(TextoRefazendo));
        OnPropertyChanged(nameof(TextoConcluir));
        OnPropertyChanged(nameof(PodeConcluir));
        OnPropertyChanged(nameof(TextoDaFaixa));
    }

    // ---------------------------------------------------------------- aparelhos

    /// Lista os aparelhos, escolhe o último usado (senão a 1ª câmera) e o abre. Chamado quando o diálogo aparece.
    [RelayCommand]
    public Task IniciarAsync() => ListarEAbrirAsync();

    [RelayCommand]
    public Task ProcurarDeNovoAsync() => ListarEAbrirAsync();

    private async Task ListarEAbrirAsync()
    {
        var cts = IniciarOperacao("Procurando câmeras e scanners…");
        IReadOnlyList<DispositivoDeDigitalizacao> lista;
        try
        {
            lista = await _catalogo.ListarAsync(cts.Token);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = Dispositivos.Count == 0 ? EstadoDoDigitalizar.SemDispositivo : EstadoDoDigitalizar.Inativo;
            return;
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            _registrarFalha(ex);
            lista = [];
        }
        TerminarOperacao(cts);

        var atual = DispositivoSelecionado?.Id;
        Dispositivos.Clear();
        foreach (var d in lista.Where(d => d.Tipo == TipoDeFonte.Camera)) Dispositivos.Add(d);
        foreach (var d in lista.Where(d => d.Tipo == TipoDeFonte.Scanner)) Dispositivos.Add(d);
        OnPropertyChanged(nameof(SemDispositivos));

        if (Dispositivos.Count == 0)
        {
            await LiberarFonteAsync();
            DefinirDispositivo(null);
            Estado = EstadoDoDigitalizar.SemDispositivo;
            return;
        }

        var escolhido = Dispositivos.FirstOrDefault(d => d.Id == atual)
            ?? Dispositivos.FirstOrDefault(d => d.Id == _dispositivoSalvo)
            ?? Dispositivos.FirstOrDefault(d => d.Tipo == TipoDeFonte.Camera)
            ?? Dispositivos[0];
        if (FonteAberta is not null && FonteAberta.Dispositivo.Id == escolhido.Id)
        {
            DefinirDispositivo(escolhido);
            Estado = EstadoDeRepouso();
            return;
        }
        DefinirDispositivo(escolhido);
        await AbrirAsync(escolhido);
    }

    /// Troca de aparelho: libera o atual (câmera apagada) e abre o novo.
    public Task SelecionarDispositivoAsync(DispositivoDeDigitalizacao dispositivo)
    {
        DefinirDispositivo(dispositivo);
        TrocaEmAndamento = TrocarParaAsync(dispositivo);
        return TrocaEmAndamento;
    }

    private async Task TrocarParaAsync(DispositivoDeDigitalizacao d)
    {
        _op?.Cancel();
        if (FonteAberta?.Dispositivo.Id == d.Id) return;
        await AbrirAsync(d);
    }

    private void DefinirDispositivo(DispositivoDeDigitalizacao? d)
    {
        _trocandoDispositivo = true;
        try { DispositivoSelecionado = d; }
        finally { _trocandoDispositivo = false; }
    }

    private async Task AbrirAsync(DispositivoDeDigitalizacao d)
    {
        await LiberarFonteAsync();
        MensagemDeErro = null;
        var cts = IniciarOperacao(d.Tipo == TipoDeFonte.Camera ? "Ligando a câmera…" : "Conectando ao scanner…");
        IFonteDeDigitalizacao? fonte = null;
        try
        {
            fonte = await _catalogo.AbrirAsync(d, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            FonteAberta = fonte;
            if (fonte is ICameraDeDocumentos cam)
            {
                cam.Falhou += Camera_Falhou;
                _capacidades = null;
                Origens.Clear();
                AtualizarModosEResolucoes();
                await cam.IniciarPreviaAsync(Pintor.Receptor, null, cts.Token);
            }
            else if (fonte is IScannerDeDocumentos scanner)
            {
                AplicarCapacidades(scanner.Capacidades);
            }
            TerminarOperacao(cts);
            Estado = EstadoDeRepouso();
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            // Revisão final (Minor 3): uma abertura antiga, cancelada pela troca de aparelho, chega aqui DEPOIS de a nova
            // ter começado — só mexe no estado se ainda for a operação corrente.
            bool corrente = ReferenceEquals(_op, cts);
            TerminarOperacao(cts);
            if (fonte is not null) await LiberarFonteAsync(fonte); // null = "a atual", que pode já ser a do aparelho novo
            if (corrente) Estado = EstadoDoDigitalizar.Inativo;
        }
        catch (Exception ex)
        {
            bool corrente = ReferenceEquals(_op, cts);
            TerminarOperacao(cts);
            if (fonte is not null) await LiberarFonteAsync(fonte);
            if (corrente) MostrarErro(ex, d.Tipo);
            else _registrarFalha(ex);
        }
    }

    private void Camera_Falhou(object? sender, DigitalizacaoException ex) =>
        _naUi(() => TrocaEmAndamento = TratarFalhaDaCameraAsync(sender as ICameraDeDocumentos, ex));

    private async Task TratarFalhaDaCameraAsync(ICameraDeDocumentos? camera, DigitalizacaoException ex)
    {
        if (camera is null || !ReferenceEquals(FonteAberta, camera)) return; // falha de uma câmera já trocada/liberada
        _op?.Cancel();
        await LiberarFonteAsync();
        MostrarErro(ex, TipoDeFonte.Camera);
    }

    /// Libera a fonte atual (ou a indicada, se ainda não virou a atual). Nunca lança.
    private async Task LiberarFonteAsync(IFonteDeDigitalizacao? alvo = null)
    {
        var f = alvo ?? FonteAberta;
        if (f is null) return;
        if (ReferenceEquals(f, FonteAberta)) FonteAberta = null;
        if (f is ICameraDeDocumentos cam)
        {
            cam.Falhou -= Camera_Falhou;
            try { await cam.PararPreviaAsync(); }
            catch (Exception ex) { _registrarFalha(ex); }
        }
        try { await f.DisposeAsync(); }
        catch (Exception ex) { _registrarFalha(ex); }
    }

    /// Erro, abertura cancelada ou janela restaurada: reabre o aparelho (ou só volta à tela, se ele não caiu).
    [RelayCommand]
    public async Task TentarDeNovoAsync()
    {
        MensagemDeErro = null;
        if (DispositivoSelecionado is null) { await ListarEAbrirAsync(); return; }
        if (FonteAberta is null || FonteAberta.Dispositivo.Id != DispositivoSelecionado.Id) { await AbrirAsync(DispositivoSelecionado); return; }
        Estado = Selecionada is not null ? EstadoDoDigitalizar.Pagina : EstadoDeRepouso();
    }

    /// Janela minimizada/escondida: apaga a câmera (o LED não fica aceso com o diálogo fora da vista).
    public async Task SuspenderAsync()
    {
        if (FonteAberta is not ICameraDeDocumentos || _suspensa) return;
        _suspensa = true;
        // Revisão final I6: só cancela operações da FONTE (abrir, foto). O processamento das páginas já capturadas
        // (Concluir = montagem + OCR, aplicar recorte) continua com a janela minimizada — a câmera apaga do mesmo jeito.
        bool processando = _op is not null && _opDeProcessamento;
        _estadoAntesDeSuspender = Estado == EstadoDoDigitalizar.Ocupado ? EstadoDoDigitalizar.Camera : Estado;
        if (!processando) _op?.Cancel();
        await LiberarFonteAsync();
        if (!processando) Estado = EstadoDoDigitalizar.Inativo;
    }

    public async Task RetomarAsync()
    {
        if (!_suspensa) return;
        _suspensa = false;
        if (DispositivoSelecionado is null) return;
        await AbrirAsync(DispositivoSelecionado);
        if (Estado == EstadoDoDigitalizar.Camera && _estadoAntesDeSuspender == EstadoDoDigitalizar.Pagina && Selecionada is not null)
            Estado = EstadoDoDigitalizar.Pagina;
    }

    private EstadoDoDigitalizar EstadoDeRepouso() => FonteAberta switch
    {
        ICameraDeDocumentos => EstadoDoDigitalizar.Camera,
        IScannerDeDocumentos => EstadoDoDigitalizar.Scanner,
        _ when Dispositivos.Count == 0 => EstadoDoDigitalizar.SemDispositivo,
        _ => EstadoDoDigitalizar.Inativo,
    };

    // ---------------------------------------------------------------- opções

    private void CarregarOpcoes(OpcoesDigitalizacaoManual o)
    {
        _carregando = true;
        try
        {
            _dispositivoSalvo = o.DispositivoId;
            Modo = Enum.TryParse<ModoDeCor>(o.Modo, out var m) && Enum.IsDefined(m) ? m : ModoDeCor.TonsDeCinza;
            Dpi = ResolucoesPadrao.Contains(o.Dpi) ? o.Dpi : DpiPadrao(Modo);
            Papel = Enum.TryParse<PapelEscolhido>(o.Papel, out var p) && Enum.IsDefined(p) ? p : PapelEscolhido.Automatico;
            Ocr = o.Ocr;
            _origemSalva = Enum.TryParse<OrigemDoScanner>(o.Origem, out var org) && Enum.IsDefined(org) ? org : null;
        }
        finally { _carregando = false; }
    }

    private void SalvarOpcoes()
    {
        try
        {
            _config.DigitalizacaoManual = new OpcoesDigitalizacaoManual(
                DispositivoSelecionado?.Id ?? _dispositivoSalvo,
                (EhScanner ? Origem : _origemSalva ?? Origem).ToString(),
                Modo.ToString(),
                Dpi,
                Papel == PapelEscolhido.Automatico ? null : Papel.ToString(),
                Ocr);
        }
        catch (Exception ex) { _registrarFalha(ex); } // sem disco para a config: o diálogo fecha mesmo assim
    }

    private static int DpiPadrao(ModoDeCor m) => m == ModoDeCor.PretoEBranco ? 300 : 200;

    private static string Rotulo(OrigemDoScanner o) => o switch
    {
        OrigemDoScanner.Vidro => "Vidro",
        OrigemDoScanner.Alimentador => "Alimentador",
        _ => "Frente e verso",
    };

    private void AplicarCapacidades(CapacidadesDoScanner caps)
    {
        _capacidades = caps;
        _carregando = true;
        try
        {
            Origens.Clear();
            foreach (var o in caps.Origens.Select(c => c.Origem).Distinct().Order()) Origens.Add(new(o, Rotulo(o)));
            if (Origens.Count > 0)
            {
                var preferida = _origemSalva is { } s && Origens.Any(x => x.Valor == s) ? s : Origens[0].Valor;
                Origem = preferida;
            }
        }
        finally { _carregando = false; }
        AtualizarModosEResolucoes();
    }

    private void AtualizarModosEResolucoes()
    {
        var origemCaps = EhScanner ? _capacidades?.Da(Origem) : null;
        var modos = origemCaps is { Modos.Count: > 0 } ? TodosOsModos.Where(t => origemCaps.Modos.Contains(t.Valor)).ToList() : TodosOsModos.ToList();
        if (!modos.Select(x => x.Valor).SequenceEqual(OpcoesDeModo.Select(x => x.Valor)))
        {
            OpcoesDeModo.Clear();
            foreach (var x in modos) OpcoesDeModo.Add(x);
        }
        if (!OpcoesDeModo.Any(x => x.Valor == Modo))
        {
            var padrao = origemCaps?.ModoPadrao is { } mp && OpcoesDeModo.Any(x => x.Valor == mp) ? mp : OpcoesDeModo.FirstOrDefault(x => x.Valor == ModoDeCor.TonsDeCinza)?.Valor ?? OpcoesDeModo[0].Valor;
            Modo = padrao;
        }

        var resolucoes = EhScanner ? (origemCaps is { Resolucoes.Count: > 0 } ? origemCaps.Resolucoes : ResolucoesPadrao) : [];
        if (!resolucoes.SequenceEqual(Resolucoes))
        {
            Resolucoes.Clear();
            foreach (var r in resolucoes) Resolucoes.Add(r);
        }
        if (Resolucoes.Count > 0 && !Resolucoes.Contains(Dpi))
        {
            int alvo = Resolucoes.Contains(DpiPadrao(Modo)) ? DpiPadrao(Modo) : Dpi;
            Dpi = Resolucoes.OrderBy(r => Math.Abs(r - alvo)).First();
        }
    }

    private PapelDaFolha? PapelPreferido => Papel switch
    {
        PapelEscolhido.A4 => PapelDaFolha.A4,
        PapelEscolhido.Carta => PapelDaFolha.Carta,
        PapelEscolhido.Oficio => PapelDaFolha.Oficio,
        _ => null,
    };

    // ---------------------------------------------------------------- captura

    /// Na prévia: captura (no modo "Refazendo", a foto SUBSTITUI a página).
    [RelayCommand]
    public Task CapturarAsync() => CapturarDaCameraAsync(PaginaRefazendo);

    /// "Refazer captura" (achado do aparelho real; revisões I1/I2): abre o painel do aparelho no modo "Refazendo a
    /// página N" — a prévia ao vivo da câmera (para reposicionar a folha VENDO) ou o "Digitalizar" do scanner (para pôr
    /// a folha). A próxima captura, com o aparelho e as opções ATUAIS, troca a página NA MESMA POSIÇÃO (a seleção fica
    /// na nova); Esc/Voltar desiste e volta para onde estava, com a original intacta.
    [RelayCommand(CanExecute = nameof(PodeRefazer))]
    public void Refazer()
    {
        if (!PodeRefazer || Selecionada is not { } alvo) return;
        _estadoAntesDeRefazer = Estado;
        PaginaRefazendo = alvo;
        Estado = EstadoDeRepouso();
    }

    /// Desiste do "Refazendo": volta para a prévia (se começou nela) ou para a revisão da página, que fica como estava.
    [RelayCommand]
    public void VoltarDoRefazer()
    {
        if (Ocupado || PaginaRefazendo is null) return;
        PaginaRefazendo = null;
        Estado = _estadoAntesDeRefazer is EstadoDoDigitalizar.Camera or EstadoDoDigitalizar.Scanner || Selecionada is null
            ? EstadoDeRepouso()
            : EstadoDoDigitalizar.Pagina;
    }

    /// Esc: no modo "Refazendo" desiste dele (true = tratado; a janela NÃO fecha). Fora dele, o Esc de sempre (Cancelar).
    public bool TeclaEsc()
    {
        if (!Refazendo || Ocupado) return false;
        VoltarDoRefazer();
        return true;
    }

    /// Depois de cancelar uma captura: o painel do aparelho (no modo "Refazendo", ele continua — a original fica). Aparelho
    /// já liberado (janela minimizada no meio) = o estado de repouso de sempre (Inativo).
    private EstadoDoDigitalizar EstadoAposCancelar() => EstadoDeRepouso();

    private async Task CapturarDaCameraAsync(PaginaDigitalizada? substituir)
    {
        if (Ocupado || FonteAberta is not ICameraDeDocumentos cam) return;
        var modo = Modo;
        var papel = PapelPreferido;
        var cts = IniciarOperacao("Capturando a foto…");
        PaginaCapturada foto;
        try
        {
            foto = await cam.CapturarFotoAsync(new ProgressoImediato<ProgressoDaCaptura>(p => _naUi(() =>
                TextoDoProgresso = p.Etapa == EtapaDaCaptura.TrocandoModo ? "Capturando na resolução máxima…" : "Capturando a foto…")), cts.Token);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = EstadoAposCancelar();
            return;
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            if (ReferenceEquals(FonteAberta, cam)) await LiberarFonteAsync();
            MostrarErro(ex, TipoDoAparelho(cam));
            return;
        }

        try
        {
            TextoDoProgresso = "Tratando a imagem…";
            var pagina = await Task.Run(() => CriarPaginaDaCamera(foto, modo, papel), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            TerminarOperacao(cts);
            if (substituir is not null) Substituir(substituir, pagina);
            else Adicionar([pagina]);
            PaginaRefazendo = null;
            ResolucaoDaCamera = $"≈{pagina.Dpi:0} dpi na última captura";
            Estado = EstadoDoDigitalizar.Pagina;
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = EstadoAposCancelar();
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            MostrarErroDeProcessamento(ex, "Não foi possível tratar a foto. Tente capturar de novo.");
        }
    }

    private PaginaDigitalizada CriarPaginaDaCamera(PaginaCapturada foto, ModoDeCor modo, PapelDaFolha? papel)
    {
        var guardada = _proc.Compactar(foto);
        var folha = _proc.Processar(guardada, new OpcoesDaFolha(modo, 0, null, papel));
        var pagina = new PaginaDigitalizada(guardada, modo, papel, ImagensDaDigitalizacao.DaCaptura(guardada));
        pagina.Aplicar(folha, ImagensDaDigitalizacao.DaFolha(folha), null);
        return pagina;
    }

    /// Scanner pronto: digitaliza (no modo "Refazendo", a folha lida SUBSTITUI a página).
    [RelayCommand]
    public Task DigitalizarAsync() => DigitalizarDoScannerAsync(PaginaRefazendo);

    private async Task DigitalizarDoScannerAsync(PaginaDigitalizada? substituir)
    {
        if (Ocupado || FonteAberta is not IScannerDeDocumentos scanner) return;
        // Refazendo pelo alimentador (revisões I1/M10): UMA folha, só a frente — "frente e verso" devolveria [frente,
        // verso] e a frente trocaria o verso; e o driver não pode puxar as outras folhas que ainda estiverem lá.
        var origem = substituir is not null && Origem == OrigemDoScanner.AlimentadorFrenteEVerso ? OrigemDoScanner.Alimentador : Origem;
        var opcoes = new OpcoesDeCaptura(origem, Modo, Dpi, MaximoDePaginas: substituir is not null && origem != OrigemDoScanner.Vidro ? 1 : 0);
        var cts = IniciarOperacao(substituir is not null ? $"Digitalizando a página {substituir.Numero} de novo…"
            : Origem == OrigemDoScanner.Vidro ? "Digitalizando…" : "Digitalizando as folhas do alimentador…");
        IReadOnlyList<PaginaCapturada> capturas;
        try
        {
            capturas = await scanner.CapturarAsync(opcoes, new ProgressoImediato<ProgressoDaCaptura>(p => _naUi(() =>
                TextoDoProgresso = p.Paginas > 0 ? $"Digitalizando… ({p.Paginas} {(p.Paginas == 1 ? "folha lida" : "folhas lidas")})" : TextoDoProgresso)),
                cts.Token);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = EstadoAposCancelar();
            return;
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            if (ReferenceEquals(FonteAberta, scanner)) await LiberarFonteAsync();
            MostrarErro(ex, TipoDeFonte.Scanner);
            return;
        }

        try
        {
            TextoDoProgresso = "Preparando as páginas…";
            var modo = opcoes.Modo;
            // Refazendo: só a 1ª folha (driver que ignora o limite de 1 página ainda pode devolver várias — avisado).
            var usadas = substituir is null ? capturas : capturas.Take(1).ToList();
            var paginas = await Task.Run(() => usadas.Select(c =>
            {
                var p = new PaginaDigitalizada(c, modo, null, null);
                p.AplicarDoScanner(ImagensDaDigitalizacao.DaCaptura(c));
                return p;
            }).ToList(), cts.Token);
            TerminarOperacao(cts);
            if (substituir is null)
            {
                Adicionar(paginas);
                Estado = paginas.Count > 0 ? EstadoDoDigitalizar.Pagina : EstadoAposCancelar();
                return;
            }
            PaginaRefazendo = null;
            if (paginas.Count == 0)
            {
                // Revisão M2: alimentador vazio sem exceção — volta à página, que fica, e diz por quê.
                Estado = Selecionada is not null ? EstadoDoDigitalizar.Pagina : EstadoDeRepouso();
                AvisoDoRefazer = "Nenhuma folha lida — a página original foi mantida.";
                return;
            }
            int numero = substituir.Numero;
            Substituir(substituir, paginas[0]);
            Estado = EstadoDoDigitalizar.Pagina;
            if (capturas.Count > 1)
                AvisoDoRefazer = $"O alimentador leu {capturas.Count} folhas: só a primeira substituiu a página {numero}; as outras foram ignoradas.";
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = EstadoAposCancelar();
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            MostrarErroDeProcessamento(ex, "Não foi possível ler as páginas digitalizadas. Tente de novo.");
        }
    }

    /// Espaço: na prévia captura; na revisão de uma página da câmera, volta à prévia (próxima folha).
    public Task TeclaEspacoAsync()
    {
        if (Estado == EstadoDoDigitalizar.Camera) return CapturarAsync();
        if (Estado == EstadoDoDigitalizar.Pagina && FonteAberta is ICameraDeDocumentos) VoltarAoAparelho();
        return Task.CompletedTask;
    }

    [RelayCommand]
    public void VoltarAoAparelho()
    {
        if (Ocupado) return;
        Estado = EstadoDeRepouso();
    }

    [RelayCommand]
    public void CancelarOperacao() => _op?.Cancel();

    // ---------------------------------------------------------------- recorte

    [RelayCommand]
    public Task AplicarRecorteAsync() =>
        Selecionada is { EhDaCamera: true } p ? ReprocessarAsync(p, p.CantosEmEdicao) : Task.CompletedTask;

    [RelayCommand]
    public Task UsarImagemInteiraAsync()
    {
        if (Selecionada is not { EhDaCamera: true } p) return Task.CompletedTask;
        double w = p.LarguraOrigem, h = p.AlturaOrigem;
        return ReprocessarAsync(p, [new(0, 0), new(w, 0), new(w, h), new(0, h)]);
    }

    private async Task ReprocessarAsync(PaginaDigitalizada p, IReadOnlyList<PontoDaFolha> cantos)
    {
        if (Ocupado || cantos.Count != 4) return;
        var cts = IniciarOperacao("Aplicando o recorte…", processamento: true);
        try
        {
            var opcoes = new OpcoesDaFolha(p.Modo, 0, cantos, p.Papel);
            var (folha, imagem) = await Task.Run(() =>
            {
                var f = _proc.Processar(p.Captura, opcoes);
                return (f, ImagensDaDigitalizacao.DaFolha(f));
            }, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            TerminarOperacao(cts);
            p.Aplicar(folha, imagem, cantos);
            Estado = EstadoDoDigitalizar.Pagina;
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = EstadoDoDigitalizar.Pagina;
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            MostrarErroDeProcessamento(ex, "Não foi possível aplicar o recorte. Confira se os 4 cantos formam a folha.");
        }
    }

    // ---------------------------------------------------------------- lista de páginas

    private void Adicionar(IReadOnlyList<PaginaDigitalizada> novas)
    {
        foreach (var p in novas) Paginas.Add(p);
        if (novas.Count > 0)
        {
            _selecionandoInterno = true;
            try { Selecionada = novas[^1]; }
            finally { _selecionandoInterno = false; }
        }
    }

    /// Troca `alvo` por `nova` na mesma posição e deixa a nova selecionada (a numeração segue a posição).
    private void Substituir(PaginaDigitalizada alvo, PaginaDigitalizada nova)
    {
        int i = Paginas.IndexOf(alvo);
        if (i < 0) { Adicionar([nova]); return; }
        _selecionandoInterno = true;
        try
        {
            Paginas[i] = nova;
            Selecionada = nova;
        }
        finally { _selecionandoInterno = false; }
    }

    public void MostrarPagina(PaginaDigitalizada pagina)
    {
        if (Ocupado || !Paginas.Contains(pagina)) return;
        _selecionandoInterno = true;
        try { Selecionada = pagina; }
        finally { _selecionandoInterno = false; }
        Estado = EstadoDoDigitalizar.Pagina;
    }

    [RelayCommand]
    public void Girar(PaginaDigitalizada? pagina)
    {
        if (Ocupado || (pagina ?? Selecionada) is not { } p) return;
        p.Girar90();
    }

    [RelayCommand]
    public void Apagar(PaginaDigitalizada? pagina)
    {
        if (Ocupado || (pagina ?? Selecionada) is not { } p) return;
        int i = Paginas.IndexOf(p);
        if (i < 0) return;
        bool eraSelecionada = ReferenceEquals(Selecionada, p);
        Paginas.RemoveAt(i);
        if (!eraSelecionada) return;
        _selecionandoInterno = true;
        try { Selecionada = Paginas.Count == 0 ? null : Paginas[Math.Min(i, Paginas.Count - 1)]; }
        finally { _selecionandoInterno = false; }
        if (Selecionada is null && Estado == EstadoDoDigitalizar.Pagina) Estado = EstadoDeRepouso();
    }

    [RelayCommand]
    public void MoverParaEsquerda(PaginaDigitalizada? pagina) => Mover(pagina ?? Selecionada, -1);

    [RelayCommand]
    public void MoverParaDireita(PaginaDigitalizada? pagina) => Mover(pagina ?? Selecionada, +1);

    public void Mover(PaginaDigitalizada? pagina, int delta)
    {
        if (Ocupado || pagina is null) return;
        int de = Paginas.IndexOf(pagina);
        if (de < 0) return;
        MoverPara(de, de + delta);
    }

    /// Arrastar na faixa: da posição `de` para `para` (0-based; fora da faixa = nada).
    public void MoverPara(int de, int para)
    {
        if (Ocupado || de < 0 || de >= Paginas.Count || para < 0 || para >= Paginas.Count || de == para) return;
        Paginas.Move(de, para);
    }

    // ---------------------------------------------------------------- concluir / fechar

    [RelayCommand]
    private Task Concluir() => ConcluirAsync();

    public async Task<ResultadoDigitalizacao?> ConcluirAsync()
    {
        if (Ocupado || Paginas.Count == 0) return null;
        var lista = Paginas.Select(p => p.ParaMontar()).ToList();
        int n = lista.Count;
        bool comOcr = Ocr;
        bool ocrAplicado = false, ocrFalhou = false;
        // Revisão M6: com OCR, cada página passa antes pela orientação (até 4 leituras) — o texto diz o que está demorando.
        string TextoDaMontagem(int entregues) => !comOcr ? $"Montando o PDF — página {Math.Max(1, entregues)} de {n}"
            : entregues < n ? $"Ajustando a posição da página {entregues + 1} de {n}…"
            : "Montando o PDF…";
        var cts = IniciarOperacao(TextoDaMontagem(0), processamento: true);
        Progresso = 0;
        try
        {
            var progressoMontagem = new ProgressoImediato<int>(i => _naUi(() =>
            {
                TextoDoProgresso = TextoDaMontagem(i);
                Progresso = (double)i / n;
            }));
            // Com OCR a montagem também endireita as páginas deitadas/de ponta-cabeça (o OCR não lê texto de lado).
            var montagem = await Task.Run(() => _montar(lista, comOcr, progressoMontagem, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            byte[] pdf = montagem.Pdf;
            if (comOcr)
            {
                TextoDoProgresso = "Reconhecendo o texto (OCR)…";
                Progresso = null;
                var progressoOcr = new ProgressoImediato<OcrProgress>(p => _naUi(() =>
                {
                    TextoDoProgresso = $"Reconhecendo o texto (OCR) — página {p.PaginaAtual} de {p.TotalPaginas}";
                    Progresso = p.TotalPaginas > 0 ? (double)(p.PaginaAtual - 1) / p.TotalPaginas : null;
                }));
                var r = await _ocr(pdf, progressoOcr, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                pdf = r.Pdf;
                // Revisão final I5: o OCR real conta as páginas que falham em vez de lançar — "aplicado" = ganhou camada.
                ocrAplicado = r.PaginasReconhecidas > 0;
                if (r.PaginasReconhecidas == 0 && r.Falhas > 0)
                {
                    ocrFalhou = true;
                    _registrarFalha(new InvalidOperationException($"OCR: {r.Falhas} página(s) falharam, nenhuma reconhecida."));
                }
            }
            TerminarOperacao(cts);
            var resultado = new ResultadoDigitalizacao(pdf, NomeSugerido(_agora()), n, ocrAplicado, ocrFalhou);
            Resultado = resultado;
            _concluido = true;
            Concluido?.Invoke(this, resultado);
            return resultado;
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            TerminarOperacao(cts);
            Estado = Selecionada is not null ? EstadoDoDigitalizar.Pagina : EstadoDeRepouso();
            return null;
        }
        catch (Exception ex)
        {
            TerminarOperacao(cts);
            MostrarErroDeProcessamento(ex, "Não foi possível montar o PDF. As páginas continuam aqui — tente concluir de novo.");
            return null;
        }
    }

    public static string NomeSugerido(DateTime quando) => $"Digitalização {quando:yyyy-MM-dd} {quando:HH}h{quando:mm}";

    /// Cancelar/fechar: com páginas ainda não entregues pergunta "Descartar N páginas digitalizadas?".
    public bool PodeFechar()
    {
        if (_concluido || Paginas.Count == 0) return true;
        int n = Paginas.Count;
        return _confirmar(n == 1 ? "Descartar 1 página digitalizada?" : $"Descartar {n} páginas digitalizadas?");
    }

    /// Janela fechando: cancela o que estiver em curso, libera a câmera/scanner e grava as opções.
    public async Task EncerrarAsync()
    {
        _op?.Cancel();
        SalvarOpcoes();
        await LiberarFonteAsync();
    }

    // ---------------------------------------------------------------- operação / erros

    /// `processamento`: a operação trabalha só sobre as páginas já capturadas (não usa a câmera/o scanner) — minimizar
    /// não a cancela (revisão final I6).
    private CancellationTokenSource IniciarOperacao(string texto, bool processamento = false)
    {
        var cts = new CancellationTokenSource();
        _op = cts;
        _opDeProcessamento = processamento;
        TextoDoProgresso = texto;
        Progresso = null;
        Ocupado = true;
        PodeCancelarOperacao = true;
        Estado = EstadoDoDigitalizar.Ocupado;
        return cts;
    }

    private void TerminarOperacao(CancellationTokenSource cts)
    {
        if (!ReferenceEquals(_op, cts)) return;
        _op = null;
        Ocupado = false;
        PodeCancelarOperacao = false;
        Progresso = null;
        cts.Dispose();
    }

    private static TipoDeFonte TipoDoAparelho(IFonteDeDigitalizacao f) => f.Dispositivo.Tipo;

    private void MostrarErro(Exception ex, TipoDeFonte tipo)
    {
        if (ex is DigitalizacaoException d) MensagemDeErro = d.Message;
        else
        {
            _registrarFalha(ex);
            MensagemDeErro = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.Desconhecida, tipo).Message;
        }
        Estado = EstadoDoDigitalizar.Erro;
    }

    private void MostrarErroDeProcessamento(Exception ex, string generica)
    {
        if (ex is DigitalizacaoException or PdfEditingException) MensagemDeErro = ex.Message;
        else
        {
            _registrarFalha(ex);
            MensagemDeErro = generica;
        }
        Estado = EstadoDoDigitalizar.Erro;
    }

    // ---------------------------------------------------------------- padrões de produção

    /// Falhas da orientação e da montagem vão ao registro da VM (revisão M8), como todo o resto do diálogo.
    private ResultadoDaMontagem MontarPadrao(IReadOnlyList<PaginaParaMontar> paginas, bool orientar, IProgress<int>? progresso,
        CancellationToken ct)
    {
        using var orientador = orientar ? new OrientadorPorOcr() : null;
        return new MontadorDePdfDigitalizado(PdfEditorFactory.Create(), _registrarFalha).Montar(paginas, progresso, ct, orientador);
    }

    private static async Task<ResultadoDoOcrEmPdf> OcrPadraoAsync(byte[] pdf, IProgress<OcrProgress>? progresso, CancellationToken ct)
    {
        using var servico = new ServicoDeOcr(PdfEditorFactory.Create());
        return await servico.AplicarOcrAsync(pdf, progresso, ct);
    }

    /// `Progress<T>` posta no contexto capturado (assíncrono); aqui o relato vai direto para `naUi`.
    private sealed class ProgressoImediato<T>(Action<T> relatar) : IProgress<T>
    {
        public void Report(T value) => relatar(value);
    }
}
