using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;
using Xunit;

namespace mPdf.App.Tests;

/// "Ir para a página" na JANELA de produção (sondas STA): Ctrl+G, foco/seleção, digitação protegida da
/// rolagem, Enter/Esc/perda de foco, só dígitos, guarda das teclas do leitor, troca de aba, contagem que
/// muda, acessibilidade e o layout responsivo da barra (não pode sobrepor os grupos de botões).
public class IrParaPaginaJanelaTests
{
    private static void RunSta(Action scenario)
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try { scenario(); }
            catch (Exception ex) { threadEx = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        bool joined = thread.Join(TimeSpan.FromSeconds(60));
        Assert.True(joined, "thread STA não terminou dentro de 60s (possível deadlock/hang do WPF)");
        if (threadEx is not null) ExceptionDispatchInfo.Capture(threadEx).Throw();
    }

    private static void Pump(Func<bool> cond, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (!cond() && DateTime.UtcNow < end)
        {
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(10);
        }
    }

    private static void Drenar() => Pump(() => false, TimeSpan.FromMilliseconds(300));

    private static void Fechar(MainWindow? w)
    {
        // Sem perguntar: alguns cenários recarregam o documento (Session.Apply) e o deixam "modificado".
        w?.FecharDeVerdade(semPerguntar: true);
        try { PendingDisposals.WaitAll(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { /* já desligando */ }
        Dispatcher.CurrentDispatcher.InvokeShutdown();
    }

    private static DocumentViewModel Abrir30() =>
        new(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-30p.pdf")));

    /// Janela de produção com tokens (Application.Current == null nos testes) e um documento de 30 páginas.
    private static (MainWindow w, DocumentViewModel doc) JanelaCom30Paginas(double largura = 1400)
    {
        var w = new MainWindow();
        w.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/Tokens.Escuro.xaml", UriKind.Absolute) });
        w.WindowState = WindowState.Normal;
        w.Width = largura; w.Height = 800;
        var doc = Abrir30();
        w.ViewModel.Documents.Add(doc);
        w.ViewModel.SelectedDocument = doc;
        w.Show();
        w.Activate();
        w.UpdateLayout();
        Pump(() => doc.Pages[0].ImageSource is not null, TimeSpan.FromSeconds(20));
        Drenar();
        return (w, doc);
    }

    private static void Tecla(UIElement alvo, Key key, RoutedEvent? evento = null)
    {
        var src = PresentationSource.FromVisual(alvo)!;
        alvo.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, key) { RoutedEvent = evento ?? Keyboard.PreviewKeyDownEvent });
        alvo.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }

    private static TextBox FocarCampo(MainWindow w)
    {
        var campo = w.NavegadorPagina.Campo;
        campo.Focus();
        Pump(() => campo.IsKeyboardFocused, TimeSpan.FromSeconds(5));
        Assert.True(campo.IsKeyboardFocused, "o campo de página não recebeu o foco de teclado");
        return campo;
    }

    /// Simula o usuário digitando (TextInput passa pelo filtro de dígitos, como no teclado de verdade).
    private static void Digitar(TextBox campo, string texto)
    {
        foreach (char c in texto)
        {
            var composicao = new TextComposition(InputManager.Current, campo, c.ToString());
            var args = new TextCompositionEventArgs(Keyboard.PrimaryDevice, composicao) { RoutedEvent = UIElement.PreviewTextInputEvent };
            campo.RaiseEvent(args);
            if (args.Handled) continue; // filtro recusou
            campo.SelectedText = c.ToString();
            campo.CaretIndex = campo.SelectionStart + campo.SelectionLength;
            campo.SelectionLength = 0;
        }
    }

    // ───────────── Ctrl+G ─────────────

    [Fact]
    public void CtrlG_FocaOCampoComOTextoTodoSelecionado()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var binding = w.InputBindings.OfType<KeyBinding>()
                    .SingleOrDefault(k => k.Key == Key.G && k.Modifiers == ModifierKeys.Control);
                Assert.NotNull(binding);
                // Nenhum OUTRO atalho da janela usa G.
                Assert.Single(w.InputBindings.OfType<KeyBinding>(), k => k.Key == Key.G);

                binding!.Command.Execute(null);
                var campo = w.NavegadorPagina.Campo;
                Pump(() => campo.IsKeyboardFocused, TimeSpan.FromSeconds(5));

                Assert.True(campo.IsKeyboardFocused);
                Assert.Equal("1", campo.Text);
                Assert.Equal(campo.Text.Length, campo.SelectionLength);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void CtrlG_SemDocumento_NaoFazNadaENavegadorFicaOculto()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                w = new MainWindow();
                w.Show();
                w.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, w.NavegadorPagina.Visibility);
                var binding = w.InputBindings.OfType<KeyBinding>().Single(k => k.Key == Key.G && k.Modifiers == ModifierKeys.Control);
                binding.Command.Execute(null); // não lança
                Assert.False(w.NavegadorPagina.Campo.IsKeyboardFocused);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Digitar / Enter / Esc / perder o foco ─────────────

