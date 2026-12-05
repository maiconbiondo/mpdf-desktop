using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;

namespace mPdf.App.Views;

/// Digitalizar (Tarefa 6): menu do ícone da bandeja — ContextMenu WPF de verdade, nas cores do tema do app (o menu
/// vive num Popup fora da árvore visual; as cores vêm de Application.Resources por SetResourceReference, como o menu
/// de contexto da página em PdfViewerControl). Testável numa thread STA sem criar ícone nenhum.
public static class MenuDaBandeja
{
    public static ContextMenu Criar(BandejaViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        var menu = new ContextMenu { DataContext = vm, MinWidth = 230, Template = ModeloDoMenu(), HasDropShadow = true };
        menu.SetResourceReference(Control.BackgroundProperty, "Cor.Superficie");
        menu.SetResourceReference(Control.BorderBrushProperty, "Cor.Borda");
        menu.SetResourceReference(Control.ForegroundProperty, "Cor.TextoPrimario");
        menu.SetResourceReference(Control.FontFamilyProperty, "Fonte.Inter");
        AutomationProperties.SetName(menu, "Menu da Digitalização rápida");

        var digitalizar = Item("ItemDigitalizarAgora", "Digitalizar agora", vm.DigitalizarAgoraCommand);
        digitalizar.FontWeight = FontWeights.SemiBold;
        var cancelar = Item("ItemCancelarLote", "Cancelar lote", vm.CancelarLoteCommand);
        cancelar.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(BandejaViewModel.LoteAtivo))
        {
            Source = vm,
            Converter = new BooleanToVisibilityConverter(),
        });
        menu.Items.Add(digitalizar);
        menu.Items.Add(cancelar);
        menu.Items.Add(Separador());
        menu.Items.Add(Item("ItemAbrirMpdf", "Abrir mPDF", vm.AbrirMpdfCommand));
        menu.Items.Add(Item("ItemConfiguracoes", "Configurações de digitalização", vm.ConfiguracoesCommand));
        menu.Items.Add(Separador());
        menu.Items.Add(Item("ItemSair", "Sair", vm.SairCommand));
        menu.Opened += (_, _) => vm.AoAbrirMenu();
        return menu;
    }

    private static MenuItem Item(string nome, string texto, ICommand comando)
    {
        var i = new MenuItem { Name = nome, Header = texto, Command = comando, Template = ModeloDoItem() };
        i.SetResourceReference(Control.ForegroundProperty, "Cor.TextoPrimario");
        AutomationProperties.SetName(i, texto);
        return i;
    }

    private static Separator Separador()
    {
        var s = new Separator { Template = ModeloDoSeparador() };
        s.SetResourceReference(Control.BackgroundProperty, "Cor.BordaSutil");
        return s;
    }

    // Modelos próprios: o ContextMenu/MenuItem padrão do WPF desenha a coluna de ícones CLARA (Aero2) mesmo no tema
    // escuro. Estes só pintam o que o tema manda (fundo, borda, destaque do item sob o mouse/teclado). Lidos a cada menu
    // (um por processo) — um modelo é DispatcherObject e não pode ser compartilhado entre threads STA (sondas).
    private const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    private static ControlTemplate ModeloDoMenu() => (ControlTemplate)XamlReader.Parse($$"""
        <ControlTemplate {{Ns}} TargetType='ContextMenu'>
          <Border Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='1'
                  CornerRadius='8' Padding='4' SnapsToDevicePixels='True'>
            <ItemsPresenter KeyboardNavigation.DirectionalNavigation='Cycle'/>
          </Border>
        </ControlTemplate>
        """);

    private static ControlTemplate ModeloDoItem() => (ControlTemplate)XamlReader.Parse($$"""
        <ControlTemplate {{Ns}} TargetType='MenuItem'>
          <Border x:Name='Bd' Background='Transparent' CornerRadius='5' Padding='12,7' SnapsToDevicePixels='True'>
            <ContentPresenter ContentSource='Header' RecognizesAccessKey='True' TextElement.Foreground='{TemplateBinding Foreground}'/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property='IsHighlighted' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{DynamicResource Cor.SuperficieHover}'/>
            </Trigger>
            <Trigger Property='IsEnabled' Value='False'>
              <Setter Property='Foreground' Value='{DynamicResource Cor.TextoDesabilitado}'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    private static ControlTemplate ModeloDoSeparador() => (ControlTemplate)XamlReader.Parse($$"""
        <ControlTemplate {{Ns}} TargetType='Separator'>
          <Border Height='1' Margin='6,4' Background='{TemplateBinding Background}' SnapsToDevicePixels='True'/>
        </ControlTemplate>
        """);
}

/// Os dois ícones da bandeja, gerados do ícone do app: normal e "ocupado" (digitalizando / lote / salvando — um ponto
/// laranja no canto). 32 px; o Windows reduz para 16/20/24 conforme o DPI.
public static class IconesDaBandeja
{
    public const int Tamanho = 32;
    private static readonly Uri IconeDoApp = new("pack://application:,,,/mPdf.App;component/Assets/mpdf.ico");

    /// PNG do ícone (exposto para a sonda de teste).
    public static byte[] Png(bool ocupado)
    {
        var decoder = BitmapDecoder.Create(IconeDoApp, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var quadro = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - Tamanho)).First();
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawImage(quadro, new Rect(0, 0, Tamanho, Tamanho));
            if (ocupado)
            {
                var laranja = new SolidColorBrush(Color.FromRgb(0xF5, 0x8A, 0x1F));
                dc.DrawEllipse(Brushes.White, null, new Point(Tamanho - 8, Tamanho - 8), 8, 8);
                dc.DrawEllipse(laranja, null, new Point(Tamanho - 8, Tamanho - 8), 6, 6);
            }
        }
        var rtb = new RenderTargetBitmap(Tamanho, Tamanho, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// Contêiner .ico com 1 quadro PNG (aceito pelo Windows desde o Vista).
    public static byte[] Ico(byte[] png)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)1);          // cabeçalho: reservado, tipo ícone, 1 quadro
        w.Write((byte)Tamanho); w.Write((byte)Tamanho); w.Write((byte)0); w.Write((byte)0);
        w.Write((ushort)1); w.Write((ushort)32); w.Write(png.Length); w.Write(22);
        w.Write(png);
        w.Flush();
        return ms.ToArray();
    }

    /// Um Icon NOVO a cada chamada: o TaskbarIcon descarta o Icon anterior quando a propriedade muda, então
    /// nunca reatribuir uma instância já usada.
    public static System.Drawing.Icon Criar(bool ocupado) => Criar(Ico(Png(ocupado)));

    public static System.Drawing.Icon Criar(byte[] ico) => new(new MemoryStream(ico));
}

/// Os dois ícones da bandeja guardados como bytes. <see cref="Para"/> devolve SEMPRE um Icon novo: o TaskbarIcon
/// descarta o Icon anterior quando a propriedade muda, e reatribuir uma instância já usada dava
/// ObjectDisposedException na volta de "ocupado" para o normal (teste no aparelho real, Tarefa 7).
public sealed class IconesTrocaveisDaBandeja
{
    private readonly byte[] _normal, _ocupado;

    public IconesTrocaveisDaBandeja() : this(IconesDaBandeja.Ico(IconesDaBandeja.Png(ocupado: false)),
        IconesDaBandeja.Ico(IconesDaBandeja.Png(ocupado: true))) { }

    public IconesTrocaveisDaBandeja(byte[] normal, byte[] ocupado) { _normal = normal; _ocupado = ocupado; }

    public System.Drawing.Icon Para(bool ocupado) => IconesDaBandeja.Criar(ocupado ? _ocupado : _normal);
}

/// O ícone da bandeja (H.NotifyIcon.Wpf 2.4.1, MIT). Só existe na instância PRIMÁRIA. Clique esquerdo = Digitalizar
/// agora (sem o atraso de duplo clique); clique direito = o menu. Também é o balão de reserva do notificador.
public sealed class BandejaDoWindows : IBalaoDaBandeja, IDisposable
{
    private readonly BandejaViewModel _vm;
    private readonly Action<string> _mostrarArquivoNaPasta;
    private readonly TaskbarIcon _icone;
    private readonly IconesTrocaveisDaBandeja _icones = new();
    private string? _caminhoDoBalao;
    private bool _liberado;

    public BandejaDoWindows(BandejaViewModel vm, Action<string> mostrarArquivoNaPasta)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _mostrarArquivoNaPasta = mostrarArquivoNaPasta;
        _icone = new TaskbarIcon
        {
            Icon = _icones.Para(ocupado: false),
            ToolTipText = vm.Dica,
            ContextMenu = MenuDaBandeja.Criar(vm),
            LeftClickCommand = vm.DigitalizarAgoraCommand,
            NoLeftClickDelay = true,
            MenuActivation = PopupActivationMode.RightClick,
        };
        _icone.TrayBalloonTipClicked += AoClicarNoBalao;
        _icone.ForceCreate(false);
        _vm.PropertyChanged += AoMudarVm;
    }

    private void AoMudarVm(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_liberado) return;
        if (e.PropertyName == nameof(BandejaViewModel.Dica)) _icone.ToolTipText = _vm.Dica;
        if (e.PropertyName == nameof(BandejaViewModel.Ocupado)) _icone.Icon = _icones.Para(_vm.Ocupado); // sempre um Icon novo
    }

    public void Mostrar(string titulo, string texto, bool erro, string? caminhoAoClicar)
    {
        void Exibir()
        {
            if (_liberado) return;
            _caminhoDoBalao = caminhoAoClicar;
            _icone.ShowNotification(titulo, texto, erro ? NotificationIcon.Error : NotificationIcon.Info);
        }
        if (_icone.Dispatcher.CheckAccess()) Exibir();
        else _icone.Dispatcher.BeginInvoke(Exibir);
    }

    private void AoClicarNoBalao(object sender, RoutedEventArgs e)
    {
        if (_caminhoDoBalao is { } c) _mostrarArquivoNaPasta(c);
    }

    public void Dispose()
    {
        if (_liberado) return;
        _liberado = true;
        _vm.PropertyChanged -= AoMudarVm;
        _icone.TrayBalloonTipClicked -= AoClicarNoBalao;
        var atual = _icone.Icon;
        _icone.Dispose();
        atual?.Dispose(); // Icon.Dispose é idempotente
    }
}
