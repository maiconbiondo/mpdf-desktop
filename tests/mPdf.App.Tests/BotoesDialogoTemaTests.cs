using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;
using Xunit.Abstractions;

namespace mPdf.App.Tests;

/// Botões de rodapé/corpo dos diálogos (mPdf.Button.Dialog{Primario,Cancelar,Neutro,SuaveAzul}) nos DOIS
/// temas, medidos no PIXEL: monta os tokens do tema + mPdfTheme numa janela fora da tela, pinta o fundo
/// do rodapé de diálogo e um par habilitado/desabilitado de cada estilo, renderiza e mede:
/// - habilitado: texto legível sobre o próprio fundo (contraste >= 4.5, AA);
/// - desabilitado: visivelmente diferente do habilitado (contraste do texto cai pelo menos 1,5x);
/// - o botão se distingue do rodapé (fundo OU contorno com contraste >= 1.25 contra o rodapé).
/// Antes deste teste o Neutro (e o contorno do Cancelar) tinha cores do tema ESCURO fixas no estilo
/// (#CDD2E0 / véus brancos): no tema claro o "Salvar PDF" habilitado parecia desabilitado.
/// Todos os diálogos usam estes estilos sem sobrescrever cor (conferido por grep), então medir o estilo
/// cobre Impressão, Juntar, Dividir, Exportar, Assinar, Configurações, PDF/A, OCR etc.
public class BotoesDialogoTemaTests(ITestOutputHelper output)
{
    public static TheoryData<string, string> Casos()
    {
        var d = new TheoryData<string, string>();
        foreach (var tema in new[] { "Claro", "Escuro" })
            foreach (var estilo in new[] { "mPdf.Button.DialogPrimario", "mPdf.Button.DialogCancelar", "mPdf.Button.DialogNeutro", "mPdf.Button.DialogSuaveAzul" })
                d.Add(tema, estilo);
        return d;
    }

    [Theory]
    [MemberData(nameof(Casos))]
    public void Botao_LegivelHabilitado_DistintoDesabilitado_EVisivelNoRodape(string tema, string estilo)
    {
        Medida hab = default, des = default;
        Sta(() =>
        {
            var w = new Window
            {
                WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
            };
            w.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml") });
            w.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/mPdfTheme.xaml") });
            var estiloBotao = (Style)w.FindResource(estilo);
            var b1 = new Button { Content = "Salvar PDF", Style = estiloBotao, Margin = new Thickness(0, 0, 16, 0) };
            var b2 = new Button { Content = "Salvar PDF", Style = estiloBotao, IsEnabled = false };
            var painel = new StackPanel { Orientation = Orientation.Horizontal };
            painel.Children.Add(b1); painel.Children.Add(b2);
            var root = new Border { Padding = new Thickness(20), Child = painel };
            root.SetResourceReference(Border.BackgroundProperty, "Cor.FundoDialogoRodape");
            w.Content = root;
            try
            {
                w.Show();
                w.UpdateLayout();
                int W = (int)Math.Ceiling(root.ActualWidth), H = (int)Math.Ceiling(root.ActualHeight);
                var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(root);
                var px = new byte[W * H * 4];
                rtb.CopyPixels(px, W * 4, 0);
                Color Px(int x, int y) { int i = (y * W + x) * 4; return Color.FromRgb(px[i + 2], px[i + 1], px[i]); }

                var rodape = Px(4, 4);
                Medida Medir(Button b)
                {
                    var r = b.TransformToAncestor(root).TransformBounds(new Rect(b.RenderSize));
                    int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y), bw = (int)r.Width, bh = (int)r.Height;
                    var fundo = Px(x0 + bw / 2, y0 + 3);   // faixa de cima, dentro do contorno, sem texto
                    var contorno = Px(x0 + bw / 2, y0);     // 1ª linha = contorno (1px) ou o próprio fundo
                    Color texto = fundo; double melhor = 1;
                    for (int y = y0 + 6; y < y0 + bh - 6; y++)
                        for (int x = x0 + 6; x < x0 + bw - 6; x++)
                        {
                            var c = Px(x, y);
                            double k = Contraste(c, fundo);
                            if (k > melhor) { melhor = k; texto = c; }
                        }
                    return new Medida(rodape, fundo, contorno, texto, melhor);
                }
                hab = Medir(b1);
                des = Medir(b2);

                // PNG só quando pedido (MPDF_BOTOES_SHOTS=<pasta>) — a suíte não espalha arquivos no %TEMP%.
                if (Environment.GetEnvironmentVariable("MPDF_BOTOES_SHOTS") is not { Length: > 0 } dir) return;
                Directory.CreateDirectory(dir);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var fs = File.Create(Path.Combine(dir, $"{tema}-{estilo}.png"));
                enc.Save(fs);
            }
            finally { w.Close(); }
        });

        output.WriteLine($"{tema} {estilo}: hab texto {hab.Texto} sobre {hab.Fundo} = {hab.ContrasteTexto:F2}; des texto {des.Texto} = {des.ContrasteTexto:F2}; " +
                         $"rodapé {hab.Rodape}, fundo x rodapé {Contraste(hab.Fundo, hab.Rodape):F2}, contorno x rodapé {Contraste(hab.Contorno, hab.Rodape):F2}");