    [Fact]
    public void Digitando_RolagemNaoSobrescreve_EnterSaltaEMostraAPagina()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Assert.Equal(campo.Text.Length, campo.SelectionLength); // foco seleciona tudo

                Digitar(campo, "17");
                Assert.Equal("17", campo.Text);

                // A rolagem muda a página corrente enquanto o usuário digita: o texto NÃO pode mudar.
                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 4 + 1);
                Assert.Equal(5, doc.CurrentPage);
                Assert.Equal("17", campo.Text);

                Tecla(campo, Key.Enter);
                Drenar();

                Assert.Equal(17, doc.CurrentPage);
                Assert.Equal("17", campo.Text);
                Assert.Equal(campo.Text.Length, campo.SelectionLength); // pronto pra digitar outro número

                // Depois do Enter o campo volta a acompanhar a rolagem.
                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 2 + 1);
                Assert.Equal("3", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void Enter_ForaDoIntervalo_LimitaEMostraAUltima()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Digitar(campo, "999");
                Tecla(campo, Key.Enter);
                Drenar();
                Assert.Equal(30, doc.CurrentPage);
                Assert.Equal("30", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void Enter_UltimaPaginaComZoomPequeno_CampoMostraAUltima()
    {
        // Zoom pequeno: várias páginas cabem na tela e a rolagem satura ANTES de o topo da última página
        // chegar ao topo da tela — a página do topo é outra, mas o salto foi pra 30 e o campo mostra 30.
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                doc.Zoom = 0.25;
                Drenar();
                var campo = FocarCampo(w);
                Digitar(campo, "30");
                Tecla(campo, Key.Enter);
                Pump(() => false, TimeSpan.FromMilliseconds(800));

                var sv = Descendente<PdfViewerControl>(w)!.FindPageListScrollViewer()!;
                Assert.True(sv.VerticalOffset >= sv.ScrollableHeight - 0.5, "o salto pra última página não chegou ao fim da rolagem");
                Assert.Equal(30, doc.CurrentPage);
                Assert.Equal("30", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void Esc_DesfazADigitacao()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Digitar(campo, "9");
                Tecla(campo, Key.Escape);
                Drenar();
                Assert.Equal(1, doc.CurrentPage);
                Assert.Equal("1", campo.Text);
                var leitor = Descendente<PdfViewerControl>(w)!;
                Assert.True(leitor.PageList.IsKeyboardFocusWithin, "Esc devolve o foco ao leitor do documento");
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void Enter_ComCampoVazio_Reverte()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                campo.Clear(); // usuário apagou o número
                Tecla(campo, Key.Enter);
                Drenar();
                Assert.Equal(1, doc.CurrentPage);
                Assert.Equal("1", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void PerderOFoco_Reverte()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Digitar(campo, "22");
                var leitor = Descendente<PdfViewerControl>(w)!;
                leitor.PageList.Focus();
                Pump(() => !campo.IsKeyboardFocused, TimeSpan.FromSeconds(5));
                Drenar();
                Assert.Equal(1, doc.CurrentPage);
                Assert.Equal("1", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void SoAceitaDigitos()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Digitar(campo, "1a2-b 3");
                Assert.Equal("123", campo.Text);

                // Espaço não passa por TextInput no TextBox: é barrado no PreviewKeyDown.
                var src = PresentationSource.FromVisual(campo)!;
                var espaco = new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, Key.Space) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                campo.RaiseEvent(espaco);
                Assert.True(espaco.Handled);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Guarda: as teclas do campo não rolam o leitor ─────────────

    [Theory]
    [InlineData(Key.Home)]
    [InlineData(Key.End)]
    [InlineData(Key.Up)]
    [InlineData(Key.Down)]
    [InlineData(Key.PageDown)]
    [InlineData(Key.Left)]
    [InlineData(Key.Right)]
    public void TeclasDoCampo_NaoRolamOLeitor(Key key)
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var leitor = Descendente<PdfViewerControl>(w)!;
                var sv = leitor.FindPageListScrollViewer()!;

                // Controle positivo: com o foco no leitor, End rola de verdade.
                leitor.PageList.Focus();
                Pump(() => leitor.PageList.IsKeyboardFocusWithin, TimeSpan.FromSeconds(5));
                Tecla(leitor.PageList, Key.End);
                Pump(() => sv.VerticalOffset > 0, TimeSpan.FromSeconds(5));
                Assert.True(sv.VerticalOffset > 0, "controle positivo falhou: End no leitor não rolou");
                Tecla(leitor.PageList, Key.Home);
                Pump(() => sv.VerticalOffset == 0, TimeSpan.FromSeconds(5));
                Drenar();
                Assert.Equal(0, sv.VerticalOffset);

                var campo = FocarCampo(w);
                Digitar(campo, "4");
                Tecla(campo, key);
                Drenar();

                Assert.Equal(0, sv.VerticalOffset);
                Assert.Equal(1, doc.CurrentPage);
                Assert.True(campo.IsKeyboardFocused);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Acompanha a rolagem / abas / contagem ─────────────

    [Fact]
    public void ForaDeEdicao_AcompanhaARolagemEAContagem()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = w.NavegadorPagina.Campo;
                Assert.Equal("1", campo.Text);
                Assert.Equal("de 30", w.NavegadorPagina.RotuloTotal.Text);

                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 6 + 1);
                Assert.Equal("7", campo.Text);

                doc.Session.Apply(Fixtures.A4()); // organizador excluiu páginas / recarga
                Drenar();
                Assert.Equal("1", campo.Text);
                Assert.Equal("de 1", w.NavegadorPagina.RotuloTotal.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void TrocaDeAba_CadaDocumentoMostraASuaPagina()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var a) = JanelaCom30Paginas();
                var b = new DocumentViewModel(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf")));
                w.ViewModel.Documents.Add(b);

                a.IrParaPaginaNumero(12);
                Drenar();
                Assert.Equal("12", w.NavegadorPagina.Campo.Text);

                w.ViewModel.SelectedDocument = b;
                Drenar();
                Assert.Equal("1", w.NavegadorPagina.Campo.Text);
                Assert.Equal("de 1", w.NavegadorPagina.RotuloTotal.Text);

                // Na volta, o campo mostra a página que o leitor exibe DESTE documento (o leitor é reciclado
                // entre as abas e não guarda a rolagem de cada uma — comportamento anterior a este recurso).
                w.ViewModel.SelectedDocument = a;
                Drenar();
                // Oráculo independente do VM: a página no topo da tela, calculada do offset REAL do leitor.
                var sv = Descendente<PdfViewerControl>(w)!.FindPageListScrollViewer()!;
                int noTopo = 1 + (int)(sv.VerticalOffset / (a.Pages[0].DisplayHeight + 12));
                Assert.Equal(noTopo.ToString(), w.NavegadorPagina.Campo.Text);
                Assert.Equal("de 30", w.NavegadorPagina.RotuloTotal.Text);

                // E saltar nesta aba de novo funciona.
                w.NavegadorPagina.Campo.Focus();
                Digitar(w.NavegadorPagina.Campo, "20");
                Tecla(w.NavegadorPagina.Campo, Key.Enter);
                Drenar();
                Assert.Equal(20, a.CurrentPage);
                Assert.Equal(1, b.CurrentPage);
                Assert.Equal("20", w.NavegadorPagina.Campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void BotaoProxima_AvancaEOCampoMostra()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas(1920);
                var proxima = w.NavegadorPagina.BotaoProxima;
                Assert.True(proxima.IsVisible);
                proxima.Command.Execute(proxima.CommandParameter);
                Drenar();
                Assert.Equal(2, doc.CurrentPage);
                Assert.Equal("2", w.NavegadorPagina.Campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Acessibilidade ─────────────

    [Fact]
    public void Acessibilidade_NomesETooltip()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas();
                var nav = w.NavegadorPagina;
                Assert.Equal("Ir para a página", AutomationProperties.GetName(nav.Campo));
                Assert.Contains("Ctrl+G", nav.Campo.ToolTip as string);
                Assert.Equal("Primeira página", AutomationProperties.GetName(nav.BotaoPrimeira));
                Assert.Equal("Página anterior", AutomationProperties.GetName(nav.BotaoAnterior));
                Assert.Equal("Próxima página", AutomationProperties.GetName(nav.BotaoProxima));
                Assert.Equal("Última página", AutomationProperties.GetName(nav.BotaoUltima));
                // O rótulo "Assinar em lote" pode recolher em janela estreita: o botão mantém um nome.
                Assert.Equal("Assinar em lote", AutomationProperties.GetName(w.BotaoAssinarEmLote));
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Layout responsivo da barra ─────────────

    [Theory]
    [InlineData(960)]
    [InlineData(1000)]
    [InlineData(1200)]
    [InlineData(1280)]
    [InlineData(1366)]
    [InlineData(1920)]
    public void Barra_NavegadorNaoSobrepoeOsGrupos(double largura)
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas(largura);
                Drenar();
                var left = (FrameworkElement)w.FindName("CommandBarLeft");
                var right = (FrameworkElement)w.FindName("CommandBarRight");
                var nav = w.NavegadorPagina;
                Assert.True(nav.IsVisible);

                double ladoDireitoEsq = left.TransformToAncestor(w).Transform(new Point(0, 0)).X + left.ActualWidth;
                double ladoEsquerdoDir = right.TransformToAncestor(w).Transform(new Point(0, 0)).X;

                // Mede cada PEÇA visível do navegador (não o UserControl: numa célula estreita o controle é
                // recortado no tamanho da célula e o conteúdo vaza por cima dos grupos vizinhos).
                FrameworkElement[] pecas = { nav.BotaoPrimeira, nav.BotaoAnterior, nav.Campo, nav.RotuloTotal, nav.BotaoProxima, nav.BotaoUltima };
                foreach (var p in pecas.Where(p => p.IsVisible))
                {
                    double x0 = p.TransformToAncestor(w).Transform(new Point(0, 0)).X;
                    double x1 = x0 + p.ActualWidth;
                    Assert.True(ladoDireitoEsq <= x0 + 0.5,
                        $"[{largura}px] {p.Name} ({x0:F0}) sobrepôs o grupo esquerdo (até {ladoDireitoEsq:F0}); nível {nav.Nivel}");
                    Assert.True(x1 <= ladoEsquerdoDir + 0.5,
                        $"[{largura}px] {p.Name} (até {x1:F0}) sobrepôs o grupo direito ({ladoEsquerdoDir:F0}); nível {nav.Nivel}");
                }

                if (largura < 1100)
                {
                    // Não cabe: o campo da barra some por inteiro (nunca recortado/invisível com foco) e o
                    // Ctrl+G cai no campo flutuante (ver CtrlG_JanelaEstreita_AbreOCampoFlutuante).
                    Assert.False(nav.Campo.IsVisible, $"[{largura}px] o campo recortado continuou 'visível'");
                }
                else Assert.True(nav.Campo.IsVisible, $"[{largura}px] o campo deveria caber");

                if (largura >= 1920)
                {
                    Assert.Equal(NivelNavegador.Completo, nav.Nivel);
                    Assert.True(w.RotuloAssinarEmLote.IsVisible, "em tela larga o rótulo 'Assinar em lote' continua");
                }
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void Barra_AlargarDepoisDeEstreitar_DevolveORotuloEOsBotoes()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas(1200);
                Assert.False(w.RotuloAssinarEmLote.IsVisible);
                w.Width = 1920;
                w.UpdateLayout();
                Drenar();
                if (w.ActualWidth < 1700) return; // monitor menor que isto: nada a provar aqui
                Assert.True(w.RotuloAssinarEmLote.IsVisible, "o rótulo 'Assinar em lote' não voltou ao alargar a janela");
                Assert.Equal(NivelNavegador.Completo, w.NavegadorPagina.Nivel);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void CtrlG_JanelaEstreita_AbreOCampoFlutuante()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas(960);
                Assert.False(w.NavegadorPagina.Campo.IsVisible);
                var binding = w.InputBindings.OfType<KeyBinding>().Single(k => k.Key == Key.G && k.Modifiers == ModifierKeys.Control);

                binding.Command.Execute(null);
                var campo = w.NavegadorPaginaFlutuante.Campo;
                Pump(() => campo.IsKeyboardFocused, TimeSpan.FromSeconds(5));

                Assert.True(w.IrParaPaginaPopup.IsOpen);
                Assert.False(w.NavegadorPagina.Campo.IsKeyboardFocused);
                Assert.True(campo.IsKeyboardFocused, "Ctrl+G não focou o campo flutuante");
                Assert.Equal(campo.Text.Length, campo.SelectionLength);

                Digitar(campo, "7");
                Tecla(campo, Key.Enter);
                Drenar();
                Assert.Equal(7, doc.CurrentPage);
                Assert.False(w.IrParaPaginaPopup.IsOpen, "o campo flutuante fecha depois do salto");
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão I1: seleção sobrevive à sincronização ─────────────

    [Fact]
    public void DepoisDoEnter_RolagemQueMudaAPagina_MantemTudoSelecionado()
    {
        // Num salto longe a convergência do leitor muda a página em vários passos depois do Enter: cada passo
        // regrava o texto. A seleção TEM de continuar inteira, senão o próximo número se junta ao antigo.
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                Digitar(campo, "17");
                Tecla(campo, Key.Enter);
                Drenar();

                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 20 + 1); // passo intermediário
                Assert.Equal("21", campo.Text);
                Assert.Equal(campo.Text.Length, campo.SelectionLength);

                Digitar(campo, "3");
                Assert.Equal("3", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void CtrlG_RolagemAntesDaPrimeiraTecla_MantemTudoSelecionado()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 5 + 1);
                Assert.Equal("6", campo.Text);
                Assert.Equal(campo.Text.Length, campo.SelectionLength);
                Digitar(campo, "9");
                Assert.Equal("9", campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão I2: pedido esquecido por navegação de fora / troca de aba ─────────────

    [Fact]
    public void Miniaturas_DepoisDeSaltarPraUltima_NaoMostramAPaginaAntiga()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                doc.Zoom = 0.25;
                Drenar();
                var campo = FocarCampo(w);
                Digitar(campo, "30");
                Tecla(campo, Key.Enter);
                Pump(() => false, TimeSpan.FromMilliseconds(600));
                Assert.Equal(30, doc.CurrentPage);

                var leitor = Descendente<PdfViewerControl>(w)!;
                var sv = leitor.FindPageListScrollViewer()!;
                leitor.ScrollToPage(9);   // mesmo caminho do clique na miniatura (MainWindow.ThumbnailClicked)
                Pump(() => false, TimeSpan.FromMilliseconds(600));
                Assert.Equal(10, doc.CurrentPage);
                leitor.ScrollToPage(28);  // miniatura 29: alvo limitado ao fim da rolagem
                Pump(() => false, TimeSpan.FromMilliseconds(600));

                Assert.True(sv.VerticalOffset >= sv.ScrollableHeight - 0.5, "pré-condição: a miniatura 29 leva ao fim da rolagem");
                Assert.NotEqual(30, doc.CurrentPage);
                Assert.Equal(doc.CurrentPage.ToString(), campo.Text);
            }
            finally { Fechar(w); }
        });
    }

    [Fact]
    public void TrocaDeAba_EsqueceOPedido()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var a) = JanelaCom30Paginas();
                a.Zoom = 0.25;
                var b = new DocumentViewModel(DocumentSession.Open(Path.Combine(Fixtures.Root, "fixture-a4.pdf")));
                w.ViewModel.Documents.Add(b);
                Drenar();
                a.IrParaPaginaNumero(30);
                Pump(() => false, TimeSpan.FromMilliseconds(600));
                Assert.Equal(30, a.CurrentPage);

                w.ViewModel.SelectedDocument = b;
                Drenar();
                w.ViewModel.SelectedDocument = a;
                Drenar();
                var leitor = Descendente<PdfViewerControl>(w)!;
                // Rolagem até o fim SEM passar por ScrollToPage (como a barra de rolagem arrastada fora do leitor
                // não existe, usamos o ScrollViewer direto): só a troca de aba pode ter apagado o pedido.
                var sv = leitor.FindPageListScrollViewer()!;
                sv.ScrollToEnd();
                Pump(() => false, TimeSpan.FromMilliseconds(600));
                Assert.True(sv.VerticalOffset >= sv.ScrollableHeight - 0.5);

                Assert.NotEqual(30, a.CurrentPage);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão I3: organizador ─────────────

    [Fact]
    public void Organizador_EnterRolaAGradeESelecionaAPagina()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                doc.IsOrganizerOpen = true;
                Drenar();
                var org = Descendente<PageOrganizerView>(w)!;
                Assert.True(org.IsVisible);
                var gradeSv = org.GradeScrollViewer;
                Assert.Equal(0, gradeSv.VerticalOffset);

                var campo = FocarCampo(w);
                Digitar(campo, "28");
                Tecla(campo, Key.Enter);
                Pump(() => false, TimeSpan.FromMilliseconds(500));

                Assert.Equal(new[] { 27 }, doc.Organizer!.SelectedIndexes);
                var celula = (FrameworkElement)org.Grade.ItemContainerGenerator.ContainerFromIndex(27);
                var topo = celula.TransformToAncestor(gradeSv).Transform(new Point(0, 0)).Y;
                Assert.True(topo >= -0.5 && topo + celula.ActualHeight <= gradeSv.ViewportHeight + 0.5,
                    $"a miniatura 28 não ficou à vista na grade (topo {topo:F0}, viewport {gradeSv.ViewportHeight:F0})");
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão M2/M6: colar ─────────────

    [Theory]
    [InlineData("abc", null)]
    [InlineData("1a", null)]
    [InlineData(" 12 ", "12")]
    [InlineData("0000000012", "12")]
    [InlineData("123456789012345", "999999999")] // longo demais: limitado (Interpretar leva à última)
    public void Colar_SoNumerosNormalizados(string colado, string? esperado)
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas();
                var campo = FocarCampo(w);
                var args = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, colado), false, DataFormats.UnicodeText)
                { RoutedEvent = DataObject.PastingEvent };
                campo.RaiseEvent(args);
                if (esperado is null) Assert.True(args.CommandCancelled, $"colagem '{colado}' devia ser recusada");
                else
                {
                    Assert.False(args.CommandCancelled);
                    Assert.Equal(esperado, args.DataObject.GetData(DataFormats.UnicodeText) as string);
                }
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão M4: Ctrl+G não rouba o foco de outra caixa de texto ─────────────

    [Fact]
    public void CtrlG_ComFocoNaBusca_NaoRoubaOFoco()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                doc.Search.IsOpen = true;
                Drenar();
                var busca = Descendente<SearchBar>(w)!.QueryBox;
                busca.Focus();
                Pump(() => busca.IsKeyboardFocused, TimeSpan.FromSeconds(5));
                Assert.True(busca.IsKeyboardFocused);

                w.InputBindings.OfType<KeyBinding>().Single(k => k.Key == Key.G && k.Modifiers == ModifierKeys.Control).Command.Execute(null);
                Drenar();

                Assert.True(busca.IsKeyboardFocused, "Ctrl+G roubou o foco da busca");
                Assert.False(w.NavegadorPagina.Campo.IsKeyboardFocused);
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão M5: desfazer ─────────────

    [Fact]
    public void Desfazer_NoCampo_NaoTemHistoricoENaoDesfazODocumento()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, var doc) = JanelaCom30Paginas();
                doc.Session.ApplyEdit(Fixtures.ThirtyPages()); // uma edição no documento (há o que desfazer)
                Drenar();
                Assert.True(doc.CanUndo);
                var campo = w.NavegadorPagina.Campo;
                doc.UpdateCurrentPageFromScroll((doc.Pages[0].DisplayHeight + 12) * 3 + 1); // texto regravado por código
                Assert.False(campo.IsUndoEnabled);
                Assert.False(campo.CanUndo);

                FocarCampo(w);
                Assert.True(ApplicationCommands.Undo.CanExecute(null, campo));
                ApplicationCommands.Undo.Execute(null, campo); // Ctrl+Z no campo: engolido aqui
                Drenar();

                Assert.True(doc.CanUndo, "Ctrl+Z no campo desfez a edição do DOCUMENTO");
            }
            finally { Fechar(w); }
        });
    }

    // ───────────── Revisão M7: leitor de tela e foco visível ─────────────

    [Fact]
    public void Acessibilidade_TotalAnunciadoEFocoVisivelNosBotoes()
    {
        RunSta(() =>
        {
            MainWindow? w = null;
            try
            {
                (w, _) = JanelaCom30Paginas(1920);
                var nav = w.NavegadorPagina;
                Assert.Equal("de 30 páginas", AutomationProperties.GetHelpText(nav.Campo));

                var botao = nav.BotaoProxima;
                var bd = (System.Windows.Controls.Border)botao.Template.FindName("Bd", botao);
                var antes = bd.BorderThickness;
                botao.Focus();
                Pump(() => botao.IsKeyboardFocused, TimeSpan.FromSeconds(5));
                w.UpdateLayout();
                Assert.True(botao.IsKeyboardFocused);
                Assert.NotEqual(antes, bd.BorderThickness); // borda de foco do estilo mPdf.Button.Command
            }
            finally { Fechar(w); }
        });
    }

    private static T? Descendente<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t) return t;
            if (Descendente<T>(child) is { } f) return f;
        }
        return null;
    }
}
