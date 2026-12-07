using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests.Digitalizacao;

// Digitalizar (Tarefa 4): VM do diálogo com fakes — nenhuma câmera/scanner real, nenhum PDF real (a montagem e o OCR
// têm testes próprios na T3). `naUi` síncrono: o evento Falhou da câmera e o progresso chegam na hora.
public sealed class DigitalizarViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-dig-{Guid.NewGuid():N}");
    private readonly CatalogoFake _catalogo = new();
    private readonly ProcessamentoFake _proc = new();
    private readonly ConclusaoFake _conc = new();
    private readonly List<string> _confirmacoes = [];
    private readonly List<Exception> _registradas = [];
    private bool _responder = true;
    private AppConfig Config => new(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private DigitalizarViewModel Criar(IProcessamentoDaDigitalizacao? proc = null) => new(
        _catalogo, Config, new PintorDePrevia(a => a()),
        confirmar: m => { _confirmacoes.Add(m); return _responder; },
        processamento: proc ?? _proc,
        montar: _conc.Montar,
        ocr: _conc.Ocr,
        naUi: a => a(),
        agora: () => new DateTime(2026, 12, 4, 14, 32, 0),
        registrarFalha: _registradas.Add);

    private async Task<DigitalizarViewModel> ComCamera()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        return vm;
    }

    private async Task<DigitalizarViewModel> ComScanner(CapacidadesDoScanner? caps = null)
    {
        var d = CatalogoFake.Scan();
        _catalogo.Dispositivos.Add(d);
        if (caps is not null) _catalogo.Fabricas[d.Id] = () => new ScannerRoteirizado(d) { Capacidades = caps };
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        return vm;
    }

    private static CapacidadesDoScanner TresOrigens() => new([
        new(OrigemDoScanner.Vidro, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300, 600]),
        new(OrigemDoScanner.Alimentador, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
        new(OrigemDoScanner.AlimentadorFrenteEVerso, [ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
    ]);

    // ---------------- lista de aparelhos ----------------

    [Fact]
    public async Task Iniciar_CamerasAntesDosScanners_AbreACamera_ELigaAPrevia()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal(["cam-1", "scan-1"], vm.Dispositivos.Select(d => d.Id));
        Assert.Equal("cam-1", vm.DispositivoSelecionado!.Id);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.True(vm.EhCamera);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
        Assert.False(vm.SemDispositivos);
    }

    [Fact]
    public async Task Iniciar_SemAparelhos_EstadoVazio_EProcurarDeNovoEncontra()
    {
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoDigitalizar.SemDispositivo, vm.Estado);
        Assert.True(vm.SemDispositivos);
        Assert.Empty(_catalogo.Abertas);

        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        await vm.ProcurarDeNovoAsync();
        Assert.Equal(2, _catalogo.Listagens);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.False(vm.SemDispositivos);
    }

    [Fact]
    public async Task Iniciar_LembraOUltimoAparelhoUsado()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        Config.DigitalizacaoManual = new OpcoesDigitalizacaoManual(DispositivoId: "scan-1");
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal("scan-1", vm.DispositivoSelecionado!.Id);
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        Assert.Empty(_catalogo.Abertas.OfType<CameraRoteirizada>()); // a câmera nem foi aberta
    }

    [Fact]
    public async Task Abrir_FalhaTraduzida_ApareceInline_EFalhaCruaViraFraseGenerica()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.FalhaAoAbrir = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.Ocupado, TipoDeFonte.Camera);
        var vm = Criar();
        await vm.IniciarAsync();
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.Contains("outro programa", vm.MensagemDeErro);

        _catalogo.FalhaAoAbrir = new InvalidOperationException("HRESULT 0xDEADBEEF interno");
        await vm.TentarDeNovoAsync();
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.DoesNotContain("DEADBEEF", vm.MensagemDeErro);
        Assert.Contains("câmera", vm.MensagemDeErro);
        Assert.Single(_registradas); // o detalhe técnico vai para o registro

        _catalogo.FalhaAoAbrir = null;
        await vm.TentarDeNovoAsync();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
    }

    // ---------------- captura ----------------

    [Fact]
    public async Task Capturar_AdicionaAPaginaProcessada_EMostraOsCantosDetectados()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();

        var p = Assert.Single(vm.Paginas);
        Assert.Same(p, vm.Selecionada);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Equal(ProcessamentoFake.CantosDetectados, p.Cantos);
        Assert.Equal(ProcessamentoFake.CantosDetectados, p.CantosEmEdicao);
        Assert.Equal(40, p.LarguraOrigem);
        Assert.Equal(30, p.AlturaOrigem);
        Assert.False(p.RecorteAlterado);
        Assert.Equal(1, _proc.Compactacoes);
        Assert.Null(_proc.Processamentos[0].CantosManuais);
        Assert.Equal(ModoDeCor.TonsDeCinza, _proc.Processamentos[0].Modo);
        Assert.NotNull(p.Resultado);
        Assert.Equal(1, p.Numero);
        Assert.Equal("Concluir (1 página)", vm.TextoConcluir);
        Assert.True(vm.PodeConcluir);
        Assert.Equal("≈205 dpi na última captura", vm.ResolucaoDaCamera);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada); // a prévia continua ligada por trás da revisão

        vm.VoltarAoAparelho();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
    }

    [Fact]
    public async Task TeclaEspaco_CapturaNaCamera_EVoltaAoVivoNaRevisao()
    {
        var vm = await ComCamera();
        await vm.TeclaEspacoAsync();
        Assert.Single(vm.Paginas);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        await vm.TeclaEspacoAsync();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.Single(vm.Paginas);
        await vm.TeclaEspacoAsync();
        Assert.Equal(2, vm.Paginas.Count);
    }

    [Fact]
    public async Task Capturar_ComOProcessadorReal_FolhaSintetica_TemResultadoOriginalECantos()
    {
        using var foto = FolhaSintetica.Fotografar(FolhaSintetica.Pagina(1240, 1754), 1600, 1200).Foto;
        var captura = FolhaSintetica.ComoCaptura(foto);
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => captura };
        var vm = Criar(ProcessamentoPadrao.Instancia);
        await vm.IniciarAsync();
        await vm.CapturarAsync();

        var p = Assert.Single(vm.Paginas);
        Assert.Equal(FormatoDaImagem.Jpeg, p.Captura.Formato); // guardada compactada
        Assert.True(p.Captura.Imagem.Length < captura.Imagem.Length / 4);
        Assert.NotNull(p.Original);
        Assert.NotNull(p.Resultado);
        Assert.Null(p.AvisoBorda);
        Assert.Equal(4, p.Cantos.Count);
        // Folha A4 ocupando ~2/3 de um quadro de 1600 px: ~100 dpi — real o bastante para o aviso de OCR disparar.
        Assert.InRange(p.Dpi, 60, 149);
        Assert.Equal($"Resolução baixa (≈{p.Dpi:0} dpi) — o OCR pode falhar", p.AvisoResolucao);
        Assert.True(p.Resultado!.PixelHeight > p.Resultado.PixelWidth); // folha em retrato
    }

    [Fact]
    public async Task AjustarCantos_AplicarRecorte_Reprocessa_ComOsCantosManuais()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var p = vm.Selecionada!;
        IReadOnlyList<PontoDaFolha> novos = [new(1, 1), new(39, 2), new(38, 29), new(2, 28)];
        p.CantosEmEdicao = novos;
        Assert.True(p.RecorteAlterado);

        await vm.AplicarRecorteAsync();
        Assert.Equal(novos, _proc.Processamentos[^1].CantosManuais);
        Assert.Equal(novos, p.Cantos);
        Assert.False(p.RecorteAlterado);
        Assert.Equal(novos, p.ParaMontar().Opcoes.CantosManuais);
    }

    [Fact]
    public async Task UsarImagemInteira_UsaOsCantosDoQuadro()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.UsarImagemInteiraAsync();
        IReadOnlyList<PontoDaFolha> quadro = [new(0, 0), new(40, 0), new(40, 30), new(0, 30)];
        Assert.Equal(quadro, _proc.Processamentos[^1].CantosManuais);
        Assert.Equal(quadro, vm.Selecionada!.Cantos);
    }

    [Fact]
    public async Task AvisoDeBorda_E_AvisoDeResolucaoBaixa()
    {
        _proc.BordaEncontrada = false;
        _proc.Dpi = 74.4;
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var p = vm.Selecionada!;
        Assert.Equal("Borda da folha não encontrada — ajuste os cantos ou use a imagem inteira", p.AvisoBorda);
        Assert.Equal("Resolução baixa (≈74 dpi) — o OCR pode falhar", p.AvisoResolucao);

        p.CantosEmEdicao = [new(1, 1), new(39, 2), new(38, 29), new(2, 28)];
        await vm.AplicarRecorteAsync();
        Assert.Null(p.AvisoBorda); // cantos escolhidos pelo usuário: nada a avisar

        _proc.Dpi = 205;
        _proc.BordaEncontrada = true;
        await vm.TeclaEspacoAsync();
        await vm.CapturarAsync();
        Assert.Null(vm.Selecionada!.AvisoBorda);
        Assert.Null(vm.Selecionada.AvisoResolucao);
    }

    // ---------------- lista de páginas ----------------

    [Fact]
    public async Task Girar_90Graus_TrocaLarguraEAltura_EVaiParaAMontagem()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var p = vm.Selecionada!;
        int w = p.Resultado!.PixelWidth, h = p.Resultado.PixelHeight;
        vm.Girar(p);
        Assert.Equal(90, p.Rotacao);
        Assert.Equal((h, w), (p.Resultado!.PixelWidth, p.Resultado.PixelHeight));
        Assert.Equal(90, p.ParaMontar().Opcoes.Rotacao);
        vm.Girar(p); vm.Girar(p); vm.Girar(p);
        Assert.Equal(0, p.Rotacao);
    }

    [Fact]
    public async Task Apagar_TiraAPagina_SelecionaAVizinha_ERenumera()
    {
        var vm = await ComCamera();
        for (int i = 0; i < 3; i++) { await vm.CapturarAsync(); vm.VoltarAoAparelho(); }
        var (a, b, c) = (vm.Paginas[0], vm.Paginas[1], vm.Paginas[2]);
        vm.MostrarPagina(b);
        vm.Apagar(b);
        Assert.Equal([a, c], vm.Paginas);
        Assert.Same(c, vm.Selecionada);
        Assert.Equal([1, 2], vm.Paginas.Select(p => p.Numero));
        Assert.Equal("Concluir (2 páginas)", vm.TextoConcluir);

        vm.Apagar(c); vm.Apagar(a);
        Assert.Empty(vm.Paginas);
        Assert.Null(vm.Selecionada);
        Assert.False(vm.PodeConcluir);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado); // sem página para revisar, volta ao aparelho
    }

    [Fact]
    public async Task Reordenar_PorBotoes_EPorArrastar()
    {
        var vm = await ComCamera();
        for (int i = 0; i < 3; i++) { await vm.CapturarAsync(); vm.VoltarAoAparelho(); }
        var (a, b, c) = (vm.Paginas[0], vm.Paginas[1], vm.Paginas[2]);

        vm.Mover(a, +1);
        Assert.Equal([b, a, c], vm.Paginas);
        vm.Mover(b, -1); // já é a primeira: nada muda
        Assert.Equal([b, a, c], vm.Paginas);
        vm.MoverPara(2, 0);
        Assert.Equal([c, b, a], vm.Paginas);
        Assert.Equal([1, 2, 3], vm.Paginas.Select(p => p.Numero));
        Assert.Equal([c, b, a], vm.Paginas.Select(p => p)); // a montagem segue a ordem da lista

        await vm.ConcluirAsync();
        Assert.Equal([c.Captura, b.Captura, a.Captura], _conc.Montagens[0].Select(m => m.Captura));
    }

    // ---------------- scanner ----------------

    [Fact]
    public async Task Scanner_SoMostraAsOrigensQueOAparelhoOferece()
    {
        var vm = await ComScanner();
        Assert.Equal([OrigemDoScanner.Vidro], vm.Origens.Select(o => o.Valor));
        Assert.False(vm.EhCamera);

        var vm2 = Criar();
        _catalogo.Fabricas["scan-1"] = () => new ScannerRoteirizado(CatalogoFake.Scan()) { Capacidades = TresOrigens() };
        await vm2.IniciarAsync();
        Assert.Equal([OrigemDoScanner.Vidro, OrigemDoScanner.Alimentador, OrigemDoScanner.AlimentadorFrenteEVerso],
            vm2.Origens.Select(o => o.Valor));
        Assert.Equal(["Vidro", "Alimentador", "Frente e verso"], vm2.Origens.Select(o => o.Rotulo));
    }

    [Fact]
    public async Task Alimentador_EntregaTodasAsPaginasDeUmaVez_ComAsOpcoesEscolhidas()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Origem = OrigemDoScanner.Alimentador;
        vm.Modo = ModoDeCor.PretoEBranco;
        await vm.DigitalizarAsync();

        Assert.Equal(3, vm.Paginas.Count);
        var pedido = Assert.Single(_catalogo.UltimoScanner.Pedidos);
        Assert.Equal(OrigemDoScanner.Alimentador, pedido.Origem);
        Assert.Equal(ModoDeCor.PretoEBranco, pedido.Modo);
        Assert.Equal(300, pedido.Dpi); // P&B: padrão 300
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Same(vm.Paginas[^1], vm.Selecionada);
        Assert.All(vm.Paginas, p => Assert.Equal(TipoDeFonte.Scanner, p.Fonte));
        Assert.Empty(_proc.Processamentos); // página do scanner não passa pelo processador da câmera
        Assert.Equal(ModoDeCor.PretoEBranco, vm.Paginas[0].ParaMontar().Opcoes.Modo);
    }

    [Fact]
    public async Task Scanner_Resolucoes_DaOrigem_EPadraoPorModo()
    {
        var vm = await ComScanner(TresOrigens());
        Assert.Equal([150, 200, 300, 600], vm.Resolucoes);
        Assert.Equal(200, vm.Dpi);
        vm.Origem = OrigemDoScanner.Alimentador;
        Assert.Equal([150, 200, 300], vm.Resolucoes);
        vm.Modo = ModoDeCor.PretoEBranco;
        Assert.Equal(300, vm.Dpi);
        vm.Modo = ModoDeCor.TonsDeCinza;
        Assert.Equal(200, vm.Dpi);
        vm.Dpi = 150; // escolha do usuário fica
        vm.Modo = ModoDeCor.Colorido;
        Assert.Equal(150, vm.Dpi);
        vm.Origem = OrigemDoScanner.AlimentadorFrenteEVerso; // só cinza e P&B
        Assert.Equal([ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], vm.OpcoesDeModo.Select(o => o.Valor));
        Assert.Equal(ModoDeCor.TonsDeCinza, vm.Modo);
    }

    [Fact]
    public async Task Scanner_Falha_MensagemInline_ELiberaOScanner()
    {
        var vm = await ComScanner();
        _catalogo.UltimoScanner.Falha = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.PapelAtolado, TipoDeFonte.Scanner);
        await vm.DigitalizarAsync();
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.Contains("atolou", vm.MensagemDeErro);
        Assert.True(_catalogo.UltimoScanner.Liberada);
        Assert.Empty(vm.Paginas);
        await vm.TentarDeNovoAsync();
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        Assert.Equal(2, _catalogo.Abertas.Count);
    }

    // ---------------- cancelar em cada etapa ----------------

    [Fact]
    public async Task Cancelar_AoAbrirACamera_FicaDesligada_SemErro()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.SeguraAbertura = new TaskCompletionSource();
        var vm = Criar();
        var t = vm.IniciarAsync();
        Assert.Equal(EstadoDoDigitalizar.Ocupado, vm.Estado);
        Assert.Equal("Ligando a câmera…", vm.TextoDoProgresso);
        Assert.True(vm.PodeCancelarOperacao);
        vm.CancelarOperacao();
        await t;
        Assert.Equal(EstadoDoDigitalizar.Inativo, vm.Estado);
        Assert.Null(vm.MensagemDeErro);
        Assert.Empty(_catalogo.Abertas);

        _catalogo.SeguraAbertura = null;
        await vm.TentarDeNovoAsync();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
    }

    [Fact]
    public async Task Cancelar_AFoto_VoltaAoVivo_SemPagina()
    {
        var vm = await ComCamera();
        _catalogo.UltimaCamera.BloquearFoto = true;
        var t = vm.CapturarAsync();
        Assert.Equal(EstadoDoDigitalizar.Ocupado, vm.Estado);
        vm.CancelarOperacao();
        await t;
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.Empty(vm.Paginas);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
        Assert.Null(vm.MensagemDeErro);
    }

    [Fact]
    public async Task Cancelar_ODigitalizar_VoltaAoScanner()
    {
        var vm = await ComScanner();
        _catalogo.UltimoScanner.Bloquear = true;
        var t = vm.DigitalizarAsync();
        Assert.Equal(EstadoDoDigitalizar.Ocupado, vm.Estado);
        vm.CancelarOperacao();
        await t;
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        Assert.Empty(vm.Paginas);
    }

    [Fact]
    public async Task Cancelar_AMontagem_MantemAsPaginas_ESemResultado()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.CapturarAsync();
        _conc.BloquearMontagem = true;
        vm.Ocr = false; // com OCR o texto é o da orientação (ver Concluir_ComOcr_ProgressoDizQueAjustaAPosicao)
        var t = vm.ConcluirAsync();
        await EsperarAsync(() => vm.TextoDoProgresso == "Montando o PDF — página 2 de 2");
        Assert.Equal(EstadoDoDigitalizar.Ocupado, vm.Estado);
        Assert.False(vm.PodeConcluir);
        vm.CancelarOperacao();
        Assert.Null(await t);
        Assert.Null(vm.Resultado);
        Assert.Equal(2, vm.Paginas.Count);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.True(vm.PodeConcluir);
    }

    [Fact]
    public async Task Cancelar_OOcr_SemResultado()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        _conc.BloquearOcr = true;
        var t = vm.ConcluirAsync();
        await EsperarAsync(() => vm.TextoDoProgresso == "Reconhecendo o texto (OCR) — página 1 de 1");
        vm.CancelarOperacao();
        Assert.Null(await t);
        Assert.Null(vm.Resultado);
        Assert.Single(vm.Paginas);
    }

    // S7 (revisão final, I6): minimizar durante o Concluir apaga a câmera, mas NÃO cancela a montagem/OCR.
    [Fact]
    public async Task Minimizar_DuranteOConcluir_NaoCancela_ELiberaACamera()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        _conc.SeguraOcr = new TaskCompletionSource();
        var t = vm.ConcluirAsync();
        await EsperarAsync(() => vm.TextoDoProgresso == "Reconhecendo o texto (OCR) — página 1 de 1");
        var cam = _catalogo.UltimaCamera;
        await vm.SuspenderAsync();
        Assert.True(cam.Liberada, "a câmera tem de apagar ao minimizar");
        _conc.SeguraOcr.SetResult();
        var r = await t;
        Assert.NotNull(r);
        Assert.Same(r, vm.Resultado);
    }

    // I5: o OCR real conta as falhas em vez de lançar — sem nenhuma página reconhecida, OcrAplicado = false.
    [Fact]
    public async Task Concluir_OcrFalhaEmTodasAsPaginas_OcrAplicadoFalso()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        _conc.TodasAsPaginasDoOcrFalham = true;
        var r = await vm.ConcluirAsync();
        Assert.NotNull(r);
        Assert.False(r!.OcrAplicado);
        Assert.True(r.OcrFalhou);
    }

    // Minor 3: a abertura ANTIGA (cancelada pela troca) chega ao catch depois da nova — não pode apagar o estado da nova.
    [Fact]
    public async Task TrocaDeAparelho_AberturaAntigaAtrasada_NaoSobrescreveOEstadoDaNova()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Cam("cam-2", "Webcam"));
        var vm = Criar();
        await vm.IniciarAsync();
        var segura = new TaskCompletionSource();
        // reabre cam-1 segurando a abertura; troca para cam-2 no meio
        await vm.SuspenderAsync();
        _catalogo.SeguraAberturaDe["cam-1"] = segura;
        var antiga = vm.RetomarAsync();
        await vm.SelecionarDispositivoAsync(vm.Dispositivos[1]);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        segura.SetResult(); // a abertura antiga volta agora, já cancelada
        await antiga;
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.Equal("cam-2", _catalogo.UltimaCamera.Dispositivo.Id);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
        Assert.True(_catalogo.Abertas.OfType<CameraRoteirizada>().Where(c => c.Dispositivo.Id == "cam-1").All(c => c.Liberada));
    }

    // ---------------- concluir ----------------

    [Fact]
    public async Task Concluir_SemOcr_DevolveOPdfMontado_EONomeSugerido()
    {
        var vm = await ComCamera();
        vm.Ocr = false;
        await vm.CapturarAsync();
        var r = await vm.ConcluirAsync();
        Assert.NotNull(r);
        Assert.Equal([1, 2, 3], r!.Pdf);
        Assert.Equal("Digitalização 2026-12-04 14h32", r.NomeSugerido);
        Assert.Equal(1, r.Paginas);
        Assert.False(r.OcrAplicado);
        Assert.Empty(_conc.OcrsPedidos);
        Assert.Same(r, vm.Resultado);
        Assert.Equal([false], _conc.Orientacoes); // sem OCR, sem orientação automática
    }

    [Fact]
    public async Task Concluir_ComOcr_PassaOPdfMontadoPeloOcr()
    {
        var vm = await ComCamera();
        Assert.True(vm.Ocr); // marcado por padrão
        await vm.CapturarAsync();
        var r = await vm.ConcluirAsync();
        Assert.Equal([1, 2, 3, 9], r!.Pdf);
        Assert.True(r.OcrAplicado);
        Assert.Equal([1, 2, 3], Assert.Single(_conc.OcrsPedidos));
        Assert.Equal([true], _conc.Orientacoes); // com OCR a montagem endireita as páginas deitadas antes
    }

    [Fact]
    public async Task Concluir_FalhaNaMontagem_MensagemInline_PaginasFicam()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        _conc.FalhaNaMontagem = new OutOfMemoryException();
        Assert.Null(await vm.ConcluirAsync());
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.DoesNotContain("OutOfMemory", vm.MensagemDeErro);
        Assert.Single(vm.Paginas);
        await vm.TentarDeNovoAsync(); // a câmera não caiu: volta para a revisão/ao vivo
        Assert.NotEqual(EstadoDoDigitalizar.Erro, vm.Estado);
    }

    // ---------------- refazer captura ----------------

    private static PaginaCapturada Foto(int w) => CameraRoteirizada.QuadroBgra(w, 30);

    // Revisão I2: refazer com a câmera NÃO fotografa às cegas — abre a prévia ao vivo no modo "Refazendo a página N";
    // só o Capturar (ou o Espaço) troca a página.
    [Fact]
    public async Task Refazer_Camera_MostraAPreviaPrimeiro_ECapturarSubstituiNaMesmaPosicao()
    {
        var vm = await ComCamera();
        var cam = _catalogo.UltimaCamera;
        for (int i = 0; i < 3; i++) { int w = 40 + i; cam.Foto = () => Foto(w); await vm.CapturarAsync(); vm.VoltarAoAparelho(); }
        var (a, b, c) = (vm.Paginas[0], vm.Paginas[1], vm.Paginas[2]);
        vm.MostrarPagina(b);
        vm.Modo = ModoDeCor.Colorido; // opções ATUAIS valem para a nova captura
        cam.Foto = () => Foto(77);
        Assert.True(vm.PodeRefazer);
        Assert.True(vm.RefazerCommand.CanExecute(null));

        vm.Refazer();

        Assert.Equal(3, cam.Fotos); // nenhuma foto ainda
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.True(vm.Refazendo);
        Assert.Same(b, vm.PaginaRefazendo);
        Assert.StartsWith("Refazendo a página 2", vm.TextoRefazendo);
        Assert.False(vm.RefazerCommand.CanExecute(null)); // já está refazendo

        await vm.TeclaEspacoAsync(); // Espaço na prévia = Capturar

        Assert.Equal(3, vm.Paginas.Count);
        Assert.Same(a, vm.Paginas[0]);
        Assert.Same(c, vm.Paginas[2]);
        var nova = vm.Paginas[1];
        Assert.NotSame(b, nova);
        Assert.Equal(77, nova.LarguraOrigem);
        Assert.Equal(ModoDeCor.Colorido, nova.Modo);
        Assert.Same(nova, vm.Selecionada);
        Assert.Equal([1, 2, 3], vm.Paginas.Select(p => p.Numero));
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.False(vm.Refazendo);
        Assert.Equal("Página 2 de 3", vm.TextoDaFaixa);

        vm.VoltarAoAparelho();
        await vm.CapturarAsync(); // fora do modo, Capturar volta a ACRESCENTAR
        Assert.Equal(4, vm.Paginas.Count);
    }

    [Fact]
    public async Task Refazer_Camera_EscVoltaParaAPagina_ComAOriginal()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var original = vm.Selecionada!;
        vm.Refazer();
        Assert.True(vm.TeclaEsc());
        Assert.False(vm.Refazendo);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Same(original, Assert.Single(vm.Paginas));
        Assert.Same(original, vm.Selecionada);
        Assert.Equal(1, _catalogo.UltimaCamera.Fotos);
        Assert.False(vm.TeclaEsc()); // fora do modo: o Esc segue para o Cancelar da janela
    }

    // Revisão M2: começou na prévia (página selecionada, estado Camera) = Voltar devolve à prévia.
    [Fact]
    public async Task Refazer_IniciadoNaPrevia_VoltarVoltaParaAPrevia()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        vm.VoltarAoAparelho();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        vm.Refazer();
        Assert.True(vm.Refazendo);
        vm.VoltarDoRefazerCommand.Execute(null);
        Assert.False(vm.Refazendo);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
    }

    [Fact]
    public async Task Refazer_ClicarEmOutraPagina_Desiste()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.CapturarAsync();
        vm.Refazer();
        vm.MostrarPagina(vm.Paginas[0]);
        Assert.False(vm.Refazendo);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
    }

    [Fact]
    public async Task Refazer_SemSelecao_Desabilitado()
    {
        var vm = await ComCamera();
        Assert.Null(vm.Selecionada);
        Assert.False(vm.PodeRefazer);
        Assert.False(vm.RefazerCommand.CanExecute(null));
        vm.Refazer();
        Assert.False(vm.Refazendo);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
    }

    // Revisão M1: o aparelho escolhido caiu (erro) ou foi apagado (janela minimizada) = Refazer desabilitado, não um
    // clique sem efeito; volta quando ele reabre.
    [Fact]
    public async Task Refazer_AparelhoNaoAberto_Desabilitado()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        Assert.True(vm.RefazerCommand.CanExecute(null));
        bool avisou = false;
        vm.RefazerCommand.CanExecuteChanged += (_, _) => avisou = true;
        _catalogo.UltimaCamera.Falhar(TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera));
        await vm.TrocaEmAndamento;
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.NotNull(vm.Selecionada);
        Assert.NotNull(vm.DispositivoSelecionado);
        Assert.True(avisou);
        Assert.False(vm.PodeRefazer);
        Assert.False(vm.RefazerCommand.CanExecute(null));
        await vm.TentarDeNovoAsync(); // reabre a câmera
        Assert.True(vm.RefazerCommand.CanExecute(null));
        await vm.SuspenderAsync();
        Assert.False(vm.RefazerCommand.CanExecute(null));
        await vm.RetomarAsync();
        Assert.True(vm.RefazerCommand.CanExecute(null));
    }

    [Fact]
    public async Task Refazer_CapturaCancelada_ContinuaRefazendo_EVoltarMantemAOriginal()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var original = vm.Selecionada!;
        var cam = _catalogo.UltimaCamera;
        cam.BloquearFoto = true;
        vm.Refazer();
        var t = vm.CapturarAsync();
        Assert.Equal(EstadoDoDigitalizar.Ocupado, vm.Estado);
        Assert.False(vm.PodeRefazer);
        vm.CancelarOperacao();
        await t;
        Assert.Same(original, Assert.Single(vm.Paginas));
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado); // de volta à prévia, ainda refazendo
        Assert.True(vm.Refazendo);
        Assert.True(vm.TeclaEsc());
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Same(original, vm.Selecionada);
        Assert.True(vm.PodeRefazer);
        Assert.Null(vm.MensagemDeErro);
    }

    [Fact]
    public async Task Refazer_FalhaNaFoto_MantemAOriginal_EMostraOErro()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var original = vm.Selecionada!;
        _catalogo.UltimaCamera.FalhaNaFoto = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, TipoDeFonte.Camera);
        vm.Refazer();
        await vm.CapturarAsync();
        Assert.Same(original, Assert.Single(vm.Paginas));
        Assert.Same(original, vm.Selecionada);
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.False(vm.Refazendo);
        Assert.NotNull(vm.MensagemDeErro);
    }

    [Fact]
    public async Task Refazer_FalhaAoTratarAFoto_MantemAOriginal()
    {
        var proc = new ProcessamentoQueFalhaDepois(_proc);
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var vm = Criar(proc);
        await vm.IniciarAsync();
        await vm.CapturarAsync();
        var original = vm.Selecionada!;
        proc.Falhar = true;
        vm.Refazer();
        await vm.CapturarAsync();
        Assert.Same(original, Assert.Single(vm.Paginas));
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.False(vm.Refazendo);
    }

    [Fact]
    public async Task Refazer_ScannerVidro_AbreODigitalizar_ESubstitui()
    {
        var vm = await ComScanner();
        await vm.DigitalizarAsync();
        var original = vm.Selecionada!;
        vm.Dpi = 300;
        vm.Refazer();
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        Assert.Contains("no vidro", vm.TextoRefazendo);
        Assert.Single(_catalogo.UltimoScanner.Pedidos); // nada lido ainda
        await vm.DigitalizarAsync();
        var nova = Assert.Single(vm.Paginas);
        Assert.NotSame(original, nova);
        Assert.Equal(300, nova.Captura.DpiX);
        Assert.Equal(0, _catalogo.UltimoScanner.Pedidos[^1].MaximoDePaginas); // vidro: sem limite (1 folha mesmo)
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Null(vm.AvisoDoRefazer);
    }

    // Revisão I1: frente e verso gera [F1, V1]; refazer o VERSO não pode pôr a frente de uma folha nova no lugar dele.
    // Refazer pelo alimentador lê UMA folha, só um lado (alimentador simples), e troca só a página escolhida.
    [Fact]
    public async Task Refazer_FrenteEVerso_RefazOVerso_TrocaSoAquelaPagina_ComUmaFolhaSimples()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Origem = OrigemDoScanner.AlimentadorFrenteEVerso;
        _catalogo.UltimoScanner.PaginasNoAlimentador = 2;
        await vm.DigitalizarAsync();
        Assert.Equal(2, vm.Paginas.Count);
        var (frente, verso) = (vm.Paginas[0], vm.Paginas[1]);
        vm.MostrarPagina(verso);

        vm.Refazer();
        Assert.Contains("só esta folha", vm.TextoRefazendo);
        await vm.DigitalizarAsync();

        var pedido = _catalogo.UltimoScanner.Pedidos[^1];
        Assert.Equal(OrigemDoScanner.Alimentador, pedido.Origem); // sem duplex
        Assert.Equal(1, pedido.MaximoDePaginas);                   // uma folha só
        Assert.Equal(2, vm.Paginas.Count);
        Assert.Same(frente, vm.Paginas[0]);
        Assert.NotSame(verso, vm.Paginas[1]);
        Assert.Same(vm.Paginas[1], vm.Selecionada);
        Assert.Null(vm.AvisoDoRefazer);
        Assert.Equal(OrigemDoScanner.AlimentadorFrenteEVerso, vm.Origem); // a escolha do usuário não muda
    }

    // Revisão M10: driver que ignora o limite de 1 folha e puxa várias — usa a 1ª e diz que as outras foram ignoradas.
    [Fact]
    public async Task Refazer_AlimentadorDevolveVariasFolhas_UsaAPrimeira_EAvisa()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Origem = OrigemDoScanner.Alimentador;
        await vm.DigitalizarAsync();
        Assert.Equal(3, vm.Paginas.Count);
        var (a, b, c) = (vm.Paginas[0], vm.Paginas[1], vm.Paginas[2]);
        vm.MostrarPagina(b);
        _catalogo.UltimoScanner.IgnorarMaximoDePaginas = true;

        vm.Refazer();
        await vm.DigitalizarAsync();

        Assert.Equal(3, vm.Paginas.Count);
        Assert.Same(a, vm.Paginas[0]);
        Assert.Same(c, vm.Paginas[2]);
        Assert.Equal(0, vm.Paginas[1].Captura.Imagem[0]); // a 1ª folha devolvida
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.Equal("O alimentador leu 3 folhas: só a primeira substituiu a página 2; as outras foram ignoradas.", vm.AvisoDoRefazer);
        vm.MostrarPagina(a);
        Assert.Null(vm.AvisoDoRefazer); // o aviso é só daquele momento
    }

    // Revisão M2: alimentador vazio sem exceção = a original fica e o usuário sabe por quê.
    [Fact]
    public async Task Refazer_ScannerNaoLeNenhumaFolha_MantemAOriginal_EAvisa()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Origem = OrigemDoScanner.Alimentador;
        await vm.DigitalizarAsync();
        var b = vm.Paginas[1];
        vm.MostrarPagina(b);
        _catalogo.UltimoScanner.PaginasNoAlimentador = 0;
        vm.Refazer();
        await vm.DigitalizarAsync();
        Assert.Equal(3, vm.Paginas.Count);
        Assert.Same(b, vm.Paginas[1]);
        Assert.Same(b, vm.Selecionada);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.False(vm.Refazendo);
        Assert.Equal("Nenhuma folha lida — a página original foi mantida.", vm.AvisoDoRefazer);
    }

    [Fact]
    public async Task Refazer_ScannerCancelado_MantemAOriginal_EContinuaRefazendo()
    {
        var vm = await ComScanner();
        await vm.DigitalizarAsync();
        var original = vm.Selecionada!;
        _catalogo.UltimoScanner.Bloquear = true;
        vm.Refazer();
        var t = vm.DigitalizarAsync();
        vm.CancelarOperacao();
        await t;
        Assert.Same(original, Assert.Single(vm.Paginas));
        Assert.Same(original, vm.Selecionada);
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
        Assert.True(vm.Refazendo);
        Assert.True(vm.TeclaEsc());
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
    }

    [Fact]
    public async Task Refazer_PaginaApagadaNoModo_Desiste()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var alvo = vm.Selecionada!;
        vm.Refazer();
        vm.Apagar(alvo);
        Assert.False(vm.Refazendo);
        Assert.Empty(vm.Paginas);
        await vm.CapturarAsync();
        Assert.Single(vm.Paginas); // Capturar volta a acrescentar
    }

    // Revisão M5: página girada à mão no diálogo não passa pela orientação automática; as outras passam.
    [Fact]
    public async Task Concluir_PaginaGiradaAMao_SemOrientacaoAutomatica()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.CapturarAsync();
        vm.Girar(vm.Paginas[1]);
        await vm.ConcluirAsync();
        var montadas = Assert.Single(_conc.Montagens);
        Assert.True(montadas[0].OrientacaoAutomatica);
        Assert.False(montadas[1].OrientacaoAutomatica);
        Assert.Equal(90, montadas[1].Opcoes.Rotacao);
    }

    // Revisão M6: com OCR, a espera de cada página (orientação) tem nome.
    [Fact]
    public async Task Concluir_ComOcr_ProgressoDizQueAjustaAPosicao()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.CapturarAsync();
        vm.Ocr = true;
        var textos = new List<string?>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.TextoDoProgresso)) textos.Add(vm.TextoDoProgresso); };
        await vm.ConcluirAsync();
        Assert.Contains("Ajustando a posição da página 1 de 2…", textos);
        Assert.Contains("Ajustando a posição da página 2 de 2…", textos);
        Assert.Contains("Montando o PDF…", textos);
    }

    // Cobertura (revisão): a montagem PADRÃO do diálogo (sem fake) cria o orientador quando o OCR está ligado — página
    // deitada sai em pé no PDF (Tesseract e motor de PDF reais).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concluir_MontagemPadrao_ComOcr_EndireitaAPaginaDeitada(bool ocr)
    {
        var d = CatalogoFake.Scan();
        _catalogo.Dispositivos.Add(d);
        var deitada = OrientacaoDaPaginaTests.DoScanner(OrientacaoDaPaginaTests.PaginaComTexto(System.Drawing.RotateFlipType.Rotate270FlipNone));
        _catalogo.Fabricas[d.Id] = () => new ScannerRoteirizado(d) { Gerar = _ => deitada };
        var vm = new DigitalizarViewModel(_catalogo, Config, new PintorDePrevia(a => a()), confirmar: _ => true,
            processamento: _proc, montar: null, ocr: (pdf, _, _) => Task.FromResult(new mPdf.App.Services.ResultadoDoOcrEmPdf(pdf, 1, 1, 0)),
            naUi: a => a(), registrarFalha: _registradas.Add);
        await vm.IniciarAsync();
        await vm.DigitalizarAsync();
        vm.Ocr = ocr;
        var r = await vm.ConcluirAsync();
        Assert.NotNull(r);
        using var render = new mPdf.Rendering.PdfDocumentRenderer(r!.Pdf);
        var t = render.GetPageSize(0);
        Assert.Equal(ocr, t.HeightPt > t.WidthPt);
        Assert.Empty(_registradas);
    }

    /// Processamento que passa a falhar sob demanda (a 2ª captura não pode ser tratada).
    private sealed class ProcessamentoQueFalhaDepois(IProcessamentoDaDigitalizacao interno) : IProcessamentoDaDigitalizacao
    {
        public bool Falhar { get; set; }
        public PaginaCapturada Compactar(PaginaCapturada c) => interno.Compactar(c);
        public DeteccaoDaFolha Detectar(PaginaCapturada c) => interno.Detectar(c);
        public FolhaProcessada Processar(PaginaCapturada c, OpcoesDaFolha o) =>
            Falhar ? throw new InvalidOperationException("OpenCV falhou") : interno.Processar(c, o);
    }

    // ---------------- ciclo de vida da câmera ----------------

    [Fact]
    public async Task Camera_LiberadaAoFechar()
    {
        var vm = await ComCamera();
        var cam = _catalogo.UltimaCamera;
        await vm.EncerrarAsync();
        Assert.True(cam.Liberada);
        Assert.False(cam.PreviaLigada);
    }

    [Fact]
    public async Task Camera_LiberadaAoTrocarDeAparelho()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Cam("cam-2", "Webcam"));
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var vm = Criar();
        await vm.IniciarAsync();
        var c1 = _catalogo.UltimaCamera;
        await vm.SelecionarDispositivoAsync(vm.Dispositivos[1]);
        Assert.True(c1.Liberada);
        var c2 = _catalogo.UltimaCamera;
        Assert.NotSame(c1, c2);
        Assert.True(c2.PreviaLigada);
        await vm.SelecionarDispositivoAsync(vm.Dispositivos[2]);
        Assert.True(c2.Liberada);
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
    }

    [Fact]
    public async Task Camera_SetterDoAparelho_TrocaSozinho()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var vm = Criar();
        await vm.IniciarAsync();
        var c1 = _catalogo.UltimaCamera;
        vm.DispositivoSelecionado = vm.Dispositivos[1];
        await vm.TrocaEmAndamento;
        Assert.True(c1.Liberada);
        Assert.Equal(EstadoDoDigitalizar.Scanner, vm.Estado);
    }

    [Fact]
    public async Task Camera_DesconectadaNaPrevia_Libera_MostraAMensagem_ETentarDeNovoReabre()
    {
        var vm = await ComCamera();
        var cam = _catalogo.UltimaCamera;
        cam.Falhar(TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera));
        await vm.TrocaEmAndamento;
        Assert.True(cam.Liberada);
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.Contains("não foi encontrada", vm.MensagemDeErro);
        Assert.True(vm.PodeTentarDeNovo);

        await vm.TentarDeNovoAsync();
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
        Assert.NotSame(cam, _catalogo.UltimaCamera);
    }

    [Fact]
    public async Task Camera_FalhaNaFoto_Libera_EMostraAMensagem()
    {
        var vm = await ComCamera();
        var cam = _catalogo.UltimaCamera;
        cam.FalhaNaFoto = TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.TempoEsgotado, TipoDeFonte.Camera);
        await vm.CapturarAsync();
        Assert.True(cam.Liberada);
        Assert.Equal(EstadoDoDigitalizar.Erro, vm.Estado);
        Assert.Contains("parou de responder", vm.MensagemDeErro);
    }

    [Fact]
    public async Task Camera_FalhaDeOutraCameraJaTrocada_EIgnorada()
    {
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        _catalogo.Dispositivos.Add(CatalogoFake.Cam("cam-2", "Webcam"));
        var vm = Criar();
        await vm.IniciarAsync();
        var c1 = _catalogo.UltimaCamera;
        await vm.SelecionarDispositivoAsync(vm.Dispositivos[1]);
        c1.Falhar(TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera));
        await vm.TrocaEmAndamento;
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
    }

    [Fact]
    public async Task Camera_SuspensaAoMinimizar_ERetomadaDepois()
    {
        var vm = await ComCamera();
        var c1 = _catalogo.UltimaCamera;
        await vm.SuspenderAsync();
        Assert.True(c1.Liberada);
        await vm.RetomarAsync();
        Assert.NotSame(c1, _catalogo.UltimaCamera);
        Assert.True(_catalogo.UltimaCamera.PreviaLigada);
        Assert.Equal(EstadoDoDigitalizar.Camera, vm.Estado);
        await vm.RetomarAsync(); // sem suspensão: não reabre
        Assert.Equal(2, _catalogo.Abertas.Count);
    }

    // ---------------- opções lembradas ----------------

    [Fact]
    public async Task Opcoes_GravadasAoFechar_ELidasNaProximaVez()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Origem = OrigemDoScanner.Alimentador;
        vm.Modo = ModoDeCor.Colorido;
        vm.Dpi = 300;
        vm.Papel = PapelEscolhido.Carta;
        vm.Ocr = false;
        await vm.EncerrarAsync();

        Assert.Equal(new OpcoesDigitalizacaoManual("scan-1", "Alimentador", "Colorido", 300, "Carta", false), Config.DigitalizacaoManual);

        var vm2 = Criar();
        await vm2.IniciarAsync();
        Assert.Equal(OrigemDoScanner.Alimentador, vm2.Origem);
        Assert.Equal(ModoDeCor.Colorido, vm2.Modo);
        Assert.Equal(300, vm2.Dpi);
        Assert.Equal(PapelEscolhido.Carta, vm2.Papel);
        Assert.False(vm2.Ocr);
    }

    [Fact]
    public void Opcoes_PadraoSemConfig_E_ValorDesconhecidoCaiNoPadrao()
    {
        var vm = Criar();
        Assert.Equal(ModoDeCor.TonsDeCinza, vm.Modo);
        Assert.Equal(200, vm.Dpi);
        Assert.Equal(PapelEscolhido.Automatico, vm.Papel);
        Assert.True(vm.Ocr);

        Config.DigitalizacaoManual = new OpcoesDigitalizacaoManual(null, "Lateral", "Sepia", 999, "A0", true);
        var vm2 = Criar();
        Assert.Equal(ModoDeCor.TonsDeCinza, vm2.Modo);
        Assert.Equal(200, vm2.Dpi);
        Assert.Equal(PapelEscolhido.Automatico, vm2.Papel);
    }

    [Fact]
    public async Task Papel_EModo_VaoParaOProcessamentoDaCamera()
    {
        var vm = await ComCamera();
        vm.Papel = PapelEscolhido.Oficio;
        vm.Modo = ModoDeCor.Colorido;
        await vm.CapturarAsync();
        Assert.Equal(PapelDaFolha.Oficio, _proc.Processamentos[^1].PapelPreferido);
        Assert.Equal(ModoDeCor.Colorido, _proc.Processamentos[^1].Modo);
        Assert.Equal(PapelDaFolha.Oficio, vm.Selecionada!.ParaMontar().Opcoes.PapelPreferido);
        Assert.True(vm.ModoPretoEBrancoDica is null);
        vm.Modo = ModoDeCor.PretoEBranco;
        Assert.Equal("Só texto — fotos e carimbos coloridos perdem detalhe.", vm.ModoPretoEBrancoDica);
    }

    // ---------------- qualidade da imagem (v2.21.0) ----------------

    [Fact]
    public async Task Qualidade_VaiParaAProximaCaptura_EParaAMontagem_ComTamanhoEstimado()
    {
        var vm = await ComCamera();
        Assert.Equal((0, RealceDaFolha.Suave, NitidezDaFolha.Suave, CompressaoDaPagina.Alta), (vm.ResolucaoFinal, vm.Realce, vm.Nitidez, vm.Compressao));
        Assert.Same(OpcoesDeQualidade.Compressoes, vm.Compressoes);
        vm.ResolucaoFinal = 300;
        vm.Realce = RealceDaFolha.Suave;
        vm.Nitidez = NitidezDaFolha.Forte;
        vm.Compressao = CompressaoDaPagina.Alta;
        await vm.CapturarAsync();

        var o = _proc.Processamentos[^1];
        Assert.Equal((300, RealceDaFolha.Suave, NitidezDaFolha.Forte), (o.Resolucao, o.Realce, o.Nitidez));
        var p = vm.Selecionada!;
        Assert.Equal(vm.Qualidade, p.Qualidade);
        var m = p.ParaMontar().Opcoes;
        Assert.Equal((300, RealceDaFolha.Suave, NitidezDaFolha.Forte, CompressaoDaPagina.Alta), (m.Resolucao, m.Realce, m.Nitidez, m.Compressao));
        await vm.Estimativas; // revisão I3: a estimativa roda depois de a página aparecer
        Assert.True(p.TamanhoEstimado > 0);
        Assert.Equal(p.TamanhoEstimado, p.ParaMontar().Pronta!.Imagem.LongLength); // a mesma página vai pronta ao PDF
        Assert.Matches(@"^≈ \d+ KB por página no PDF$", p.TextoDoTamanho);
        Assert.False(vm.PodeAplicarQualidade); // a página já está com a qualidade escolhida
    }

    [Fact]
    public async Task MudarQualidade_NaoMexeNaPaginaCapturada_AteAplicar_EAplicarReprocessaMantendoORecorte()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.UsarImagemInteiraAsync();
        var p = vm.Selecionada!;
        int antes = _proc.Processamentos.Count;
        Assert.Equal(QualidadeDaImagem.Padrao, p.Qualidade);

        vm.Compressao = CompressaoDaPagina.SemPerdas;
        vm.Realce = RealceDaFolha.Nenhum;
        Assert.Equal(antes, _proc.Processamentos.Count);     // nada roda sozinho (o painel não perde o foco)
        Assert.Equal(QualidadeDaImagem.Padrao, p.Qualidade);
        Assert.True(vm.PodeAplicarQualidade);
        Assert.True(vm.AplicarQualidadeCommand.CanExecute(null));
        Assert.Equal("Aplicar à página 1", vm.TextoAplicarQualidade);

        await vm.AplicarQualidadeCommand.ExecuteAsync(null);
        Assert.Equal(antes + 1, _proc.Processamentos.Count);
        var o = _proc.Processamentos[^1];
        Assert.Equal(RealceDaFolha.Nenhum, o.Realce);
        Assert.NotNull(o.CantosManuais);                     // o recorte escolhido continua
        Assert.NotNull(p.CantosManuais);
        Assert.Equal(vm.Qualidade, p.Qualidade);
        Assert.Equal(CompressaoDaPagina.SemPerdas, p.ParaMontar().Opcoes.Compressao);
        Assert.False(vm.PodeAplicarQualidade);
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
    }

    [Fact]
    public async Task Qualidade_PaginaDoScanner_LevaACompressao_EAplicarSoRecalculaOTamanho()
    {
        var vm = await ComScanner(TresOrigens());
        vm.Compressao = CompressaoDaPagina.Economica;
        await vm.DigitalizarAsync();
        var p = vm.Selecionada!;
        Assert.Equal(CompressaoDaPagina.Economica, p.ParaMontar().Opcoes.Compressao);
        vm.Compressao = CompressaoDaPagina.SemPerdas;
        await vm.AplicarQualidadeCommand.ExecuteAsync(null);
        Assert.Equal(CompressaoDaPagina.SemPerdas, p.ParaMontar().Opcoes.Compressao);
        Assert.Empty(_proc.Processamentos); // scanner não passa pelo processador da câmera
        Assert.True(vm.EhScanner);
        Assert.Equal(OpcoesDeQualidade.DicaSoCamera, vm.DicaQualidade);
    }

    /// Codificação contada e seguraável (revisão I3): o tamanho estimado não pode atrasar a captura nem rodar à toa.
    private sealed class ProcessamentoQueContaCodificacoes(IProcessamentoDaDigitalizacao interno) : IProcessamentoDaDigitalizacao
    {
        public int Codificacoes, CodificacoesDoScanner;
        public ManualResetEventSlim Solta { get; } = new(true);
        public PaginaCapturada Compactar(PaginaCapturada c) => interno.Compactar(c);
        public DeteccaoDaFolha Detectar(PaginaCapturada c) => interno.Detectar(c);
        public FolhaProcessada Processar(PaginaCapturada c, OpcoesDaFolha o) => interno.Processar(c, o);
        public PaginaCodificada Codificar(FolhaProcessada f, CompressaoDaPagina c)
        {
            Solta.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Increment(ref Codificacoes);
            return CodificadorDeDigitalizacao.Codificar(f, c);
        }
        public PaginaCodificada CodificarDoScanner(PaginaCapturada captura, ModoDeCor modo, CompressaoDaPagina c)
        {
            Solta.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Increment(ref CodificacoesDoScanner);
            return new PaginaCodificada(new byte[100 + 1000 * (int)c], FormatoDaImagem.Png, 4, 4, 200, $"falsa {c}");
        }
    }

    [Fact]
    public async Task Estimativa_NaoSeguraACaptura_RodaUmaVezPorPagina_EVaiProntaAoConcluir()
    {
        var proc = new ProcessamentoQueContaCodificacoes(_proc);
        _catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var vm = Criar(proc);
        await vm.IniciarAsync();
        proc.Solta.Reset();
        await vm.CapturarAsync(); // volta com a codificação ainda presa
        var p = vm.Selecionada!;
        Assert.Equal(EstadoDoDigitalizar.Pagina, vm.Estado);
        Assert.False(vm.Ocupado);
        Assert.Null(p.TamanhoEstimado);
        proc.Solta.Set();
        await vm.Estimativas;
        Assert.True(p.TamanhoEstimado > 0);
        Assert.Equal(1, proc.Codificacoes);

        vm.VoltarAoAparelho();
        await vm.CapturarAsync();
        await vm.Estimativas;
        vm.Selecionada = p;          // voltar a uma página já estimada não codifica de novo
        await vm.Estimativas;
        Assert.Equal(2, proc.Codificacoes);

        await vm.ConcluirAsync();
        var montada = Assert.Single(_conc.Montagens);
        Assert.All(montada, m => Assert.NotNull(m.Pronta));
        Assert.Equal(2, proc.Codificacoes); // o Concluir não pediu codificação nenhuma ao diálogo
    }

    [Fact]
    public async Task Estimativa_GiroOuRecorte_NaoLevaAPaginaProntaVelha()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.Estimativas;
        var p = vm.Selecionada!;
        Assert.NotNull(p.ParaMontar().Pronta);
        vm.Girar(p);
        Assert.Null(p.ParaMontar().Pronta); // a pronta é da página sem giro
        vm.Girar(p); vm.Girar(p); vm.Girar(p);
        Assert.NotNull(p.ParaMontar().Pronta);
        await vm.UsarImagemInteiraAsync();
        Assert.Null(p.ParaMontar().Pronta); // recorte novo: a velha não vale até a nova estimativa
        await vm.Estimativas;
        Assert.NotNull(p.ParaMontar().Pronta);
    }

    [Fact]
    public async Task Estimativa_LoteDoScanner_SoAPaginaSelecionada_EOTamanhoFicaGuardado()
    {
        var proc = new ProcessamentoQueContaCodificacoes(_proc);
        var d = CatalogoFake.Scan();
        _catalogo.Dispositivos.Add(d);
        _catalogo.Fabricas[d.Id] = () => new ScannerRoteirizado(d) { Capacidades = TresOrigens() };
        var vm = Criar(proc);
        await vm.IniciarAsync();
        vm.Origem = OrigemDoScanner.Alimentador;
        await vm.DigitalizarAsync();
        await vm.Estimativas;
        Assert.Equal(3, vm.Paginas.Count);
        Assert.Equal(1, proc.CodificacoesDoScanner); // só a selecionada (a última)
        Assert.NotNull(vm.Paginas[2].TamanhoEstimado);
        Assert.Null(vm.Paginas[0].TamanhoEstimado);
        vm.Selecionada = vm.Paginas[0];
        await vm.Estimativas;
        Assert.Equal(2, proc.CodificacoesDoScanner);
        Assert.Equal(2100, vm.Paginas[0].TamanhoEstimado); // Alta (o padrão)
        vm.Selecionada = vm.Paginas[2];
        await vm.Estimativas;
        Assert.Equal(2, proc.CodificacoesDoScanner);

        // Aplicar outra compressão e voltar: o tamanho de cada compressão fica guardado na página.
        vm.Compressao = CompressaoDaPagina.SemPerdas;
        await vm.AplicarQualidadeCommand.ExecuteAsync(null);
        await vm.Estimativas;
        Assert.Equal(3, proc.CodificacoesDoScanner);
        Assert.Equal(3100, vm.Paginas[2].TamanhoEstimado);
        vm.Compressao = CompressaoDaPagina.Alta;
        await vm.AplicarQualidadeCommand.ExecuteAsync(null);
        await vm.Estimativas;
        Assert.Equal(3, proc.CodificacoesDoScanner);
        Assert.Equal(2100, vm.Paginas[2].TamanhoEstimado);
    }

    /// Revisão I2: ampliada pela Resolução final, a página mostra o dpi da câmera e o final, e o aviso de OCR segue o da
    /// câmera.
    [Fact]
    public async Task ResolucaoFinal_PainelMostraODpiDaCameraEOFinal_EAvisoDeOcrSegueOdaCamera()
    {
        _proc.Dpi = 300;
        _proc.DpiNativo = 74;
        var vm = await ComCamera();
        vm.ResolucaoFinal = 300;
        await vm.CapturarAsync();
        Assert.Equal("≈74 dpi da câmera → 300 dpi no PDF", vm.ResolucaoDaCamera);
        Assert.Equal("Resolução baixa (≈74 dpi da câmera) — o OCR pode falhar", vm.Selecionada!.AvisoResolucao);
        _proc.DpiNativo = 0;
        vm.VoltarAoAparelho();
        await vm.CapturarAsync();
        Assert.Equal("≈300 dpi na última captura", vm.ResolucaoDaCamera);
        Assert.Null(vm.Selecionada!.AvisoResolucao);
    }

    /// Revisão M2: "Aplicar à página" só aparece quando algo mudaria NESTA página.
    [Fact]
    public async Task AplicarQualidade_SoQuandoMudariaAPagina()
    {
        var vm = await ComCamera();
        vm.Modo = ModoDeCor.PretoEBranco;
        await vm.CapturarAsync();
        vm.Realce = RealceDaFolha.Forte;      // P&B ignora realce, nitidez e compressão
        vm.Nitidez = NitidezDaFolha.Forte;
        vm.Compressao = CompressaoDaPagina.SemPerdas;
        Assert.False(vm.PodeAplicarQualidade);
        Assert.False(vm.AplicarQualidadeCommand.CanExecute(null));
        vm.ResolucaoFinal = 300;
        Assert.True(vm.PodeAplicarQualidade);
        Assert.True(vm.QualidadeDifereDaPagina);
    }

    [Fact]
    public async Task AplicarQualidade_PaginaDoScanner_SoACompressaoConta()
    {
        var scan = await ComScanner(TresOrigens());
        await scan.DigitalizarAsync();
        scan.ResolucaoFinal = 300;            // scanner: só a compressão vale
        scan.Realce = RealceDaFolha.Nenhum;
        scan.Nitidez = NitidezDaFolha.Suave;
        Assert.False(scan.PodeAplicarQualidade);
        scan.Compressao = CompressaoDaPagina.SemPerdas;
        Assert.True(scan.PodeAplicarQualidade);
    }

    /// Revisão M3: o recorte arrastado e ainda não aplicado vai junto no "Aplicar à página" (não some sem aviso).
    [Fact]
    public async Task AplicarQualidade_LevaORecortePendente()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        var p = vm.Selecionada!;
        IReadOnlyList<PontoDaFolha> arrastados = [new(5, 4), new(35, 4), new(35, 26), new(5, 26)];
        p.CantosEmEdicao = arrastados;
        Assert.True(p.RecorteAlterado);
        vm.Compressao = CompressaoDaPagina.SemPerdas;
        await vm.AplicarQualidadeCommand.ExecuteAsync(null);
        Assert.Equal(arrastados, _proc.Processamentos[^1].CantosManuais);
        Assert.Equal(arrastados, p.CantosManuais);
        Assert.False(p.RecorteAlterado);
    }

    /// Padrão novo (Original / Alta / Suave / Suave): a captura sem mexer em nada já sai com ele, e fechar sem mexer
    /// grava null (config enxuto). A escolha explícita dos valores antigos é gravada por extenso e lida de volta.
    [Fact]
    public async Task QualidadePadrao_VaiParaACaptura_EGravaNulo_EAEscolhaAntigaSobrevive()
    {
        var vm = await ComCamera();
        Assert.Equal(QualidadeDaImagem.Padrao, vm.Qualidade);
        await vm.CapturarAsync();
        var o = _proc.Processamentos[^1];
        Assert.Equal((0, RealceDaFolha.Suave, NitidezDaFolha.Suave), (o.Resolucao, o.Realce, o.Nitidez));
        Assert.Equal(CompressaoDaPagina.Alta, vm.Selecionada!.ParaMontar().Opcoes.Compressao);
        await vm.EncerrarAsync();
        var gravado = Config.DigitalizacaoManual;
        Assert.Equal(((int?)null, (string?)null, (string?)null, (string?)null), (gravado.Resolucao, gravado.Realce, gravado.Nitidez, gravado.Compressao));

        var vm2 = Criar();
        vm2.Realce = RealceDaFolha.Normal;
        vm2.Nitidez = NitidezDaFolha.Nenhuma;
        vm2.Compressao = CompressaoDaPagina.Normal;
        await vm2.EncerrarAsync();
        gravado = Config.DigitalizacaoManual;
        Assert.Equal(("Normal", "Nenhuma", "Normal"), (gravado.Realce, gravado.Nitidez, gravado.Compressao));
        Assert.Equal(new QualidadeDaImagem(0, RealceDaFolha.Normal, NitidezDaFolha.Nenhuma, CompressaoDaPagina.Normal), Criar().Qualidade);
    }

    [Fact]
    public async Task Qualidade_GravadaAoFechar_LidaNaProximaVez_EValorInvalidoViraPadrao()
    {
        var vm = await ComCamera();
        vm.ResolucaoFinal = 600;
        vm.Realce = RealceDaFolha.Forte;
        vm.Nitidez = NitidezDaFolha.Forte;
        vm.Compressao = CompressaoDaPagina.Economica;
        await vm.EncerrarAsync();
        var o = Config.DigitalizacaoManual;
        Assert.Equal(((int?)600, "Forte", "Forte", "Economica"), (o.Resolucao, o.Realce, o.Nitidez, o.Compressao));

        var vm2 = Criar();
        Assert.Equal(new QualidadeDaImagem(600, RealceDaFolha.Forte, NitidezDaFolha.Forte, CompressaoDaPagina.Economica), vm2.Qualidade);

        Config.DigitalizacaoManual = new OpcoesDigitalizacaoManual(Resolucao: 123, Realce: "Neon", Nitidez: "", Compressao: "9");
        Assert.Equal(QualidadeDaImagem.Padrao, Criar().Qualidade);
    }

    // ---------------- descartar ----------------

    [Fact]
    public async Task Fechar_SemPaginas_NaoPergunta()
    {
        var vm = await ComCamera();
        Assert.True(vm.PodeFechar());
        Assert.Empty(_confirmacoes);
    }

    [Fact]
    public async Task Fechar_ComPaginas_PedeConfirmacao_NoSingularENoPlural()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        _responder = false;
        Assert.False(vm.PodeFechar());
        Assert.Equal("Descartar 1 página digitalizada?", _confirmacoes[^1]);
        await vm.CapturarAsync();
        _responder = true;
        Assert.True(vm.PodeFechar());
        Assert.Equal("Descartar 2 páginas digitalizadas?", _confirmacoes[^1]);
    }

    [Fact]
    public async Task Fechar_DepoisDeConcluir_NaoPergunta()
    {
        var vm = await ComCamera();
        await vm.CapturarAsync();
        await vm.ConcluirAsync();
        Assert.True(vm.PodeFechar());
        Assert.Empty(_confirmacoes);
    }

    private static async Task EsperarAsync(Func<bool> cond)
    {
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (!cond())
        {
            if (DateTime.UtcNow > limite) throw new TimeoutException("condição não chegou em 10 s");
            await Task.Delay(10);
        }
    }
}
