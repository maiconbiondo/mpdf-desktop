using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests.Digitalizacao;

// Digitalizar (Tarefa 4): sondas de render do diálogo (STA, janela fora da tela, fakes — NUNCA a câmera real; os
// quadros são sintéticos, FolhaSintetica). Conferem o painel de cada estado, que tudo cabe numa área útil de 768 px
// sem rolar a coluna de opções, e os dois temas. PNG só com MPDF_DIGITALIZAR_SHOTS=<pasta>.
public sealed class DialogoDigitalizarTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mpdf-dig-ui-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Montagem
    {
        public CatalogoFake Catalogo { get; } = new();
        public ConclusaoFake Conclusao { get; } = new();
        public List<string> Confirmacoes { get; } = [];
        public bool Responder { get; set; } = true;
    }

    private DialogoDigitalizar Criar(Montagem m, string tema, IProcessamentoDaDigitalizacao? proc = null)
    {
        var vm = new DigitalizarViewModel(m.Catalogo, new AppConfig(_dir), new PintorDePrevia(Dispatcher.CurrentDispatcher),
            confirmar: s => { m.Confirmacoes.Add(s); return m.Responder; },
            processamento: proc ?? ProcessamentoPadrao.Instancia,
            montar: m.Conclusao.Montar, ocr: m.Conclusao.Ocr,
            agora: () => new DateTime(2026, 12, 4, 14, 32, 0), registrarFalha: _ => { });
        var d = new DialogoDigitalizar(vm, iniciarAoCarregar: false);
        d.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml"),
        });
        d.MaxHeight = 752; // área útil de 768 px − 16 (o clamp do próprio diálogo)
        if (d.Height > d.MaxHeight) d.Height = d.MaxHeight;
        d.WindowStartupLocation = WindowStartupLocation.Manual;
        d.Left = -10000; d.Top = -10000;
        d.ShowActivated = false;
        d.Show();
        return d;
    }

    private static PaginaCapturada FotoDeFolha(int semente = 0, bool semFolha = false)
    {
        if (semFolha)
        {
            using var fundo = FolhaSintetica.Fundo(1600, 1200, semente + 3);
            return FolhaSintetica.ComoCaptura(fundo);
        }
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: semente % 2 == 0, blocoPreto: true);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 1600, 1200, graus: 4 + semente);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    // ---------------------------------------------------------------- sondas

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_SemAparelho_EstadoVazio(string tema) => Sta(() =>
    {
        var m = new Montagem();
        var d = Criar(m, tema);
        Bombear(d.ViewModel.IniciarAsync());
        Assert.Equal(EstadoDoDigitalizar.SemDispositivo, d.ViewModel.Estado);
        SoEsteVisivel(d, d.PainelVazio);
        Assert.True(d.BtnProcurar.IsVisible);
        Assert.False(d.CabecalhoResolucao.IsVisible); // sem aparelho não há resolução a mostrar
        Assert.False(d.BtnConcluir.IsEnabled);
        ConferirLayout(d);
        Salvar(d, $"digitalizar-vazio-{tema.ToLowerInvariant()}");
    });

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_CameraAoVivo_ComQuadroSintetico(string tema) => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam("cam-1", "CZUR Shine (sintética)"));
        m.Catalogo.Dispositivos.Add(CatalogoFake.Scan());
        var d = Criar(m, tema);
        Bombear(d.ViewModel.IniciarAsync());
        Assert.Equal(EstadoDoDigitalizar.Camera, d.ViewModel.Estado);
        var cam = m.Catalogo.UltimaCamera;
        Assert.NotNull(cam.Receptor);

        var quadro = FotoDeFolha();
        cam.Receptor!(quadro.Imagem, quadro.LarguraPx, quadro.AlturaPx); // como o Media Foundation faria
        Escoar();
        var bmp = Assert.IsType<WriteableBitmap>(d.ImgPrevia.Source);
        Assert.Equal(1600, bmp.PixelWidth);
        Assert.Equal(1, d.ViewModel.Pintor.Pintados);

        SoEsteVisivel(d, d.PainelCamera);
        Assert.True(d.BtnCapturar.IsVisible);
        Assert.True(d.LblResolucaoCamera.IsVisible); // câmera: dpi efetivo em vez das resoluções
        Assert.False(d.LstResolucao.IsVisible);
        Assert.False(d.BlocoOrigem.IsVisible);
        Assert.True(d.BlocoPapel.IsVisible);
        Assert.True(d.ChkOcr.IsChecked);
        Assert.Equal(2, d.CmbAparelho.Items.Count);
        Assert.NotNull(d.CmbAparelho.Items.Groups);
        Assert.Equal(2, d.CmbAparelho.Items.Groups!.Count); // Câmeras / Scanners
        ConferirLayout(d);
        Salvar(d, $"digitalizar-camera-{tema.ToLowerInvariant()}");
    });

    [Theory]
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_DepoisDaCaptura_CantosSobreAOriginal_EResultado(string tema) => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        var d = Criar(m, tema);
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        Escoar();

        Assert.Equal(EstadoDoDigitalizar.Pagina, d.ViewModel.Estado);
        SoEsteVisivel(d, d.PainelPagina);
        Assert.True(d.BlocoOriginal.IsVisible);
        Assert.Equal(4, d.Editor.Cantos!.Count);
        Assert.NotNull(d.ImgResultado.Source);
        // as 4 alças caem dentro do editor (a folha está inteira na foto)
        foreach (var c in d.Editor.Cantos)
        {
            var p = d.Editor.ParaTela(c);
            Assert.True(p.X > 0 && p.Y > 0 && p.X < d.Editor.ActualWidth && p.Y < d.Editor.ActualHeight, $"alça fora: {p}");
        }
        Assert.False(d.AvisoBorda.IsVisible);
        Assert.True(d.AvisoResolucao.IsVisible); // ~100 dpi: o aviso de OCR aparece
        Assert.False(d.BtnAplicarRecorte.IsEnabled); // nada arrastado ainda
        Assert.Equal("Próxima página (Espaço)", d.LblVoltar.Text);

        d.ViewModel.Selecionada!.CantosEmEdicao = [.. d.Editor.Cantos.Select(c => new PontoDaFolha(c.X + 5, c.Y))];
        Escoar();
        Assert.True(d.BtnAplicarRecorte.IsEnabled);
        Assert.Equal(d.ViewModel.Selecionada.CantosEmEdicao, d.Editor.Cantos); // o editor segue a página
        Assert.True(d.BtnRefazer.IsVisible);
        Assert.True(d.BtnRefazer.IsEnabled);
        // v2.21.0: tamanho estimado da página e a seção "Qualidade da imagem" (Aplicar só aparece quando a página difere).
        Bombear(d.ViewModel.Estimativas); // revisão I3: estimado em segundo plano, depois de a página aparecer
        Assert.True(d.LblTamanhoPagina.IsVisible);
        Assert.Matches(@"^≈ \d+ KB por página no PDF$", d.LblTamanhoPagina.Text);
        // Revisão M1: o leitor de tela ouve o VALOR (o nome vem do texto), não um rótulo fixo.
        Assert.Equal(d.LblTamanhoPagina.Text,
            System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(d.LblTamanhoPagina).GetName());
        Assert.False(d.BtnAplicarQualidade.IsVisible);
        Assert.False(d.TglQualidade.IsChecked); // opções no padrão: seção recolhida
        AbrirQualidade(d);
        foreach (var c in new[] { d.CmbResolucaoFinal, d.CmbCompressao, d.CmbRealce, d.CmbNitidez })
        {
            Assert.True(c.IsVisible, c.Name);
            Assert.False(string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(c)), c.Name);
        }
        d.CmbCompressao.SelectedValue = CompressaoDaPagina.SemPerdas;
        Escoar();
        Assert.True(d.BtnAplicarQualidade.IsVisible);
        Assert.Equal("Aplicar à página 1", d.LblAplicarQualidade.Text);
        d.BtnAplicarQualidade.Focus();
        Assert.Same(d.BtnAplicarQualidade, System.Windows.Input.FocusManager.GetFocusedElement(d));
        Bombear(d.ViewModel.AplicarQualidadeAsync());
        Escoar();
        Assert.False(d.BtnAplicarQualidade.IsVisible);
        // Revisão M4: o botão some depois de aplicar, mas o foco volta ao seletor de compressão (não cai na janela).
        Assert.Same(d.CmbCompressao, System.Windows.Input.FocusManager.GetFocusedElement(d));
        Assert.Equal(CompressaoDaPagina.SemPerdas, d.ViewModel.Selecionada!.Qualidade.Compressao);
        Salvar(d, $"digitalizar-qualidade-{tema.ToLowerInvariant()}");
        d.TglQualidade.IsChecked = false; // aberta, a coluna pode rolar (o ScrollViewer existe para isso)
        Escoar();
        ConferirLayout(d);
        Salvar(d, $"digitalizar-cantos-{tema.ToLowerInvariant()}");
    });

    [Theory] // achado do aparelho real: "Refazer captura" junto das ações da página, nos dois temas e na largura mínima
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_RefazerCaptura_BotaoNaFaixa_ESubstituiAPagina(string tema) => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        var d = Criar(m, tema);
        d.Width = d.MinWidth; // a linha de ações tem de caber na largura mínima
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        Escoar();
        d.UpdateLayout();

        Assert.True(d.BtnRefazer.IsVisible);
        Assert.True(d.BtnRefazer.IsEnabled);
        Assert.Equal("Refazer a captura desta página", System.Windows.Automation.AutomationProperties.GetName(d.BtnRefazer));
        Assert.False(string.IsNullOrEmpty(d.BtnRefazer.ToolTip as string));
        Assert.Same(d.AcoesDaPagina, VisualTreeHelper.GetParent(d.BtnRefazer)); // junto de mover/girar/apagar
        // os 5 botões da faixa cabem na coluna deles (nada cortado à direita)
        var coluna = (FrameworkElement)d.AcoesDaPagina.Parent;
        d.AcoesDaPagina.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(d.AcoesDaPagina.DesiredSize.Width <= coluna.ActualWidth + 0.5,
            $"ações da página precisam {d.AcoesDaPagina.DesiredSize.Width}px, a coluna tem {coluna.ActualWidth}px");
        ConferirLayout(d);
        Salvar(d, $"digitalizar-refazer-{tema.ToLowerInvariant()}");

        // M9: ícone próprio (câmera com setas), não as setas do Girar ao lado
        var icone = Assert.IsType<TextBlock>(d.BtnRefazer.Content);
        Assert.Equal(mPdf.App.Icons.Ph.Glyph("camera-rotate"), icone.Text);

        // I2: Refazer abre a prévia ao vivo com a faixa "Refazendo a página 1" (nenhuma foto ainda)
        var antiga = d.ViewModel.Selecionada!;
        d.BtnRefazer.Command.Execute(null);
        Escoar();
        d.UpdateLayout();
        SoEsteVisivel(d, d.PainelCamera);
        Assert.True(d.FaixaRefazendoCamera.IsVisible);
        Assert.Equal(1, m.Catalogo.UltimaCamera.Fotos);
        ConferirLayout(d);
        Salvar(d, $"digitalizar-refazendo-{tema.ToLowerInvariant()}");

        // Esc desiste (a janela NÃO fecha pelo Cancelar) e volta à página original
        var esc = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(d), 0,
            System.Windows.Input.Key.Escape) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
        d.RaiseEvent(esc);
        Escoar();
        Assert.True(esc.Handled);
        Assert.True(d.IsVisible);
        Assert.Same(antiga, d.ViewModel.Selecionada);
        SoEsteVisivel(d, d.PainelPagina);

        // de novo, agora capturando: a página é substituída
        d.BtnRefazer.Command.Execute(null);
        Bombear(d.ViewModel.CapturarAsync());
        Escoar();
        Assert.Single(d.ViewModel.Paginas);
        Assert.NotSame(antiga, d.ViewModel.Selecionada);
        Assert.Same(d.ViewModel.Selecionada, d.ListaPaginas.SelectedItem);
        Assert.False(d.FaixaRefazendoCamera.IsVisible);
        SoEsteVisivel(d, d.PainelPagina);
    });

    [Theory] // revisão I1/M10: refazer pelo scanner mostra a faixa com a instrução e, depois, o aviso das folhas a mais
    [InlineData("Claro")]
    [InlineData("Escuro")]
    public void Render_RefazerNoScanner_FaixaEAviso(string tema) => Sta(() =>
    {
        var m = new Montagem();
        var scan = CatalogoFake.Scan();
        m.Catalogo.Dispositivos.Add(scan);
        m.Catalogo.Fabricas[scan.Id] = () => new ScannerRoteirizado(scan)
        {
            Capacidades = new([
                new(OrigemDoScanner.Vidro, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
                new(OrigemDoScanner.Alimentador, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
            ]),
            IgnorarMaximoDePaginas = true,
        };
        var d = Criar(m, tema);
        d.Width = d.MinWidth;
        Bombear(d.ViewModel.IniciarAsync());
        d.ViewModel.Origem = OrigemDoScanner.Alimentador;
        Bombear(d.ViewModel.DigitalizarAsync());
        d.ViewModel.MostrarPagina(d.ViewModel.Paginas[1]);
        d.BtnRefazer.Command.Execute(null);
        Escoar();
        d.UpdateLayout();
        SoEsteVisivel(d, d.PainelScanner);
        Assert.True(d.FaixaRefazendoScanner.IsVisible);
        Assert.False(d.DicaScanner.IsVisible); // "todas as folhas entram de uma vez" contradiria a faixa
        ConferirLayout(d);
        Salvar(d, $"digitalizar-refazendo-scanner-{tema.ToLowerInvariant()}");

        Bombear(d.ViewModel.DigitalizarAsync());
        Escoar();
        d.UpdateLayout();
        SoEsteVisivel(d, d.PainelPagina);
        Assert.True(d.AvisoRefazer.IsVisible);
        Assert.Contains("só a primeira", d.LblAvisoRefazer.Text);
        ConferirLayout(d);
        Salvar(d, $"digitalizar-refazer-aviso-{tema.ToLowerInvariant()}");
    });

    // v2.21.0: qualidade lembrada diferente do padrão = a seção abre sozinha, com os valores lembrados.
    [Fact]
    public void QualidadeLembrada_ForaDoPadrao_AbreASecao() => Sta(() =>
    {
        new AppConfig(_dir).DigitalizacaoManual = new OpcoesDigitalizacaoManual(Resolucao: 300, Compressao: "Alta");
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var d = Criar(m, "Claro");
        try
        {
            Bombear(d.ViewModel.IniciarAsync());
            Escoar();
            Assert.True(d.TglQualidade.IsChecked);
            Assert.True(d.CmbResolucaoFinal.IsVisible);
            Assert.Equal(300, d.CmbResolucaoFinal.SelectedValue);
            Assert.Equal(CompressaoDaPagina.Alta, d.CmbCompressao.SelectedValue);
        }
        finally { d.Close(); }
    });

    // Padrão novo (Alta / Suave / Suave): quem escolheu os valores ANTIGOS (Normal / Nenhuma / Normal) está fora do
    // padrão agora — a seção abre sozinha e mostra a escolha dele; config sem os campos = padrão = seção recolhida.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Secao_AbreSozinha_SoForaDoPadraoNovo(bool escolhaAntiga) => Sta(() =>
    {
        new AppConfig(_dir).DigitalizacaoManual = escolhaAntiga
            ? new OpcoesDigitalizacaoManual(Realce: "Normal", Nitidez: "Nenhuma", Compressao: "Normal")
            : new OpcoesDigitalizacaoManual();
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var d = Criar(m, "Claro");
        try
        {
            Bombear(d.ViewModel.IniciarAsync());
            Escoar();
            Assert.Equal(escolhaAntiga, d.TglQualidade.IsChecked);
            Assert.Equal(escolhaAntiga ? RealceDaFolha.Normal : RealceDaFolha.Suave, d.ViewModel.Realce);
            Assert.Equal(escolhaAntiga ? CompressaoDaPagina.Normal : CompressaoDaPagina.Alta, d.ViewModel.Compressao);
        }
        finally { d.Close(); }
    });

    [Fact] // Tarefa 6 (achado da T5): o ícone do cabeçalho é a MESMA câmera do botão da barra, não "scan".
    public void Cabecalho_UsaOIconeDaCameraDaBarra() => Sta(() =>
    {
        var d = Criar(new Montagem(), "Claro");
        try { Assert.Equal(mPdf.App.Icons.Ph.Glyph("camera"), d.IconeDoCabecalho.Text); }
        finally { d.Close(); }
    });

    [Fact]
    public void Render_BordaNaoEncontrada_MostraOAviso() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha(semFolha: true);
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        Escoar();
        Assert.True(d.AvisoBorda.IsVisible);
        Assert.Contains("Borda da folha não encontrada", d.ViewModel.Selecionada!.AvisoBorda);
        ConferirLayout(d);
        Salvar(d, "digitalizar-sem-borda-claro");
    });

    [Fact]
    public void Render_FaixaCom5Paginas() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        int n = 0;
        var fotos = Enumerable.Range(0, 5).Select(i => FotoDeFolha(i)).ToArray();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => fotos[n++ % 5] };
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        for (int i = 0; i < 5; i++)
        {
            Bombear(d.ViewModel.CapturarAsync());
            d.ViewModel.VoltarAoAparelho();
        }
        d.ViewModel.Girar(d.ViewModel.Paginas[1]);
        d.ViewModel.MostrarPagina(d.ViewModel.Paginas[2]);
        Escoar();

        Assert.Equal(5, d.ListaPaginas.Items.Count);
        Assert.Equal("Concluir (5 páginas)", d.LblConcluir.Text);
        Assert.Equal("Página 3 de 5", d.LblFaixa.Text);
        Assert.True(d.AcoesDaPagina.IsEnabled);
        var scroll = AchaFilho<ScrollViewer>(d.ListaPaginas)!;
        Assert.True(scroll.ScrollableWidth <= 0.5, "as 5 miniaturas deveriam caber sem rolar");
        for (int i = 0; i < 5; i++)
        {
            var item = (ListBoxItem)d.ListaPaginas.ItemContainerGenerator.ContainerFromIndex(i);
            Assert.True(item.IsVisible);
            Assert.Equal($"Página {i + 1}", System.Windows.Automation.AutomationProperties.GetName(item));
        }
        ConferirLayout(d);
        Salvar(d, "digitalizar-faixa5-claro");
    });

    [Fact]
    public void Render_Progresso_AoConcluir_ComCancelar() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        m.Conclusao.BloquearMontagem = true;
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        var concluir = d.ViewModel.ConcluirAsync();
        var limite = DateTime.UtcNow.AddSeconds(10);
        // OCR ligado (padrão): cada página passa antes pela orientação; depois da última, "Montando o PDF…" (revisão M6)
        while (d.ViewModel.TextoDoProgresso != "Montando o PDF…" && DateTime.UtcNow < limite) Escoar();
        Escoar();

        SoEsteVisivel(d, d.PainelOcupado);
        Assert.Equal("Montando o PDF…", d.LblProgresso.Text);
        Assert.True(d.BtnCancelarOperacao.IsVisible);
        Assert.False(d.Barra.IsIndeterminate);
        Assert.Equal(1.0, d.Barra.Value, 3);
        Assert.False(d.BtnConcluir.IsEnabled);
        Assert.False(d.PainelOpcoes.IsEnabled);
        ConferirLayout(d);
        Salvar(d, "digitalizar-progresso-claro");

        d.ViewModel.CancelarOperacao();
        Bombear(concluir);
        Assert.Null(d.ViewModel.Resultado);
        Assert.True(d.BtnConcluir.IsEnabled);
    });

    [Fact]
    public void Render_Scanner_ComOrigensEResolucoes() => Sta(() =>
    {
        var m = new Montagem();
        var scan = CatalogoFake.Scan();
        m.Catalogo.Dispositivos.Add(scan);
        m.Catalogo.Fabricas[scan.Id] = () => new ScannerRoteirizado(scan)
        {
            Capacidades = new([
                new(OrigemDoScanner.Vidro, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300, 600]),
                new(OrigemDoScanner.Alimentador, [ModoDeCor.Colorido, ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
                new(OrigemDoScanner.AlimentadorFrenteEVerso, [ModoDeCor.TonsDeCinza, ModoDeCor.PretoEBranco], ModoDeCor.TonsDeCinza, 75, 600, [150, 200, 300]),
            ]),
        };
        var d = Criar(m, "Escuro");
        Bombear(d.ViewModel.IniciarAsync());
        d.ViewModel.Modo = ModoDeCor.PretoEBranco;
        Escoar();
        SoEsteVisivel(d, d.PainelScanner);
        Assert.True(d.BlocoOrigem.IsVisible);
        Assert.Equal(3, d.LstOrigem.Items.Count);
        Assert.True(d.LstResolucao.IsVisible);
        Assert.Equal(300, d.LstResolucao.SelectedItem);
        Assert.False(d.LblResolucaoCamera.IsVisible);
        Assert.False(d.BlocoPapel.IsVisible);
        Assert.True(d.BtnDigitalizar.IsVisible);
        ConferirLayout(d);
        Salvar(d, "digitalizar-scanner-escuro");
    });

    [Fact]
    public void Render_CameraDesconectada_MensagemETentarDeNovo() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        var cam = m.Catalogo.UltimaCamera;
        cam.Falhar(TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, TipoDeFonte.Camera));
        Escoar();
        Bombear(d.ViewModel.TrocaEmAndamento);
        Escoar();
        Assert.True(cam.Liberada);
        SoEsteVisivel(d, d.PainelErro);
        Assert.Contains("A câmera não foi encontrada", d.LblErro.Text);
        Assert.True(d.BtnTentarDeNovo.IsVisible);
        ConferirLayout(d);
        Salvar(d, "digitalizar-erro-claro");
    });

    // ---------------------------------------------------------------- janela: fechar e concluir

    [Fact]
    public void Fechar_ComPaginas_Pergunta_ERespostaNaoMantemAberto_ESimLiberaACamera() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        var cam = m.Catalogo.UltimaCamera;

        m.Responder = false;
        d.Close();
        Assert.True(d.IsVisible);
        Assert.Equal("Descartar 1 página digitalizada?", Assert.Single(m.Confirmacoes));
        Assert.False(cam.Liberada);

        m.Responder = true;
        d.Close();
        Escoar();
        Assert.False(d.IsVisible);
        Assert.True(cam.Liberada);
        Assert.Equal("cam-1", new AppConfig(_dir).DigitalizacaoManual.DispositivoId);
    });

    [Fact]
    public void Concluir_FechaAJanela_SemPerguntar_EDevolveOResultado() => Sta(() =>
    {
        var m = new Montagem();
        m.Catalogo.Dispositivos.Add(CatalogoFake.Cam());
        var foto = FotoDeFolha();
        m.Catalogo.Fabricas["cam-1"] = () => new CameraRoteirizada(CatalogoFake.Cam()) { Foto = () => foto };
        var d = Criar(m, "Claro");
        Bombear(d.ViewModel.IniciarAsync());
        Bombear(d.ViewModel.CapturarAsync());
        var r = d.ViewModel.ConcluirAsync();
        Bombear(r);
        Escoar();
        Assert.False(d.IsVisible);
        Assert.Empty(m.Confirmacoes);
        Assert.Equal("Digitalização 2026-12-04 14h32", r.Result!.NomeSugerido);
        Assert.True(m.Catalogo.UltimaCamera.Liberada);
    });

    // ---------------------------------------------------------------- utilitários

    private static void SoEsteVisivel(DialogoDigitalizar d, FrameworkElement painel)
    {
        FrameworkElement[] todos = [d.PainelVazio, d.PainelCamera, d.PainelScanner, d.PainelPagina, d.PainelOcupado, d.PainelErro, d.PainelInativo];
        foreach (var p in todos)
            Assert.True(ReferenceEquals(p, painel) == p.IsVisible, $"{p.Name}: IsVisible={p.IsVisible}");
    }

    /// Cabe numa área útil de 768 px: janela ≤ 752, coluna de opções sem rolar, rodapé inteiro dentro da janela.
    /// A seção "Qualidade da imagem" é recolhível (a coluna de opções não pode rolar): abre para os testes que a usam.
    private static void AbrirQualidade(DialogoDigitalizar d)
    {
        d.TglQualidade.IsChecked = true;
        Escoar();
    }

    private static void ConferirLayout(DialogoDigitalizar d)
    {
        d.UpdateLayout();
        Assert.True(d.ActualHeight <= 752.5, $"janela com {d.ActualHeight}px");
        Assert.True(d.OpcoesScroll.ScrollableHeight <= 0.5, $"coluna de opções rola {d.OpcoesScroll.ScrollableHeight}px");
        var root = (FrameworkElement)d.Content;
        foreach (var b in new FrameworkElement[] { d.BtnConcluir, d.BtnCancelar })
        {
            var p = b.TransformToAncestor(root).Transform(new Point(b.ActualWidth, b.ActualHeight));
            Assert.True(p.X <= root.ActualWidth + 0.5 && p.Y <= root.ActualHeight + 0.5, $"{b.Name} cortado em {p}");
        }
        Assert.True(d.ListaPaginas.ActualHeight >= 100, "faixa de páginas espremida");
    }

    private static void Salvar(DialogoDigitalizar d, string nome)
    {
        var root = (FrameworkElement)d.Content;
        int w = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right);
        int h = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        if (Environment.GetEnvironmentVariable("MPDF_DIGITALIZAR_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(dir, nome + ".png"));
        enc.Save(fs);
    }

    private static T? AchaFilho<T>(DependencyObject raiz) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(raiz); i++)
        {
            var c = VisualTreeHelper.GetChild(raiz, i);
            if (c is T t) return t;
            if (AchaFilho<T>(c) is { } r) return r;
        }
        return null;
    }

    /// Roda a fila do dispatcher até ficar ociosa (bindings, render do pintor, continuações).
    private static void Escoar() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    /// Espera uma tarefa do VM bombeando o dispatcher (as continuações voltam para esta thread STA).
    private static void Bombear(Task t)
    {
        var frame = new DispatcherFrame();
        t.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        var prazo = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Send, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        Dispatcher.PushFrame(frame);
        prazo.Stop();
        Assert.True(t.IsCompleted, "a tarefa do VM não terminou em 30 s");
        t.GetAwaiter().GetResult();
        Escoar();
    }

    private static void Sta(Action body)
    {
        Exception? erro = null;
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try { body(); }
            catch (Exception ex) { erro = ex; }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(90)), "thread STA não terminou em 90 s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