        Assert.True(hab.ContrasteTexto >= 4.5,
            $"{tema}/{estilo}: texto habilitado ilegível ({hab.ContrasteTexto:F2} < 4.5; {hab.Texto} sobre {hab.Fundo})");
        Assert.True(hab.ContrasteTexto >= des.ContrasteTexto * 1.5,
            $"{tema}/{estilo}: desabilitado não se distingue do habilitado (texto {hab.ContrasteTexto:F2} vs {des.ContrasteTexto:F2})");
        double forma = Math.Max(Contraste(hab.Fundo, hab.Rodape), Contraste(hab.Contorno, hab.Rodape));
        Assert.True(forma >= 1.25,
            $"{tema}/{estilo}: botão some no rodapé (fundo/contorno x rodapé = {forma:F2} < 1.25)");
    }

    // ---- Revisão M-10: o hover tem de aparecer nos dois temas ----
    // O IsMouseOver não dá pra simular sem mouse; lê do PRÓPRIO mPdfTheme.xaml a chave que o gatilho de hover
    // aplica no fundo, resolve no tema e compõe sobre o rodapé, comparando com o fundo em repouso.
    public static TheoryData<string, string> CasosHover()
    {
        var d = new TheoryData<string, string>();
        foreach (var tema in new[] { "Claro", "Escuro" })
            foreach (var estilo in new[] { "mPdf.Button.DialogPrimario", "mPdf.Button.DialogCancelar", "mPdf.Button.DialogNeutro", "mPdf.Button.Primario" })
                d.Add(tema, estilo);
        return d;
    }

    [Theory]
    [MemberData(nameof(CasosHover))]
    public void Hover_VisivelmenteDiferenteDoRepouso(string tema, string estilo)
    {
        var raiz = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(raiz.FullName, "mPdf.slnx"))) raiz = raiz.Parent!;
        var xaml = File.ReadAllText(Path.Combine(raiz.FullName, "src", "mPdf.App", "Themes", "mPdfTheme.xaml"));
        int ini = xaml.IndexOf($"x:Key=\"{estilo}\"", StringComparison.Ordinal);
        Assert.True(ini > 0, estilo);
        string bloco = xaml.Substring(ini, xaml.IndexOf("</Style>", ini, StringComparison.Ordinal) - ini);
        string Chave(string padrao)
        {
            var m = System.Text.RegularExpressions.Regex.Match(bloco, padrao, System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(m.Success, $"{estilo}: não achei {padrao}");
            return m.Groups[1].Value;
        }
        string chaveRepouso = Chave("<Setter Property=\"Background\" Value=\"(?:\\{DynamicResource )?([^\"}]+)\\}?\"/>");
        string chaveHover = Chave("Property=\"IsMouseOver\" Value=\"True\">\\s*<Setter TargetName=\"Bd\" Property=\"Background\" Value=\"\\{DynamicResource ([^}]+)\\}\"/>");

        Color repouso = default, hover = default;
        Sta(() =>
        {
            var w = new Window();
            w.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml") });
            var rodape = ((SolidColorBrush)w.FindResource("Cor.FundoDialogoRodape")).Color;
            Color Resolver(string chave) => chave == "Transparent" ? Colors.Transparent : ((SolidColorBrush)w.FindResource(chave)).Color;
            repouso = Compor(Resolver(chaveRepouso), rodape);
            hover = Compor(Resolver(chaveHover), rodape);
            w.Close();
        });
        double k = Contraste(repouso, hover);
        output.WriteLine($"{tema} {estilo}: repouso {chaveRepouso}={repouso} hover {chaveHover}={hover} contraste {k:F2}");
        Assert.True(k >= 1.12, $"{tema}/{estilo}: hover quase invisível ({k:F2} < 1.12; {repouso} -> {hover})");
    }

    // Revisão M-11: os tokens de botão que REPETEM um token base (um apelido <StaticResource/> quebra o
    // dicionário) têm de continuar iguais a ele — mudar a base sem mudar o par falha aqui.
    [Theory]
    [InlineData("Claro", "Cor.BotaoNeutroBorda", "Cor.Borda")]
    [InlineData("Claro", "Cor.BotaoCancelarBorda", "Cor.Borda")]
    [InlineData("Escuro", "Cor.BotaoCancelarHover", "Cor.SuperficieHover")]
    public void TokenRepetido_AcompanhaABase(string tema, string chave, string baseChave) => Sta(() =>
    {
        var rd = new ResourceDictionary { Source = new Uri($"pack://application:,,,/mPdf.App;component/Themes/Tokens.{tema}.xaml") };
        Assert.Equal(((SolidColorBrush)rd[baseChave]).Color, ((SolidColorBrush)rd[chave]).Color);
    });

    private static Color Compor(Color c, Color fundo)
    {
        double a = c.A / 255.0;
        byte M(byte x, byte y) => (byte)Math.Round(x * a + y * (1 - a));
        return Color.FromRgb(M(c.R, fundo.R), M(c.G, fundo.G), M(c.B, fundo.B));
    }

    private readonly record struct Medida(Color Rodape, Color Fundo, Color Contorno, Color Texto, double ContrasteTexto);

    private static double Luminancia(Color c)
    {
        static double L(byte v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B);
    }

    private static double Contraste(Color a, Color b)
    {
        double la = Luminancia(a), lb = Luminancia(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static void Sta(Action body)
    {
        Exception? erro = null;
        var t = new Thread(() => { try { body(); } catch (Exception ex) { erro = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)), "thread STA não terminou em 30s");
        if (erro is not null) ExceptionDispatchInfo.Capture(erro).Throw();
    }
}
