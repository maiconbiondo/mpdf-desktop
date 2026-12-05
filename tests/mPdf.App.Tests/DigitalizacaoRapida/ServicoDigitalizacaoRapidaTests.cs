using System.IO;
using System.Runtime.InteropServices;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.Tests.Digitalizacao;
using mPdf.App.ViewModels;

namespace mPdf.App.Tests.DigitalizacaoRapida;

// Digitalizar (Tarefa 6): o motor da Digitalização rápida com fakes — câmera/scanner roteirizados (T4), montagem/OCR
// falsos, relógio controlado e o disco num diretório temporário próprio (ou em memória, para "só leitura").
public sealed class ServicoDigitalizacaoRapidaTests : IDisposable
{
    private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"mpdf-rapida-svc-{Guid.NewGuid():N}");
    private string Padrao => Path.Combine(_raiz, "Documentos", "Digitalizações");
    private string Reserva => Path.Combine(_raiz, "Documentos", "mPDF", "Digitalizações");

    public void Dispose() { try { Directory.Delete(_raiz, true); } catch { } }

    private sealed class Cenario
    {
        public CatalogoFake Catalogo { get; } = new();
        public NotificadorFake Notificador { get; } = new();
        public ConclusaoRapidaFake Conclusao { get; } = new();
        public ProcessamentoFake Processamento { get; } = new();
        public RelogioFake Relogio { get; } = new();
        public List<Exception> Falhas { get; } = [];
        public ConfigRapida Config { get; set; } = ConfigRapida.Padrao;
        public ServicoDigitalizacaoRapida Servico { get; set; } = null!;
    }

    private Cenario Criar(Action<Cenario>? ajustar = null, ISistemaDeArquivos? fs = null)
    {
        var c = new Cenario();
        c.Config = c.Config with { Pasta = Padrao };
        ajustar?.Invoke(c);
        c.Servico = new ServicoDigitalizacaoRapida(c.Catalogo, () => c.Config, c.Notificador, c.Conclusao,
            new GravadorDeDigitalizacao(fs, Padrao, Reserva, Path.Combine(_raiz, "Temp")), c.Processamento, c.Relogio, c.Falhas.Add);
        return c;
    }

    private static async Task Esperar(Func<bool> condicao, string oQue)
    {
        for (int i = 0; i < 400 && !condicao(); i++) await Task.Delay(10);
        Assert.True(condicao(), "não aconteceu: " + oQue);
    }

    // ---------------------------------------------------------------- 1 clique: câmera

    [Fact]
    public async Task UmClique_Camera_FotoProcessaMontaOcrSalva_ELiberaACameraAntesDeMontar()
    {
        var c = Criar(x =>
        {
            x.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
            x.Config = x.Config with { Modo = ModoDeCor.Colorido, Papel = PapelEscolhido.Carta };
        });
        bool liberadaAoMontar = false;
        c.Conclusao.AoMontar = () => liberadaAoMontar = c.Catalogo.UltimaCamera.Liberada;

        await c.Servico.AcionarAsync();

        var cam = c.Catalogo.UltimaCamera;
        Assert.Equal(1, cam.Fotos);
        Assert.True(cam.Liberada);
        Assert.True(liberadaAoMontar, "a câmera tem de ser liberada antes da montagem/OCR");
        var pagina = Assert.Single(Assert.Single(c.Conclusao.Montagens));
        Assert.Equal(ModoDeCor.Colorido, pagina.Opcoes.Modo);
        Assert.Equal(PapelDaFolha.Carta, pagina.Opcoes.PapelPreferido);
        Assert.Equal(1, c.Conclusao.Ocrs);
        var salvo = Assert.Single(c.Notificador.Salvos);
        Assert.Equal(Path.Combine(Padrao, "Digitalização 2026-12-04 14h32.pdf"), salvo);
        Assert.True(File.Exists(salvo));
        Assert.Equal(0x0C, File.ReadAllBytes(salvo)[^1]); // passou pelo OCR
        Assert.Null(c.Notificador.Copia().Single(e => e.Tipo == "salva").Aviso);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    [Fact]
    public async Task UmClique_PastaPadrao_CriadaNoPrimeiroUso_ESegundoArquivoNaoSobrescreve()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        Assert.False(Directory.Exists(Padrao));
        await c.Servico.AcionarAsync();
        await c.Servico.AcionarAsync();
        var salvos = c.Notificador.Salvos.ToList();
        Assert.Equal(2, salvos.Count);
        Assert.Equal(Path.Combine(Padrao, "Digitalização 2026-12-04 14h32.pdf"), salvos[0]);
        Assert.Equal(Path.Combine(Padrao, "Digitalização 2026-12-04 14h32 (2).pdf"), salvos[1]);
        Assert.All(salvos, s => Assert.True(File.Exists(s)));
    }

    [Fact]
    public async Task UmClique_SemOcr_NaoChamaOOcr()
    {
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); x.Config = x.Config with { Ocr = false }; });
        await c.Servico.AcionarAsync();
        Assert.Equal(0, c.Conclusao.Ocrs);
        Assert.Single(c.Notificador.Salvos);
        Assert.Equal([false], c.Conclusao.Orientacoes); // sem OCR não há motor: nada de orientação automática
    }

    [Fact] // achado do aparelho real: câmera de lado = página deitada; com OCR a montagem endireita antes
    public async Task UmClique_ComOcr_MontagemOrientaAsPaginas()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        await c.Servico.AcionarAsync();
        Assert.Equal([true], c.Conclusao.Orientacoes);
        Assert.Equal(1, c.Conclusao.Ocrs);
    }

    [Fact]
    public async Task UmClique_OcrFalha_SalvaSemOcrEAvisa()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        c.Conclusao.FalhaNoOcr = new InvalidOperationException("tessdata sumiu");
        await c.Servico.AcionarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemOcrFalhou, e.Aviso);
        Assert.Single(c.Falhas);
    }

    [Fact]
    public async Task UmClique_SemDispositivoNaConfig_PrefereACamera()
    {
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()); x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); });
        await c.Servico.AcionarAsync();
        Assert.IsType<CameraRoteirizada>(Assert.Single(c.Catalogo.Abertas));
    }

    // ---------------------------------------------------------------- 1 clique: scanner

    [Fact]
    public async Task UmClique_Scanner_OrigemModoDpiDaConfig_TodasAsFolhasNumPdf()
    {
        var c = Criar(x =>
        {
            x.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
            x.Catalogo.Dispositivos.Add(CatalogoFake.Scan());
            x.Config = x.Config with { DispositivoId = "scan-1", Origem = OrigemDoScanner.Alimentador, Modo = ModoDeCor.PretoEBranco };
        });
        await c.Servico.AcionarAsync();
        var sc = c.Catalogo.UltimoScanner;
        var pedido = Assert.Single(sc.Pedidos);
        Assert.Equal(OrigemDoScanner.Alimentador, pedido.Origem);
        Assert.Equal(ModoDeCor.PretoEBranco, pedido.Modo);
        Assert.Equal(300, pedido.Dpi);
        Assert.True(sc.Liberada);
        Assert.Equal(3, Assert.Single(c.Conclusao.Montagens).Count);
        Assert.Single(c.Notificador.Salvos);
    }

    // T7 "Girar a página": giro fixo vai para TODAS as páginas como giro do usuário (pulando a orientação automática);
    // Automático deixa Rotacao 0 e a orientação ligada.
    [Theory]
    [InlineData(GiroDaPagina.Automatico, 0, true)]
    [InlineData(GiroDaPagina.MeiaVolta, 180, false)]
    public async Task UmClique_GiroDaConfig_VaiParaCadaPagina_CameraEScanner(GiroDaPagina giro, int graus, bool automatica)
    {
        var cam = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); x.Config = x.Config with { Giro = giro }; });
        await cam.Servico.AcionarAsync();
        var p = Assert.Single(Assert.Single(cam.Conclusao.Montagens));
        Assert.Equal((graus, automatica), (p.Opcoes.Rotacao, p.OrientacaoAutomatica));

        var scan = Criar(x =>
        {
            x.Catalogo.Dispositivos.Add(CatalogoFake.Scan());
            x.Config = x.Config with { Giro = giro, Origem = OrigemDoScanner.Alimentador };
        });
        await scan.Servico.AcionarAsync();
        var folhas = Assert.Single(scan.Conclusao.Montagens);
        Assert.Equal(3, folhas.Count);
        Assert.All(folhas, f => Assert.Equal((graus, automatica), (f.Opcoes.Rotacao, f.OrientacaoAutomatica)));
    }

    // T7: a prévia do "Testar agora" segura a câmera — o clique na bandeja nesse meio-tempo recebe "em andamento" (não
    // tenta abrir a câmera ocupada, não quebra); liberada a reserva, a bandeja volta a funcionar.
    [Fact]
    public async Task Reserva_DaPrevia_CliqueNaBandejaAvisaEmAndamento_ELiberarDevolve()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        var reserva = c.Servico.Reservar();
        Assert.NotNull(reserva);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Testando, c.Servico.Estado); // revisão M3: não "digitalizando…"
        Assert.Null(c.Servico.Reservar()); // uma prévia por vez

        await c.Servico.AcionarAsync();
        Assert.Empty(c.Catalogo.Abertas);
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemEmAndamento, c.Notificador.Avisos);
        Assert.Empty(c.Notificador.Erros);

        reserva.Dispose();
        reserva.Dispose(); // idempotente
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
        await c.Servico.AcionarAsync();
        Assert.Single(c.Notificador.Salvos);
    }

    [Fact]
    public async Task Reserva_MotorOcupado_DevolveNulo_SemAviso()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        var seg = new TaskCompletionSource();
        c.Catalogo.SeguraAbertura = seg;
        var emCurso = c.Servico.AcionarAsync();
        Assert.Null(c.Servico.Reservar());
        Assert.Empty(c.Notificador.Avisos);
        seg.SetResult();
        await emCurso;
        Assert.NotNull(c.Servico.Reservar());
    }

    [Fact]
    public async Task Reserva_SalvarEsteTeste_GravaComoDigitalizacaoRapida_ESegueReservado()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        using var reserva = c.Servico.Reservar()!;
        var cfg = c.Config with { Giro = GiroDaPagina.Direita, Ocr = false };
        var r = await reserva.SalvarAsync([cfg.ParaMontar(CameraRoteirizada.QuadroBgra(40, 30))], cfg, TipoDeFonte.Camera);
        var salvo = Assert.Single(c.Notificador.Salvos);
        Assert.True(File.Exists(salvo));
        Assert.Equal(salvo, r.Caminho); // revisão I3: a prévia diz o que de fato aconteceu
        Assert.Null(r.Erro);
        Assert.Equal(90, Assert.Single(Assert.Single(c.Conclusao.Montagens)).Opcoes.Rotacao);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Testando, c.Servico.Estado); // a prévia continua com a câmera
        await c.Servico.AcionarAsync();
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemEmAndamento, c.Notificador.Avisos);
    }

    // Revisão I3: a gravação do "Salvar este teste" falha (montagem recusada, pasta sem permissão…) — a página vai como
    // imagem para a recuperação (como sempre) e o RESULTADO diz isso à prévia, em vez de ela anunciar "salvo".
    [Fact]
    public async Task Reserva_SalvarEsteTeste_Falha_DevolveOErroComARecuperacao_ESegueReservado()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        using var reserva = c.Servico.Reservar()!;
        c.Conclusao.FalhaNaMontagem = new InvalidOperationException("motor recusou");
        var cfg = c.Config with { Ocr = false };
        var r = await reserva.SalvarAsync([cfg.ParaMontar(CameraRoteirizada.QuadroBgra(40, 30))], cfg, TipoDeFonte.Camera);
        Assert.Null(r.Caminho);
        Assert.Empty(c.Notificador.Salvos);
        var pasta = Assert.Single(Directory.GetDirectories(Reserva, "Lote recuperado *"));
        Assert.Contains(pasta, r.Erro);
        Assert.Equal(Assert.Single(c.Notificador.Erros), r.Erro);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Testando, c.Servico.Estado);
    }

    [Fact]
    public async Task Lote_GiroFixo_VaiParaAsPaginasDoLote()
    {
        var c = CriarLote(x => x.Config = x.Config with { Giro = GiroDaPagina.Esquerda });
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        await c.Servico.AcionarAsync();
        var p = Assert.Single(Assert.Single(c.Conclusao.Montagens));
        Assert.Equal(270, p.Opcoes.Rotacao);
        Assert.False(p.OrientacaoAutomatica);
    }

    [Fact]
    public async Task ModoLote_ComScanner_FazADigitalizacaoNormal()
    {
        var c = Criar(x =>
        {
            x.Catalogo.Dispositivos.Add(CatalogoFake.Scan());
            x.Config = x.Config with { Clique = ComportamentoDoClique.Lote };
        });
        await c.Servico.AcionarAsync();
        Assert.Single(c.Notificador.Salvos);
        Assert.False(c.Servico.LoteAtivo);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    // ---------------------------------------------------------------- reentrada

    [Fact]
    public async Task CliqueDuranteDigitalizacao_AvisaEmAndamento_ENaoAbreOutraCamera()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        var seg = new TaskCompletionSource();
        c.Catalogo.SeguraAbertura = seg;
        var primeiro = c.Servico.AcionarAsync();
        Assert.Equal(EstadoDaDigitalizacaoRapida.Digitalizando, c.Servico.Estado);
        await c.Servico.AcionarAsync();
        await c.Servico.DigitalizarUmaVezAsync();
        Assert.Equal(2, c.Notificador.Avisos.Count(a => a == ServicoDigitalizacaoRapida.MensagemEmAndamento));
        c.Catalogo.SeguraAbertura = null;
        seg.SetResult();
        await primeiro;
        Assert.Single(c.Catalogo.Abertas);
        Assert.Single(c.Notificador.Salvos);
        // livre de novo: o próximo clique funciona
        await c.Servico.AcionarAsync();
        Assert.Equal(2, c.Notificador.Salvos.Count());
    }

    // ---------------------------------------------------------------- erros

    [Fact]
    public async Task SemAparelho_NotificaErroPtBr()
    {
        var c = Criar();
        await c.Servico.AcionarAsync();
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemSemAparelho, Assert.Single(c.Notificador.Erros));
        Assert.Empty(c.Notificador.Salvos);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    [Fact]
    public async Task AparelhoEscolhidoDesconectado_NaoUsaOutro_EAvisa()
    {
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); x.Config = x.Config with { DispositivoId = "scan-sumiu" }; });
        await c.Servico.AcionarAsync();
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemAparelhoEscolhidoAusente, Assert.Single(c.Notificador.Erros));
        Assert.Empty(c.Catalogo.Abertas);
    }

    [Theory]
    [InlineData(0xC00D3704u, "outro programa")]           // câmera ocupada (Teams/Zoom)
    [InlineData(0x80070005u, "Privacidade e segurança")]  // privacidade bloqueou
    public async Task CameraOcupadaOuBloqueada_MensagemPtBr(uint hr, string trecho)
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        c.Catalogo.FalhaAoAbrir = new COMException("cru", unchecked((int)hr));
        await c.Servico.AcionarAsync();
        var erro = Assert.Single(c.Notificador.Erros);
        Assert.Contains(trecho, erro);
        Assert.DoesNotContain("cru", erro);
    }

    [Fact]
    public async Task ScannerOffline_MensagemPtBr()
    {
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()); });
        c.Catalogo.Fabricas["scan-1"] = () => new ScannerRoteirizado(CatalogoFake.Scan())
        {
            Falha = TradutorDeErrosDeDigitalizacao.DeCodigo(0x80210005, TipoDeFonte.Scanner),
        };
        await c.Servico.AcionarAsync();
        Assert.Contains("não está respondendo", Assert.Single(c.Notificador.Erros));
        Assert.True(c.Catalogo.UltimoScanner.Liberada);
    }

    [Fact]
    public async Task FalhaCruaNaMontagem_FraseDoProduto_ENaoTextoTecnico()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        c.Conclusao.FalhaNaMontagem = new InvalidOperationException("stack trace feio");
        await c.Servico.AcionarAsync();
        var erro = Assert.Single(c.Notificador.Erros);
        Assert.DoesNotContain("feio", erro);
        Assert.Empty(c.Notificador.Salvos);
    }

    // ---------------------------------------------------------------- pasta de reserva

    [Fact]
    public async Task PastaEscolhidaNaoExiste_SalvaNaReserva_EAvisa_SemRecriarAEscolhida()
    {
        var sumida = Path.Combine(_raiz, "PendriveTirado", "Scans");
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); x.Config = x.Config with { Pasta = sumida }; });
        await c.Servico.AcionarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.StartsWith(Reserva, e.Texto);
        Assert.True(File.Exists(e.Texto));
        Assert.Contains("a pasta não existe", e.Aviso);
        Assert.Contains(Reserva, e.Aviso);
        Assert.False(Directory.Exists(sumida));
    }

    [Fact]
    public async Task PastaSomenteLeitura_SalvaNaReserva_EAvisaSemPermissao()
    {
        var fs = new SistemaDeArquivosFake();
        var travada = @"C:\Travada";
        fs.Pastas.Add(travada);
        fs.SoLeitura.Add(travada);
        var c = Criar(x => { x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()); x.Config = x.Config with { Pasta = travada }; }, fs);
        await c.Servico.AcionarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.Equal(Path.Combine(Reserva, "Digitalização 2026-12-04 14h32.pdf"), e.Texto);
        Assert.True(fs.Arquivos.ContainsKey(e.Texto));
        Assert.Contains("sem permissão de gravação", e.Aviso);
    }

    [Fact]
    public async Task ReservaTambemTravada_UsaOTemporario_ESoFalhaSeNadaAceitar()
    {
        var fs = new SistemaDeArquivosFake();
        fs.SoLeitura.Add(Padrao);
        fs.SoLeitura.Add(Reserva);
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()), fs);
        await c.Servico.AcionarAsync();
        Assert.StartsWith(Path.Combine(_raiz, "Temp"), Assert.Single(c.Notificador.Salvos));

        fs.SoLeitura.Add(Path.Combine(_raiz, "Temp"));
        fs.Arquivos.Clear();
        await c.Servico.AcionarAsync();
        Assert.Contains("Não foi possível salvar a digitalização", Assert.Single(c.Notificador.Erros));
    }

    // ---------------------------------------------------------------- lote

    private Cenario CriarLote(Action<Cenario>? ajustar = null) => Criar(x =>
    {
        x.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        x.Config = x.Config with { Clique = ComportamentoDoClique.Lote };
        ajustar?.Invoke(x);
    });

    private static void Quadros(Cenario c, Func<int, byte[]> quadro, int n)
    {
        var cam = c.Catalogo.UltimaCamera;
        for (int i = 0; i < n; i++)
        {
            c.Relogio.Decorrido += TimeSpan.FromMilliseconds(66);
            cam.Receptor?.Invoke(quadro(i), QuadrosSinteticos.L, QuadrosSinteticos.A); // câmera já desligada (falha da foto): quadro não chega
        }
    }

    private static async Task CenaParada(Cenario c, int semente, int esperadas)
    {
        // Entrega quadros parados até a foto entrar (a foto roda fora da thread do quadro).
        var r = new Random(semente);
        for (int i = 0; i < 60 && c.Servico.PaginasNoLote < esperadas; i++)
        {
            Quadros(c, _ => QuadrosSinteticos.Cena(semente, 1, r), 1);
            await Task.Delay(2);
        }
        await Esperar(() => c.Servico.PaginasNoLote >= esperadas, $"{esperadas} página(s) no lote");
    }

    [Fact]
    public async Task Lote_PrimeiroCliqueLigaACamera_CapturaSozinho_SegundoCliqueSalvaUmPdf()
    {
        var c = CriarLote();
        var estados = new List<EstadoDaDigitalizacaoRapida>();
        c.Servico.EstadoMudou += () => { lock (estados) estados.Add(c.Servico.Estado); };

        await c.Servico.AcionarAsync();
        Assert.True(c.Servico.LoteAtivo);
        Assert.Equal(EstadoDaDigitalizacaoRapida.LoteAtivo, c.Servico.Estado);
        var cam = c.Catalogo.UltimaCamera;
        Assert.True(cam.PreviaLigada);
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemLoteIniciado, c.Notificador.Avisos);

        await CenaParada(c, 1, 1);
        Quadros(c, QuadrosSinteticos.Movimento, 8);
        await CenaParada(c, 2, 2);
        Quadros(c, QuadrosSinteticos.Movimento, 8);
        await CenaParada(c, 3, 3);
        Assert.Equal(3, cam.Fotos);
        Assert.Equal(3, c.Processamento.Compactacoes); // cada foto guardada compactada

        await c.Servico.AcionarAsync(); // 2º clique
        Assert.False(c.Servico.LoteAtivo);
        Assert.True(cam.Liberada);
        Assert.Equal(3, Assert.Single(c.Conclusao.Montagens).Count);
        Assert.Single(c.Notificador.Salvos);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
        lock (estados) Assert.Contains(EstadoDaDigitalizacaoRapida.Salvando, estados);
    }

    [Fact]
    public async Task Lote_MesmaFolhaParada_NaoCapturaDuasVezes()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        var r = new Random(9);
        Quadros(c, _ => QuadrosSinteticos.Cena(1, 1, r), 150);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        Quadros(c, _ => QuadrosSinteticos.Cena(1, 1, r), 150); // mesma folha devolvida
        await Task.Delay(50);
        Assert.Equal(1, c.Servico.PaginasNoLote);
        Assert.Equal(1, c.Catalogo.UltimaCamera.Fotos);
        await c.Servico.FinalizarLoteAsync();
    }

    [Fact]
    public async Task Lote_Cancelar_DescartaAsPaginas_ELiberaACamera()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        await c.Servico.CancelarLoteAsync();
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
        Assert.Empty(c.Conclusao.Montagens);
        Assert.Empty(c.Notificador.Salvos);
        Assert.Contains("Lote cancelado — 1 página descartada.", c.Notificador.Avisos);
        Assert.False(c.Servico.LoteAtivo);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    [Fact]
    public async Task Lote_CancelarComFotoEmCurso_CancelaAFoto()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        c.Catalogo.UltimaCamera.BloquearFoto = true;
        var r = new Random(1);
        Quadros(c, _ => QuadrosSinteticos.Cena(1, 1, r), 20);
        await Esperar(() => c.Catalogo.UltimaCamera.Fotos == 1, "foto em curso");
        await c.Servico.CancelarLoteAsync();
        Assert.Equal(0, c.Servico.PaginasNoLote);
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
    }

    [Fact]
    public async Task Lote_SemFolhaNovaPor5Minutos_FinalizaSozinho_ESalva()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        await Esperar(() => c.Relogio.Pendentes(ServicoDigitalizacaoRapida.TempoDeInatividadeDoLote) == 1, "prazo de inatividade armado");
        c.Relogio.Vencer(ServicoDigitalizacaoRapida.TempoDeInatividadeDoLote);
        await Esperar(() => c.Notificador.Salvos.Any(), "lote salvo por inatividade");
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemLoteInativo, e.Aviso);
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
        await Esperar(() => c.Servico.Estado == EstadoDaDigitalizacaoRapida.Ocioso, "ocioso");
    }

    [Fact]
    public async Task Lote_InatividadeSemNenhumaPagina_SoDesligaACamera()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        c.Relogio.Vencer(ServicoDigitalizacaoRapida.TempoDeInatividadeDoLote);
        await Esperar(() => !c.Servico.LoteAtivo && c.Servico.Estado == EstadoDaDigitalizacaoRapida.Ocioso, "lote encerrado");
        Assert.Empty(c.Conclusao.Montagens);
        Assert.Contains("Lote encerrado: nenhuma folha em 5 minutos.", c.Notificador.Avisos);
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
    }

    [Fact]
    public async Task Lote_CadaPaginaReiniciaOPrazoDeInatividade()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        await CenaParada(c, 2, 2);
        // só o prazo da última página continua pendente (os anteriores foram cancelados)
        await Esperar(() => c.Relogio.Pendentes(ServicoDigitalizacaoRapida.TempoDeInatividadeDoLote) == 1, "um prazo só");
        await c.Servico.FinalizarLoteAsync();
    }

    [Fact]
    public async Task Lote_CameraFalhaNoMeio_SalvaAsPaginasAntesDeAvisarOErro()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        await CenaParada(c, 2, 2);
        c.Catalogo.UltimaCamera.Falhar(TradutorDeErrosDeDigitalizacao.DeCodigo(0xC00DABE0, TipoDeFonte.Camera)); // desconectada
        await Esperar(() => c.Notificador.Erros.Any(), "erro avisado");
        var eventos = c.Notificador.Copia();
        int iSalva = eventos.FindIndex(e => e.Tipo == "salva");
        int iErro = eventos.FindIndex(e => e.Tipo == "erro");
        Assert.True(iSalva >= 0 && iSalva < iErro, "as páginas têm de ser salvas ANTES do aviso de erro");
        Assert.Equal(2, Assert.Single(c.Conclusao.Montagens).Count);
        Assert.Contains("não foi encontrada", eventos[iErro].Texto);
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
    }

    [Fact]
    public async Task Lote_FotoFalha_TambemSalvaOQueJaTinha()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        c.Catalogo.UltimaCamera.FalhaNaFoto = TradutorDeErrosDeDigitalizacao.DeCodigo(0x800705B4, TipoDeFonte.Camera);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        var r = new Random(2);
        for (int i = 0; i < 60 && !c.Notificador.Erros.Any(); i++)
        {
            Quadros(c, _ => QuadrosSinteticos.Cena(2, 1, r), 1);
            await Task.Delay(2);
        }
        await Esperar(() => c.Notificador.Erros.Any(), "erro avisado");
        Assert.Single(c.Notificador.Salvos);
        Assert.Contains("parou de responder", Assert.Single(c.Notificador.Erros));
    }

    [Fact]
    public async Task Lote_FinalizarSemPaginas_AvisaESoDesliga()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await c.Servico.AcionarAsync();
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemLoteVazio, c.Notificador.Avisos);
        Assert.Empty(c.Conclusao.Montagens);
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
    }

    [Fact]
    public async Task Lote_FalhaAoLigarAPrevia_LiberaACamera_EAvisa()
    {
        var c = CriarLote();
        c.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam())
        {
            FalhaAoIniciarPrevia = TradutorDeErrosDeDigitalizacao.DeCodigo(0xC00D3704, TipoDeFonte.Camera),
        };
        await c.Servico.AcionarAsync();
        Assert.Contains("outro programa", Assert.Single(c.Notificador.Erros));
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
        Assert.False(c.Servico.LoteAtivo);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    [Fact]
    public async Task Encerrar_ComLoteAberto_SalvaSemOcrAntesDeSair_ELiberaACamera()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        await c.Servico.EncerrarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.StartsWith(ServicoDigitalizacaoRapida.MensagemLoteAoSair, e.Aviso);
        // I9: na saída o OCR fica de fora (não cabe no prazo de saída) e o aviso diz isso.
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemOcrPuladoAoSair, e.Aviso);
        Assert.Equal(0, c.Conclusao.Ocrs);
        Assert.Equal([false], c.Conclusao.Orientacoes); // nem a orientação (4 passadas de OCR) cabe no prazo de saída
        Assert.True(c.Catalogo.UltimaCamera.Liberada);
    }

    // S1 (revisão final, I2): "Sair" cancelado não pode deixar o motor mudo. Encerrado recusa (o processo está saindo),
    // mas Reabrir() — chamado quando a saída é cancelada — devolve o motor ao normal.
    [Fact]
    public async Task Encerrar_DepoisReabrir_VoltaAAtenderOClique()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        await c.Servico.EncerrarAsync();
        c.Servico.Reabrir();
        await c.Servico.AcionarAsync();
        Assert.Single(c.Catalogo.Abertas);
        Assert.Single(c.Notificador.Salvos);
    }

    // S3 (revisão final, I3): Sair enquanto o lote ainda liga a câmera — o lote NÃO pode ficar ativo depois do
    // encerramento, e a câmera tem de ser liberada.
    [Fact]
    public async Task Encerrar_DuranteALigacaoDoLote_NaoDeixaLoteAtivo_ELiberaACamera()
    {
        var c = CriarLote();
        var seg = new TaskCompletionSource();
        c.Catalogo.SeguraAbertura = seg;
        var inicio = c.Servico.AcionarAsync();
        var encerrar = c.Servico.EncerrarAsync();
        c.Catalogo.SeguraAbertura = null;
        seg.SetResult();
        await inicio;
        await encerrar;
        Assert.False(c.Servico.LoteAtivo);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
        Assert.True(c.Catalogo.UltimaCamera.Liberada, "a câmera ficou acesa depois do encerramento");
    }

    // S2 (revisão final, I4): a montagem do lote falha — as páginas capturadas NÃO podem sumir: vão como imagens para
    // uma pasta de recuperação e o erro diz onde estão.
    [Fact]
    public async Task Lote_MontagemFalha_GuardaAsPaginasComoImagens_EAvisaOnde()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        await CenaParada(c, 2, 2);
        c.Conclusao.FalhaNaMontagem = new InvalidOperationException("sem memória");
        await c.Servico.AcionarAsync(); // 2º clique: finaliza
        var erro = Assert.Single(c.Notificador.Erros);
        Assert.DoesNotContain("sem memória", erro);
        var pastas = Directory.GetDirectories(Reserva, "Lote recuperado *");
        var pasta = Assert.Single(pastas);
        Assert.Contains(pasta, erro);
        Assert.Contains("2 páginas", erro);
        var imagens = Directory.GetFiles(pasta).Select(Path.GetFileName).OrderBy(n => n).ToList();
        Assert.Equal(["pagina-001.bmp", "pagina-002.bmp"], imagens); // a câmera falsa entrega BGRA cru → BMP
        Assert.Equal((byte)'B', File.ReadAllBytes(Path.Combine(pasta, "pagina-001.bmp"))[0]);
        Assert.Equal(0, c.Servico.PaginasNoLote);
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
    }

    [Fact]
    public async Task UmClique_MontagemFalha_TambemGuardaAPagina()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()));
        c.Conclusao.FalhaNaMontagem = new InvalidOperationException("motor recusou");
        await c.Servico.AcionarAsync();
        var pasta = Assert.Single(Directory.GetDirectories(Reserva, "Lote recuperado *"));
        Assert.Single(Directory.GetFiles(pasta, "pagina-001.png")); // scanner falso entrega PNG: grava como veio
        Assert.Contains(pasta, Assert.Single(c.Notificador.Erros));
    }

    // Revisão M4: uma OperationCanceledException perdida (sem ninguém ter cancelado) é falha da montagem — a página vai
    // para a reserva como imagem; não pode escapar como "cancelado" e sumir com o lote.
    [Fact]
    public async Task UmClique_MontagemLancaCanceladoSemCancelamento_GuardaAPagina()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()));
        c.Conclusao.FalhaNaMontagem = new OperationCanceledException();
        await c.Servico.AcionarAsync();
        var pasta = Assert.Single(Directory.GetDirectories(Reserva, "Lote recuperado *"));
        Assert.Single(Directory.GetFiles(pasta, "pagina-001.png"));
        Assert.Contains(pasta, Assert.Single(c.Notificador.Erros));
    }

    // S4 (revisão final, I5): o motor de OCR real NÃO lança quando todas as páginas falham — conta as falhas e devolve o
    // mesmo PDF. O fake agora espelha isso, e o aviso tem de aparecer.
    [Fact]
    public async Task UmClique_OcrFalhaEmTodasAsPaginasSemLancar_SalvaEAvisa()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Cam()));
        c.Conclusao.TodasAsPaginasDoOcrFalham = true;
        await c.Servico.AcionarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.Equal(ServicoDigitalizacaoRapida.MensagemOcrFalhou, e.Aviso);
    }

    [Fact]
    public async Task UmClique_OcrParcial_NaoAvisaFalhaTotal()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()));
        c.Config = c.Config with { DispositivoId = "scan-1", Origem = OrigemDoScanner.Alimentador };
        c.Conclusao.FalhasParciaisNoOcr = 1; // 1 de 3 falhou, 2 ganharam texto
        await c.Servico.AcionarAsync();
        var e = c.Notificador.Copia().Single(x => x.Tipo == "salva");
        Assert.Null(e.Aviso);
    }

    // I9: a saída tem prazo. Uma montagem que não termina a tempo não pode levar as páginas junto: elas vão como imagens.
    [Fact]
    public async Task Encerrar_MontagemNaoTerminaNoPrazo_GuardaAsPaginasComoImagens()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        var trava = new ManualResetEventSlim();
        c.Conclusao.AoMontar = () => trava.Wait(10_000);
        var encerrar = c.Servico.EncerrarAsync();
        await Esperar(() => c.Relogio.Pendentes(ServicoDigitalizacaoRapida.PrazoParaSalvarAoSair) == 1, "prazo de saída armado");
        c.Relogio.Vencer(ServicoDigitalizacaoRapida.PrazoParaSalvarAoSair);
        await encerrar.WaitAsync(TimeSpan.FromSeconds(5));
        var pasta = Assert.Single(Directory.GetDirectories(Reserva, "Lote recuperado *"));
        Assert.Single(Directory.GetFiles(pasta));
        Assert.Contains(c.Notificador.Erros, x => x.Contains(pasta));
        trava.Set();
    }

    // Revisão I4: a montagem (com as 4 passadas de orientação por página) recebe um token de verdade — quando a saída
    // estoura o prazo e as páginas já foram como imagens, ela é cancelada em vez de seguir queimando CPU.
    [Fact]
    public async Task Encerrar_MontagemNaoTerminaNoPrazo_CancelaAMontagemAtrasada()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        bool cancelada = false;
        c.Conclusao.AoMontarComToken = ct => cancelada = ct.WaitHandle.WaitOne(10_000);
        var encerrar = c.Servico.EncerrarAsync();
        await Esperar(() => c.Relogio.Pendentes(ServicoDigitalizacaoRapida.PrazoParaSalvarAoSair) == 1, "prazo de saída armado");
        c.Relogio.Vencer(ServicoDigitalizacaoRapida.PrazoParaSalvarAoSair);
        await encerrar.WaitAsync(TimeSpan.FromSeconds(5));
        await Esperar(() => cancelada, "montagem atrasada cancelada");
        Assert.Single(Directory.GetDirectories(Reserva, "Lote recuperado *")); // as páginas foram salvas antes
    }

    // I11: um scanner travado (WIA que ignora o cancelamento) não pode prender o motor em "Digitalizando" para sempre.
    [Fact]
    public async Task UmClique_ScannerNaoResponde_EstouraOPrazo_AvisaEVoltaAOcioso()
    {
        var c = Criar(x => x.Catalogo.Dispositivos.Add(CatalogoFake.Scan()));
        ScannerRoteirizado? sc = null;
        c.Catalogo.Fabricas["scan-1"] = () => sc = new ScannerRoteirizado(CatalogoFake.Scan()) { Travar = true };
        var clique = c.Servico.AcionarAsync();
        await Esperar(() => c.Relogio.Pendentes(ServicoDigitalizacaoRapida.PrazoDoScanner) == 1, "prazo do scanner armado");
        c.Relogio.Vencer(ServicoDigitalizacaoRapida.PrazoDoScanner);
        await clique.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("não respondeu", Assert.Single(c.Notificador.Erros));
        Assert.Equal(EstadoDaDigitalizacaoRapida.Ocioso, c.Servico.Estado);
        // o aparelho é liberado quando a chamada travada enfim voltar (nunca no meio dela)
        Assert.False(sc!.Liberada);
        sc.Destravar();
        await Esperar(() => sc.Liberada, "scanner liberado depois de destravar");
    }

    // Minor 22: um lote esquecido com a cena "trocando" não pode crescer sem limite.
    [Fact]
    public async Task Lote_AtingeOTetoDePaginas_FinalizaSozinho()
    {
        var c = CriarLote();
        c.Servico.TetoDePaginasDoLote = 2;
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        Quadros(c, QuadrosSinteticos.Movimento, 6);
        var cam = c.Catalogo.UltimaCamera;
        var r = new Random(2);
        for (int i = 0; i < 60 && !c.Notificador.Salvos.Any(); i++)
        {
            c.Relogio.Decorrido += TimeSpan.FromMilliseconds(66);
            cam.Receptor?.Invoke(QuadrosSinteticos.Cena(2, 1, r), QuadrosSinteticos.L, QuadrosSinteticos.A);
            await Task.Delay(2);
        }
        await Esperar(() => c.Notificador.Salvos.Any(), "lote salvo ao atingir o teto");
        Assert.Equal(2, Assert.Single(c.Conclusao.Montagens).Count);
        Assert.True(cam.Liberada);
        Assert.Contains("2 páginas", c.Notificador.Copia().Single(x => x.Tipo == "salva").Aviso);
        await Esperar(() => c.Servico.Estado == EstadoDaDigitalizacaoRapida.Ocioso, "ocioso");
    }

    [Fact]
    public async Task Lote_CliqueEnquantoSalva_AvisaEmAndamento()
    {
        var c = CriarLote();
        await c.Servico.AcionarAsync();
        await CenaParada(c, 1, 1);
        var trava = new ManualResetEventSlim();
        c.Conclusao.AoMontar = () => trava.Wait(5000);
        var fim = c.Servico.AcionarAsync();
        await Esperar(() => c.Servico.Estado == EstadoDaDigitalizacaoRapida.Salvando, "salvando");
        await c.Servico.AcionarAsync();
        Assert.Contains(ServicoDigitalizacaoRapida.MensagemEmAndamento, c.Notificador.Avisos);
        trava.Set();
        await fim;
        Assert.Single(c.Notificador.Salvos);
    }
}
