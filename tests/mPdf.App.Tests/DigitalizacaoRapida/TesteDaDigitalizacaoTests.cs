using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;
using OpenCvSharp;

namespace mPdf.App.Tests.DigitalizacaoRapida;

/// T7: "Testar agora" com prévia para o ajuste fino — VM puro com fakes (PRIVACIDADE: nenhuma câmera real). A prévia lê
/// os valores AINDA NÃO SALVOS do formulário da aba, reprocessa a última captura quando Cor/Papel/Girar mudam, nunca
/// grava na pasta sem "Salvar este teste" e sempre libera a câmera (fechar, erro) e a reserva do motor.
public sealed class TesteDaDigitalizacaoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-teste-dig-{Guid.NewGuid():N}");
    private readonly CatalogoFake _catalogo = new();
    private readonly ProcessamentoFake _proc = new();
    private readonly List<(PaginaParaMontar Pagina, IOrientadorDePagina? Orientador)> _preparos = [];
    private readonly List<Exception> _falhas = [];
    private ReservaFake? _reserva = new();
    private int _reservas;
    private int _giroDoOrientador;
    private int _orientadoresCriados;
    private readonly List<OrientadorFake> _orientadores = [];
    private Exception? _falhaNoPreparo;
    /// Cada preparo espera o SEU sinal (na ordem) — para provar que um reprocessamento velho não sobrescreve o novo.
    private bool _segurarPreparos;
    private readonly List<TaskCompletionSource> _preparosSeguros = [];

    public TesteDaDigitalizacaoTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class ReservaFake : IReservaDoAparelho
    {
        public List<(IReadOnlyList<PaginaParaMontar> Paginas, ConfigRapida Cfg, TipoDeFonte Tipo)> Salvos { get; } = [];
        public int Liberacoes;
        public ResultadoDoSalvamento Resultado { get; set; } = new(@"C:\Digitalizações\Digitalização 2026-12-05 10h00.pdf", null);
        public TaskCompletionSource? SeguraSalvar { get; set; }
        public Exception? Falha { get; set; }
        public async Task<ResultadoDoSalvamento> SalvarAsync(IReadOnlyList<PaginaParaMontar> paginas, ConfigRapida cfg, TipoDeFonte tipo)
        {
            Salvos.Add((paginas, cfg, tipo));
            if (SeguraSalvar is { } s) await s.Task;
            if (Falha is { } f) throw f;
            return Resultado;
        }
        public void Dispose() => Liberacoes++;
    }

    /// Abertura que registra um callback de cancelamento QUE LANÇA (como um AsTask(ct) do WinRT pode fazer) e só volta
    /// quando o teste soltar, ignorando o cancelamento.
    private sealed class CatalogoComCallbackQueLanca : ICatalogoDeFontes
    {
        public TaskCompletionSource Solta { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DispositivoDeDigitalizacao>>([CatalogoFake.Cam()]);
        public async Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao d, CancellationToken ct = default)
        {
            ct.Register(() => throw new InvalidOperationException("callback do cancelamento"));
            await Solta.Task;
            ct.ThrowIfCancellationRequested();
            return new CameraRoteirizada(d);
        }
    }

    private sealed class OrientadorFake(Func<int> giro) : IOrientadorDePagina, IDisposable
    {
        public bool Liberado;
        public int RotacaoParaEndireitar(PaginaCodificada pagina, CancellationToken ct) => giro();
        public void Dispose() => Liberado = true;
    }

    private OrientadorFake? _ultimoOrientador;

    private static readonly byte[] Png = MiniPng();

    private static byte[] MiniPng(int altura = 6)
    {
        using var m = new Mat(altura, 4, MatType.CV_8UC1, Scalar.All(200));
        return m.ImEncode(".png");
    }

    /// PNG de tamanho diferente para cada compressão (revisão M5: o tamanho mostrado tem de vir da página RECODIFICADA).
    private static byte[] PngDa(CompressaoDaPagina c) => c == QualidadeDaImagem.Padrao.Compressao ? Png : MiniPng(40 + 40 * (int)c);

    /// Quando não nulo, o preparo falso devolve esta página (para o dpi nativo/final).
    private PaginaCodificada? _saidaDoPreparo;

    private (TesteDaDigitalizacaoViewModel Vm, ConfiguracoesDigitalizacaoViewModel Form) Criar(Action<ConfiguracoesDigitalizacaoViewModel>? ajustar = null,
        Func<Task>? fechamentoAnterior = null, TimeSpan? prazoDoFechamentoAnterior = null, ICatalogoDeFontes? catalogo = null)
    {
        var cfg = new AppConfig(_dir);
        var form = new ConfiguracoesDigitalizacaoViewModel(cfg, new ServicosDaConfigDigitalizacao { Catalogo = new CatalogoFake() });
        form.Carregamento.GetAwaiter().GetResult();
        ajustar?.Invoke(form);
        var vm = new TesteDaDigitalizacaoViewModel(form, catalogo ?? _catalogo, new PintorDePrevia(_ => { }), () => { _reservas++; return _reserva; }, _proc,
            preparar: (p, o, ct) =>
            {
                lock (_preparos) _preparos.Add((p, o));
                if (_segurarPreparos)
                {
                    var sinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_preparosSeguros) _preparosSeguros.Add(sinal);
                    sinal.Task.Wait(); // ignora o cancelamento, como um passo do OpenCV/Tesseract já em curso
                }
                if (_falhaNoPreparo is { } f) throw f;
                o?.RotacaoParaEndireitar(new PaginaCodificada(Png, FormatoDaImagem.Png, 4, 6, 200, "teste"), ct);
                if (_saidaDoPreparo is { } fixa) return fixa;
                return new PaginaCodificada(PngDa(p.Opcoes.Compressao), FormatoDaImagem.Png, 4, 6, 100, "teste");
            },
            criarOrientador: () =>
            {
                _orientadoresCriados++;
                var o = _ultimoOrientador = new OrientadorFake(() => _giroDoOrientador);
                lock (_orientadores) _orientadores.Add(o);
                return o;
            },
            naUi: a => a(),
            registrarFalha: e => { lock (_falhas) _falhas.Add(e); },
            fechamentoAnterior: fechamentoAnterior,
            prazoDoFechamentoAnterior: prazoDoFechamentoAnterior);
        return (vm, form);
    }

    private static async Task Esperar(Func<bool> condicao, string oQue)
    {
        for (int i = 0; i < 400 && !condicao(); i++) await Task.Delay(10);
        Assert.True(condicao(), "não aconteceu: " + oQue);
    }

    // ---------------------------------------------------------------- câmera

    [Fact]
    public async Task Camera_PreviaAoVivo_ComContornoDaFolha_ECapturaMostraOResultado_SemGravar()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => { f.Ocr = false; f.Giro = GiroDaPagina.Direita; f.Modo = ModoDeCor.Colorido; });
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
        var cam = _catalogo.UltimaCamera;
        Assert.True(cam.PreviaLigada);
        Assert.False(vm.Ocupado);

        // Quadro da prévia -> contorno da folha (detecção fora da thread do quadro).
        cam.Receptor!(new byte[40 * 30 * 4], 40, 30);
        await Esperar(() => vm.CantosAoVivo is not null, "contorno ao vivo");
        Assert.Equal(ProcessamentoFake.CantosDetectados, vm.CantosAoVivo);
        Assert.Equal((40.0, 30.0), (vm.LarguraDoQuadro, vm.AlturaDoQuadro));
        Assert.Equal("Folha encontrada.", vm.TextoDaFolhaAoVivo);

        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Equal(1, cam.Fotos);
        Assert.True(cam.PreviaLigada, "a prévia continua ligada para o próximo teste");
        Assert.NotNull(vm.Resultado);
        Assert.NotNull(vm.Resultado!.Imagem);
        var (p, o) = Assert.Single(_preparos);
        Assert.Equal(90, p.Opcoes.Rotacao);           // o giro fixo do formulário (não salvo)
        Assert.False(p.OrientacaoAutomatica);
        Assert.Equal(ModoDeCor.Colorido, p.Opcoes.Modo);
        Assert.Null(o);                               // giro fixo: o orientador nem entra
        Assert.Equal(true, vm.BordaDaCaptura);
        Assert.Contains("folha encontrada", vm.TextoDoResultado);
        Assert.Contains("girada 90° à direita", vm.TextoDoResultado);
        Assert.Contains("≈ 100 dpi", vm.TextoDoResultado);
        Assert.True(vm.PodeSalvar);
        Assert.Empty(_reserva!.Salvos);               // nada vai para a pasta sem pedido
        Assert.Equal(new OpcoesDigitalizacaoRapida(), new AppConfig(_dir).DigitalizacaoRapida); // a config não foi salva

        await vm.EncerrarAsync();
        Assert.True(cam.Liberada);
        Assert.Equal(1, cam.PreviasParadas);
        Assert.Equal(1, _reserva.Liberacoes);
    }

    [Fact]
    public async Task MudarCorPapelGiro_ReprocessaAUltimaCaptura_SemNovaFoto()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Single(_preparos);

        form.Giro = GiroDaPagina.MeiaVolta;
        await vm.Trabalho;
        form.Modo = ModoDeCor.PretoEBranco;
        await vm.Trabalho;
        form.Papel = PapelEscolhido.Oficio;
        await vm.Trabalho;

        Assert.Equal(1, _catalogo.UltimaCamera.Fotos);
        Assert.Equal(4, _preparos.Count);
        var ultimo = _preparos[^1].Pagina;
        Assert.Equal(180, ultimo.Opcoes.Rotacao);
        Assert.Equal(ModoDeCor.PretoEBranco, ultimo.Opcoes.Modo);
        Assert.Equal(PapelDaFolha.Oficio, ultimo.Opcoes.PapelPreferido);
        Assert.Same(_preparos[0].Pagina.Captura, ultimo.Captura);
        Assert.Contains("girada 180°", vm.TextoDoResultado);
        await vm.EncerrarAsync();
    }

    [Fact]
    public async Task OcrEAutomatico_PassaPeloOrientador_EDizOGiroPeloTexto()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _giroDoOrientador = 270;
        var (vm, form) = Criar(f => { f.Ocr = true; f.Giro = GiroDaPagina.Automatico; });
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        var (p, o) = Assert.Single(_preparos);
        Assert.True(p.OrientacaoAutomatica);
        Assert.NotNull(o);
        Assert.Equal(270, vm.Resultado!.GiroAutomatico);
        Assert.Contains("girada pelo texto: 90° à esquerda", vm.TextoDoResultado);

        // Revisão M4: um orientador NOVO por processamento (ele guarda o giro anterior, que muda a ordem das passadas —
        // a prévia tem de decidir como a bandeja e o "Salvar este teste", que criam um por montagem), descartado logo.
        Assert.True(_ultimoOrientador!.Liberado);
        form.Papel = PapelEscolhido.Oficio;
        await vm.Trabalho;
        Assert.Equal(2, _orientadoresCriados);
        Assert.All(_orientadores, o => Assert.True(o.Liberado));

        form.Ocr = false; // Automático sem OCR = não gira: sem orientador
        await vm.Trabalho;
        Assert.Null(_preparos[^1].Orientador);
        Assert.Equal(0, vm.Resultado!.GiroAutomatico);
        Assert.Equal(2, _orientadoresCriados);

        await vm.EncerrarAsync();
    }

    [Fact]
    public async Task FalhaAoTratar_AvisaNoRodape_ESegueComACamera()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _falhaNoPreparo = new InvalidOperationException("opencv");
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemFalhaAoTratar, vm.Mensagem);
        Assert.Null(vm.Resultado);
        Assert.False(vm.Ocupado);
        Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
        Assert.Single(_falhas);
        Assert.True(vm.MensagemEhErro);
        await vm.EncerrarAsync();
    }

    // Revisão M1: o reprocessamento falha depois de um resultado bom — o resultado VELHO (com outro giro) não pode
    // continuar na tela nem ser gravado pelo "Salvar este teste" com os valores novos.
    [Fact]
    public async Task ReprocessamentoFalha_TiraOResultadoVelho_ESalvarFicaDesabilitado()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => { f.Ocr = false; f.Giro = GiroDaPagina.Direita; });
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.True(vm.PodeSalvar);
        _falhaNoPreparo = new InvalidOperationException("opencv");
        form.Giro = GiroDaPagina.MeiaVolta;
        await vm.Trabalho;
        Assert.Null(vm.Resultado);
        Assert.Null(vm.TextoDoResultado);
        Assert.False(vm.PodeSalvar);
        Assert.False(vm.SalvarTesteCommand.CanExecute(null));
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemFalhaAoTratar, vm.Mensagem);

        _falhaNoPreparo = null; // a próxima troca volta a mostrar
        form.Giro = GiroDaPagina.Esquerda;
        await vm.Trabalho;
        Assert.NotNull(vm.Resultado);
        Assert.Null(vm.Mensagem);
        await vm.EncerrarAsync();
    }

    // Revisão M11: só o ÚLTIMO reprocessamento aparece — um velho que termina depois de um novo ter sido pedido não
    // solta o "ocupado" nem troca o resultado (remover a checagem de geração deixa este teste vermelho).
    [Fact]
    public async Task ReprocessamentoVelho_QueTerminaDepois_NaoSoltaOOcupadoNemTrocaOResultado()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => { f.Ocr = false; f.Giro = GiroDaPagina.NaoGirar; });
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        var daCaptura = vm.Resultado;
        _segurarPreparos = true;
        form.Giro = GiroDaPagina.MeiaVolta;   // 1º reprocessamento: preso no preparo
        await Esperar(() => { lock (_preparosSeguros) return _preparosSeguros.Count == 1; }, "1º preparo começar");
        form.Giro = GiroDaPagina.Esquerda;    // 2º: cancela o 1º e espera ele terminar
        var ultimo = vm.Trabalho;
        Assert.True(vm.Ocupado);
        lock (_preparosSeguros) _preparosSeguros[0].SetResult(); // o velho termina
        await Esperar(() => { lock (_preparosSeguros) return _preparosSeguros.Count == 2; }, "2º preparo começar");
        Assert.True(vm.Ocupado, "o reprocessamento velho soltou o ocupado com o novo em curso");
        Assert.Same(daCaptura, vm.Resultado);
        lock (_preparosSeguros) _preparosSeguros[1].SetResult();
        await ultimo;
        Assert.False(vm.Ocupado);
        Assert.NotSame(daCaptura, vm.Resultado);
        Assert.Equal(270, _preparos[^1].Pagina.Opcoes.Rotacao);
        Assert.Contains("girada 90° à esquerda", vm.TextoDoResultado);
        await vm.EncerrarAsync();
    }

    // Revisão M2: os seletores não são desabilitados durante a foto (o foco do teclado não cai). Uma troca no meio da
    // foto não roda em paralelo: ela é aplicada quando a foto chega.
    [Fact]
    public async Task TrocaDuranteAFoto_EsperaAFoto_EOResultadoSaiComOValorNovo()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => { f.Ocr = false; f.Giro = GiroDaPagina.NaoGirar; });
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null); // já há uma captura: uma troca, fora da foto, a reprocessaria
        var cam = _catalogo.UltimaCamera;
        cam.SeguraFoto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturando = vm.CapturarCommand.ExecuteAsync(null);
        Assert.True(vm.Ocupado);
        form.Giro = GiroDaPagina.MeiaVolta;
        await Task.Delay(50);
        Assert.Single(_preparos);                    // nada em paralelo com a foto
        Assert.True(vm.Ocupado);
        cam.SeguraFoto.SetResult();
        await capturando;
        Assert.False(vm.Ocupado);
        Assert.Equal(2, _preparos.Count);
        Assert.Equal(180, _preparos[^1].Pagina.Opcoes.Rotacao);
        Assert.NotSame(_preparos[0].Pagina.Captura, _preparos[^1].Pagina.Captura); // a foto NOVA, com o valor novo
        await vm.EncerrarAsync();
    }

    // Revisão M10: o detector da prévia não copia nem detecta quadros enquanto a foto/o tratamento estão em curso.
    [Fact]
    public async Task DetectorDaPrevia_PausaDuranteAFoto_EVoltaDepois()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        var cam = _catalogo.UltimaCamera;
        cam.SeguraFoto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturando = vm.CapturarCommand.ExecuteAsync(null);
        cam.Receptor!(new byte[40 * 30 * 4], 40, 30);
        await Task.Delay(150);
        Assert.Equal(0, _proc.Deteccoes);
        cam.SeguraFoto.SetResult();
        await capturando;
        Assert.Equal(1, _proc.Deteccoes); // a da própria captura
        cam.Receptor!(new byte[40 * 30 * 4], 40, 30);
        await Esperar(() => _proc.Deteccoes == 2, "detecção ao vivo depois da foto");
        await vm.EncerrarAsync();
    }

    // ---------------------------------------------------------------- salvar

    [Fact]
    public async Task SalvarEsteTeste_GravaPelaReserva_ComOsValoresAtuais()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        form.Giro = GiroDaPagina.Esquerda;
        await vm.Trabalho;
        await vm.SalvarTesteCommand.ExecuteAsync(null);
        var (paginas, cfg, tipo) = Assert.Single(_reserva!.Salvos);
        Assert.Equal(270, Assert.Single(paginas).Opcoes.Rotacao);
        Assert.Equal(GiroDaPagina.Esquerda, cfg.Giro);
        Assert.Equal(TipoDeFonte.Camera, tipo);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemSalvoEm(_reserva.Resultado.Caminho!), vm.Mensagem);
        Assert.Contains(_reserva.Resultado.Caminho!, vm.Mensagem);
        Assert.False(vm.MensagemEhErro);
        await vm.EncerrarAsync();
    }

    // Revisão I3: a gravação falhou (a página foi para a recuperação) — o rodapé diz isso, não "salvo".
    [Fact]
    public async Task SalvarEsteTeste_GravacaoFalha_RodapeMostraAFalha()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        const string erro = "Sem permissão para gravar na pasta. A página capturada foi guardada como imagem em \"C:\\Rec\".";
        _reserva!.Resultado = new ResultadoDoSalvamento(null, erro);
        var (vm, _) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        await vm.SalvarTesteCommand.ExecuteAsync(null);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemFalhaAoSalvar + " " + erro, vm.Mensagem);
        Assert.True(vm.MensagemEhErro);
        Assert.False(vm.Ocupado);

        _reserva.Falha = new IOException("disco");  // exceção inesperada: registra e avisa
        await vm.SalvarTesteCommand.ExecuteAsync(null);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemFalhaAoSalvar, vm.Mensagem);
        Assert.True(vm.MensagemEhErro);
        Assert.Contains(_falhas, f => f is IOException);
        await vm.EncerrarAsync();
    }

    // ---------------------------------------------------------------- aparelho ocupado / ausente / falhas

    [Fact]
    public async Task MotorOcupado_MostraEmAndamento_SemAbrirACamera_ETentarDeNovoAbre()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var reserva = _reserva;
        _reserva = null; // bandeja no meio de uma digitalização/lote
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemEmAndamento, vm.MensagemDeErro);
        Assert.Empty(_catalogo.Abertas);

        _reserva = reserva;
        await vm.TentarDeNovoCommand.ExecuteAsync(null);
        Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
        await vm.EncerrarAsync();
        Assert.True(_catalogo.UltimaCamera.Liberada);
    }

    [Fact]
    public async Task CameraOcupadaPorOutroPrograma_MensagemPtBr_ReservaLiberadaAoFechar()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var ocupada = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.Ocupado, TipoDeFonte.Camera);
        _catalogo.FalhaAoAbrir = ocupada;
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.Equal(ocupada.Message, vm.MensagemDeErro);
        await vm.EncerrarAsync();
        Assert.Equal(1, _reserva!.Liberacoes);
    }

    [Fact]
    public async Task SemAparelho_EAparelhoEscolhidoAusente_MensagensDaBandeja()
    {
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemSemAparelho, vm.MensagemDeErro);
        await vm.EncerrarAsync();

        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _reserva = new ReservaFake();
        var (vm2, _) = Criar(f => f.DispositivoId = "scan-que-sumiu");
        await vm2.IniciarAsync();
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemAparelhoEscolhidoAusente, vm2.MensagemDeErro);
        await vm2.EncerrarAsync();
    }

    [Fact]
    public async Task FalhaNaFoto_LiberaACamera_EMostraOErro()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        var cam = _catalogo.UltimaCamera;
        cam.FalhaNaFoto = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera);
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.True(cam.Liberada, "erro do aparelho: a câmera não pode ficar ligada");
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.Equal(cam.FalhaNaFoto.Message, vm.MensagemDeErro);
        await vm.EncerrarAsync();
        Assert.Equal(1, cam.Liberacoes);
    }

    [Fact]
    public async Task CameraFalhaNoMeioDaPrevia_LiberaEMostraOErro()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        var cam = _catalogo.UltimaCamera;
        var desconectada = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera);
        cam.Falhar(desconectada);
        await vm.Trabalho;
        Assert.True(cam.Liberada);
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.Equal(desconectada.Message, vm.MensagemDeErro);
        await vm.EncerrarAsync();
    }

    // Revisão M5: um cancelamento que NÃO veio do fechamento (biblioteca, "câmera fechada") é falha: erro + Tentar de
    // novo — não pode deixar a prévia presa em "Ligando a câmera…".
    [Fact]
    public async Task CancelamentoQueNaoVeioDoFechar_AoLigar_MostraErroComTentarDeNovo()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { FalhaAoIniciarPrevia = new OperationCanceledException() };
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.False(string.IsNullOrWhiteSpace(vm.MensagemDeErro));
        Assert.True(vm.TentarDeNovoCommand.CanExecute(null));
        Assert.True(_catalogo.UltimaCamera.Liberada);
        await vm.EncerrarAsync();
    }

    [Fact]
    public async Task CancelamentoQueNaoVeioDoFechar_NaFoto_MostraErro_ELiberaACamera()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar();
        await vm.IniciarAsync();
        var cam = _catalogo.UltimaCamera;
        cam.FalhaNaFoto = new OperationCanceledException();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.True(cam.Liberada);
        Assert.False(vm.Ocupado);
        await vm.EncerrarAsync();
    }

    // Revisão I1: a reserva só volta DEPOIS de a abertura presa terminar (senão a bandeja abre a câmera ainda presa e
    // recebe "câmera em uso" em vez de "em andamento").
    [Fact]
    public async Task FecharEnquantoACameraAbre_SeguraAReservaAteAAberturaTerminar_ENaoDeixaACameraLigada()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var seg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _catalogo.SeguraAberturaDe["cam-1"] = seg; // ignora o cancelamento
        var (vm, _) = Criar();
        var abrindo = vm.IniciarAsync();
        var fechando = vm.EncerrarAsync();
        await Task.Delay(50);
        Assert.False(fechando.IsCompleted);
        Assert.Equal(0, _reserva!.Liberacoes);
        seg.SetResult();
        await fechando;
        await abrindo;
        Assert.All(_catalogo.Abertas.OfType<CameraRoteirizada>(), c => Assert.False(c.PreviaLigada));
        Assert.Equal(1, _reserva.Liberacoes);
        Assert.Same(fechando, vm.EncerrarAsync()); // idempotente: o mesmo encerramento
    }

    [Fact]
    public async Task FecharDuranteAFoto_SeguraAReservaAteAFotoTerminar()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        var cam = _catalogo.UltimaCamera;
        cam.SeguraFoto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturando = vm.CapturarCommand.ExecuteAsync(null);
        var fechando = vm.EncerrarAsync();
        await Task.Delay(50);
        Assert.False(fechando.IsCompleted);
        Assert.Equal(0, _reserva!.Liberacoes);
        cam.SeguraFoto.SetResult();
        await fechando;
        await capturando;
        Assert.True(cam.Liberada);
        Assert.Equal(1, _reserva.Liberacoes);
        Assert.Empty(_preparos);  // a foto que chegou depois de fechar não é tratada
        Assert.Empty(_falhas);
    }

    [Fact]
    public async Task FecharDuranteOScan_SeguraAReservaAteOScannerVoltar()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var (vm, _) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        var sc = _catalogo.UltimoScanner;
        sc.Travar = true; // WIA que ignora o cancelamento
        var digitalizando = vm.CapturarCommand.ExecuteAsync(null);
        var fechando = vm.EncerrarAsync();
        await Task.Delay(50);
        Assert.False(fechando.IsCompleted);
        Assert.Equal(0, _reserva!.Liberacoes);
        sc.Destravar();
        await fechando;
        await digitalizando;
        Assert.True(sc.Liberada);
        Assert.Equal(1, _reserva.Liberacoes);
    }

    [Fact]
    public async Task FecharDuranteOSalvar_SeguraAReservaAteGravar()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, _) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        _reserva!.SeguraSalvar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var salvando = vm.SalvarTesteCommand.ExecuteAsync(null);
        var fechando = vm.EncerrarAsync();
        await Task.Delay(50);
        Assert.False(fechando.IsCompleted);
        Assert.Equal(0, _reserva.Liberacoes); // liberar no meio da gravação deixaria a bandeja entrar
        _reserva.SeguraSalvar.SetResult();
        await fechando;
        await salvando;
        Assert.Single(_reserva.Salvos);
        Assert.Equal(1, _reserva.Liberacoes);
    }

    // Revisão I4: o encerramento é à prova de exceção — um callback de cancelamento que lança é registrado, e a
    // reserva volta mesmo assim (senão a bandeja ficava em "em andamento" até reiniciar o mPDF).
    [Fact]
    public async Task Encerrar_CallbackDoCancelamentoLanca_RegistraEDevolveAReserva()
    {
        var catalogo = new CatalogoComCallbackQueLanca();
        var (vm, _) = Criar(catalogo: catalogo);
        var abrindo = vm.IniciarAsync();
        var fechando = vm.EncerrarAsync();
        await Task.Delay(50);
        Assert.False(fechando.IsCompleted, "o Cancel() que lançou pulou a espera da abertura em curso");
        Assert.Equal(0, _reserva!.Liberacoes);
        catalogo.Solta.SetResult();
        await fechando; // não lança
        await abrindo;
        Assert.Equal(1, _reserva.Liberacoes);
        Assert.Contains(_falhas, f => f is AggregateException a && a.InnerExceptions.Any(i => i.Message == "callback do cancelamento"));
    }

    // ---------------------------------------------------------------- reabrir logo depois de fechar (revisão I2)

    [Fact]
    public async Task PreviaAnteriorAindaFechando_EsperaAntesDeReservar_SemDizerEmAndamento()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var anterior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (vm, _) = Criar(fechamentoAnterior: () => anterior.Task);
        var abrindo = vm.IniciarAsync();
        Assert.False(abrindo.IsCompleted);
        Assert.Equal(EstadoDoTeste.Ligando, vm.Estado);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemFechandoACamera, vm.TextoDoProgresso);
        Assert.Equal(0, _reservas);
        anterior.SetResult();
        await abrindo;
        Assert.Equal(1, _reservas);
        Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
        await vm.EncerrarAsync();
    }

    [Fact]
    public async Task PreviaAnteriorNaoFechaNoPrazo_MensagemPtBr_ETentarDeNovoAbre()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var anterior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (vm, _) = Criar(fechamentoAnterior: () => anterior.Task, prazoDoFechamentoAnterior: TimeSpan.FromMilliseconds(50));
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Erro, vm.Estado);
        Assert.Equal(TesteDaDigitalizacaoViewModel.MensagemAindaFechando, vm.MensagemDeErro);
        Assert.Equal(0, _reservas);
        Assert.Empty(_catalogo.Abertas);

        anterior.SetResult();
        await vm.TentarDeNovoCommand.ExecuteAsync(null);
        Assert.Equal(EstadoDoTeste.Camera, vm.Estado);
        await vm.EncerrarAsync();
        Assert.Equal(1, _reserva!.Liberacoes);
    }

    [Fact]
    public async Task FecharEnquantoEsperaAPreviaAnterior_NaoReservaNada()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var anterior = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (vm, _) = Criar(fechamentoAnterior: () => anterior.Task);
        var abrindo = vm.IniciarAsync();
        await vm.EncerrarAsync();
        await abrindo;
        Assert.Equal(0, _reservas);
        Assert.Equal(0, _reserva!.Liberacoes);
        Assert.Empty(_falhas);
    }

    // v2.21.0: as 4 opções de qualidade reprocessam a última captura (sem nova foto) e a janela mostra o tamanho
    // estimado da página codificada — a ferramenta de ajuste fino.
    [Fact]
    public async Task MudarQualidade_ReprocessaSemNovaFoto_EMostraOTamanhoEstimado()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var (vm, form) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Single(_preparos);
        Assert.Equal(QualidadeDaImagem.TextoDoTamanho(Png.Length) + " por página (PNG)", vm.TextoDoTamanho);

        form.ResolucaoFinal = 300;
        await vm.Trabalho;
        form.Realce = RealceDaFolha.Forte;
        await vm.Trabalho;
        form.Nitidez = NitidezDaFolha.Forte;
        await vm.Trabalho;
        form.Compressao = CompressaoDaPagina.Economica;
        await vm.Trabalho;

        Assert.Equal(1, _catalogo.UltimaCamera.Fotos);
        Assert.Equal(5, _preparos.Count);
        var o = _preparos[^1].Pagina.Opcoes;
        Assert.Equal((300, RealceDaFolha.Forte, NitidezDaFolha.Forte, CompressaoDaPagina.Economica), (o.Resolucao, o.Realce, o.Nitidez, o.Compressao));
        Assert.Equal(PngDa(CompressaoDaPagina.Economica).Length, vm.Resultado!.TamanhoBytes);
        Assert.NotEqual(Png.Length, vm.Resultado.TamanhoBytes);
        Assert.Contains("KB por página", vm.TextoDoTamanho);
        await vm.EncerrarAsync();
    }

    /// Revisão I2: ampliada para 300 dpi, a página de uma câmera de 74 dpi mostra os dois e continua avisando do OCR.
    [Fact]
    public async Task ResolucaoFinal_MostraODpiDaCameraEOFinal_EOAvisoDeOcrSegueOdaCamera()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _saidaDoPreparo = new PaginaCodificada(Png, FormatoDaImagem.Png, 4, 6, 300, "teste", DpiNativo: 74);
        var (vm, _) = Criar(f => { f.Ocr = true; f.Giro = GiroDaPagina.Direita; });
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Contains("≈ 74 dpi da câmera → 300 dpi", vm.TextoDoResultado);
        Assert.Contains("resolução baixa — o OCR pode falhar", vm.TextoDoResultado);
        _saidaDoPreparo = new PaginaCodificada(Png, FormatoDaImagem.Png, 4, 6, 300, "teste", DpiNativo: 300);
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Contains("≈ 300 dpi", vm.TextoDoResultado);
        Assert.DoesNotContain("câmera →", vm.TextoDoResultado);
        Assert.DoesNotContain("resolução baixa", vm.TextoDoResultado);
        await vm.EncerrarAsync();
    }

    /// Revisão M6: com o scanner só a Compressão vale — mexer em resolução final, realce ou nitidez não reprocessa (nem
    /// roda de novo a orientação por OCR) para um resultado idêntico.
    [Fact]
    public async Task Scanner_SoACompressaoReprocessa()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var (vm, form) = Criar(f => f.Ocr = false);
        await vm.IniciarAsync();
        await vm.CapturarCommand.ExecuteAsync(null);
        Assert.Single(_preparos);
        form.ResolucaoFinal = 300;
        form.Realce = RealceDaFolha.Forte;
        form.Nitidez = NitidezDaFolha.Forte;
        await vm.Trabalho;
        Assert.Single(_preparos);
        form.Compressao = CompressaoDaPagina.SemPerdas;
        await vm.Trabalho;
        Assert.Equal(2, _preparos.Count);
        Assert.Equal(PngDa(CompressaoDaPagina.SemPerdas).Length, vm.Resultado!.TamanhoBytes);
        await vm.EncerrarAsync();
    }

    // ---------------------------------------------------------------- scanner

    [Fact]
    public async Task Scanner_DigitalizaUmaFolha_ComAsOpcoesDoFormulario_EMostraOResultado()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var (vm, _) = Criar(f => { f.Ocr = false; f.Origem = OrigemDoScanner.Alimentador; f.Modo = ModoDeCor.PretoEBranco; f.Giro = GiroDaPagina.NaoGirar; });
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoTeste.Scanner, vm.Estado);
        Assert.Equal("Digitalizar teste", vm.TextoCapturar);
        await vm.CapturarCommand.ExecuteAsync(null);
        var sc = _catalogo.UltimoScanner;
        var pedido = Assert.Single(sc.Pedidos);
        Assert.Equal((OrigemDoScanner.Alimentador, ModoDeCor.PretoEBranco, 300, 1), (pedido.Origem, pedido.Modo, pedido.Dpi, pedido.MaximoDePaginas));
        Assert.NotNull(vm.Resultado);
        Assert.Null(vm.BordaDaCaptura);
        Assert.Equal(TipoDeFonte.Scanner, Assert.Single(_preparos).Pagina.Captura.Fonte);
        Assert.Empty(_reserva!.Salvos);
        await vm.EncerrarAsync();
        Assert.True(sc.Liberada);
    }

    // ---------------------------------------------------------------- detector da prévia (puro)

    [Fact]
    public void Detector_UmQuadroPorIntervalo_NuncaDoisAoMesmoTempo_ENadaDepoisDeParar()
    {
        var agora = TimeSpan.Zero;
        var pendentes = new List<Action>();
        var entregues = new List<DeteccaoDaFolha>();
        int detectados = 0;
        var det = new DetectorDeFolhaNaPrevia(a => a(), c => { detectados++; return new DeteccaoDaFolha([], false, c.LarguraPx, c.AlturaPx); },
            () => agora, TimeSpan.FromMilliseconds(400), emSegundoPlano: a => { pendentes.Add(a); return Task.CompletedTask; });
        det.Detectou += entregues.Add;
        var q = new byte[8 * 6 * 4];

        det.Receber(q, 8, 6);
        det.Receber(q, 8, 6);                       // em curso: ignorado
        agora = TimeSpan.FromMilliseconds(500);
        det.Receber(q, 8, 6);                       // ainda em curso (não terminou): ignorado
        Assert.Single(pendentes);
        pendentes[0]();
        Assert.Single(entregues);
        Assert.Equal(1, detectados);

        agora = TimeSpan.FromMilliseconds(600);
        det.Receber(q, 8, 6);                       // só 100 ms depois da última: ignorado
        agora = TimeSpan.FromMilliseconds(950);
        det.Receber(q, 8, 6);
        Assert.Equal(2, pendentes.Count);
        det.Parar();
        pendentes[1]();
        Assert.Single(entregues);                   // parado: não entrega
        det.Receber(q, 8, 6);
        Assert.Equal(2, pendentes.Count);
        det.Receber(q.AsSpan(0, 10), 8, 6);         // quadro curto: ignorado sem lançar
    }

    // Revisão M10: pausado, o quadro nem é copiado (8 MB por quadro em 1080p) — e não conta como "o último detectado".
    [Fact]
    public void Detector_Pausado_IgnoraOsQuadros_EDespausadoVoltaNaHora()
    {
        var pendentes = new List<Action>();
        var det = new DetectorDeFolhaNaPrevia(a => a(), c => new DeteccaoDaFolha([], false, c.LarguraPx, c.AlturaPx),
            () => TimeSpan.Zero, TimeSpan.FromMilliseconds(400), emSegundoPlano: a => { pendentes.Add(a); return Task.CompletedTask; });
        det.Pausado = true;
        det.Receber(new byte[8 * 6 * 4], 8, 6);
        Assert.Empty(pendentes);
        Assert.Equal(0, det.Deteccoes);
        det.Pausado = false;
        det.Receber(new byte[8 * 6 * 4], 8, 6);
        Assert.Single(pendentes);
    }

    [Fact]
    public void Detector_DeteccaoQueFalha_RegistraESegue()
    {
        var falhas = new List<Exception>();
        var pendentes = new List<Action>();
        int n = 0;
        var agora = TimeSpan.Zero;
        var det = new DetectorDeFolhaNaPrevia(a => a(), _ => ++n == 1 ? throw new InvalidOperationException("quadro ruim")
                : new DeteccaoDaFolha([], false, 8, 6), () => agora, TimeSpan.FromMilliseconds(400), falhas.Add,
            a => { pendentes.Add(a); return Task.CompletedTask; });
        var entregues = 0;
        det.Detectou += _ => entregues++;
        det.Receber(new byte[8 * 6 * 4], 8, 6);
        pendentes[0]();
        Assert.Single(falhas);
        agora = TimeSpan.FromSeconds(1);
        det.Receber(new byte[8 * 6 * 4], 8, 6);
        pendentes[1]();
        Assert.Equal(1, entregues);
    }
}
