using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Views;

/// Digitalizar (Tarefa 4): foto original com os 4 cantos da folha por cima (quadrilátero + alças). Arrastar uma alça
/// (ou setas do teclado sobre a alça ativa; Tab troca a alça) atualiza `Cantos` — ligado ao `CantosEmEdicao` da página;
/// o VM reprocessa só em "Aplicar recorte". Coordenadas sempre em px da imagem de ORIGEM (`LarguraOrigem`×
/// `AlturaOrigem`); a imagem exibida pode ser uma versão reduzida — o encaixe é pela proporção.
public sealed class EditorDeCantos : FrameworkElement
{
    private const double RaioDaAlca = 7;
    private const double AlcanceDoClique = 16;
    private int _arrastando = -1;
    private int _ativa;

    public static readonly DependencyProperty ImagemProperty = DependencyProperty.Register(nameof(Imagem), typeof(ImageSource),
        typeof(EditorDeCantos), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LarguraOrigemProperty = DependencyProperty.Register(nameof(LarguraOrigem), typeof(double),
        typeof(EditorDeCantos), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AlturaOrigemProperty = DependencyProperty.Register(nameof(AlturaOrigem), typeof(double),
        typeof(EditorDeCantos), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CantosProperty = DependencyProperty.Register(nameof(Cantos), typeof(IReadOnlyList<PontoDaFolha>),
        typeof(EditorDeCantos), new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// T7 (prévia do "Testar agora"): só MOSTRA o contorno (sem alças, sem foco, sem clique) — a prévia ao vivo com a folha
    /// detectada e o original do teste reaproveitam este desenho.
    public static readonly DependencyProperty SomenteLeituraProperty = DependencyProperty.Register(nameof(SomenteLeitura), typeof(bool),
        typeof(EditorDeCantos), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, (d, e) =>
        {
            var editor = (EditorDeCantos)d;
            bool so = (bool)e.NewValue;
            editor.Focusable = !so;
            editor.IsHitTestVisible = !so;
        }));

    public bool SomenteLeitura { get => (bool)GetValue(SomenteLeituraProperty); set => SetValue(SomenteLeituraProperty, value); }

    public EditorDeCantos()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        AutomationProperties.SetName(this, "Recorte da folha");
        AutomationProperties.SetHelpText(this,
            "Arraste os quatro cantos até as pontas da folha. Pelo teclado: Tab troca o canto, as setas movem.");
    }

    public ImageSource? Imagem { get => (ImageSource?)GetValue(ImagemProperty); set => SetValue(ImagemProperty, value); }
    public double LarguraOrigem { get => (double)GetValue(LarguraOrigemProperty); set => SetValue(LarguraOrigemProperty, value); }
    public double AlturaOrigem { get => (double)GetValue(AlturaOrigemProperty); set => SetValue(AlturaOrigemProperty, value); }
    public IReadOnlyList<PontoDaFolha>? Cantos { get => (IReadOnlyList<PontoDaFolha>?)GetValue(CantosProperty); set => SetValue(CantosProperty, value); }

    /// Retângulo (DIP) onde a imagem é desenhada — encaixe uniforme e centralizado. Vazio sem tamanho de origem.
    internal Rect AreaDaImagem
    {
        get
        {
            if (LarguraOrigem <= 0 || AlturaOrigem <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return Rect.Empty;
            double m = RaioDaAlca + 2;
            double w = Math.Max(1, ActualWidth - 2 * m), h = Math.Max(1, ActualHeight - 2 * m);
            double s = Math.Min(w / LarguraOrigem, h / AlturaOrigem);
            double lw = LarguraOrigem * s, lh = AlturaOrigem * s;
            return new Rect(m + (w - lw) / 2, m + (h - lh) / 2, lw, lh);
        }
    }

    internal Point ParaTela(PontoDaFolha p)
    {
        var r = AreaDaImagem;
        return new Point(r.X + p.X / LarguraOrigem * r.Width, r.Y + p.Y / AlturaOrigem * r.Height);
    }

    private PontoDaFolha ParaOrigem(Point p)
    {
        var r = AreaDaImagem;
        double x = Math.Clamp((p.X - r.X) / r.Width * LarguraOrigem, 0, LarguraOrigem);
        double y = Math.Clamp((p.Y - r.Y) / r.Height * AlturaOrigem, 0, AlturaOrigem);
        return new PontoDaFolha(x, y);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // área clicável inteira
        var r = AreaDaImagem;
        if (r.IsEmpty) return;
        if (Imagem is not null) dc.DrawImage(Imagem, r);
        else dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30)), null, r);

        if (Cantos is not { Count: 4 } c) return;
        var primaria = (TryFindResource("Cor.Primaria") as SolidColorBrush)?.Color ?? Color.FromRgb(0x4D, 0x8F, 0xD6);
        var traco = new Pen(new SolidColorBrush(primaria), 2);
        var preenchimento = new SolidColorBrush(Color.FromArgb(0x38, primaria.R, primaria.G, primaria.B));
        var pts = c.Select(ParaTela).ToArray();
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            g.BeginFigure(pts[0], isFilled: true, isClosed: true);
            g.PolyLineTo(pts[1..], isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        dc.DrawGeometry(preenchimento, traco, geo);
        if (SomenteLeitura) return;
        for (int i = 0; i < 4; i++)
        {
            bool destaque = i == _arrastando || (IsKeyboardFocused && i == _ativa);
            dc.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(primaria), destaque ? 3 : 2), pts[i],
                destaque ? RaioDaAlca + 2 : RaioDaAlca, destaque ? RaioDaAlca + 2 : RaioDaAlca);
        }
    }

    private int AlcaPerto(Point p)
    {
        if (Cantos is not { Count: 4 } c || AreaDaImagem.IsEmpty) return -1;
        int melhor = -1;
        double menor = AlcanceDoClique;
        for (int i = 0; i < 4; i++)
        {
            double d = (ParaTela(c[i]) - p).Length;
            if (d <= menor) { menor = d; melhor = i; }
        }
        return melhor;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        int i = AlcaPerto(e.GetPosition(this));
        if (i < 0) return;
        _arrastando = _ativa = i;
        CaptureMouse();
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_arrastando >= 0 && Cantos is { Count: 4 })
        {
            Mover(_arrastando, ParaOrigem(p));
            e.Handled = true;
        }
        else Cursor = AlcaPerto(p) >= 0 ? Cursors.Hand : null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_arrastando < 0) return;
        _arrastando = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _arrastando = -1;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Cantos is not { Count: 4 } c) return;
        if (e.Key == Key.Tab && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            bool tras = Keyboard.Modifiers == ModifierKeys.Shift;
            if ((!tras && _ativa == 3) || (tras && _ativa == 0)) return; // sai do controle no fim do ciclo
            _ativa += tras ? -1 : 1;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        double passo = Math.Max(1, Math.Max(LarguraOrigem, AlturaOrigem) / (Keyboard.Modifiers == ModifierKeys.Shift ? 20 : 200));
        var (dx, dy) = e.Key switch
        {
            Key.Left => (-passo, 0.0),
            Key.Right => (passo, 0.0),
            Key.Up => (0.0, -passo),
            Key.Down => (0.0, passo),
            _ => (0.0, 0.0),
        };
        if (dx == 0 && dy == 0) return;
        var atual = c[_ativa];
        Mover(_ativa, new PontoDaFolha(Math.Clamp(atual.X + dx, 0, LarguraOrigem), Math.Clamp(atual.Y + dy, 0, AlturaOrigem)));
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnGotKeyboardFocus(e); InvalidateVisual(); }
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); InvalidateVisual(); }

    private void Mover(int i, PontoDaFolha novo)
    {
        var lista = Cantos!.ToArray();
        lista[i] = novo;
        Cantos = lista;
    }
}
