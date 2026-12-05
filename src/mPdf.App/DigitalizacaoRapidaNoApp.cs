using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Toolkit.Uwp.Notifications;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;
using mPdf.App.ViewModels;
using mPdf.App.Views;
using mPdf.Documents;

namespace mPdf.App;

/// Digitalizar (Tarefa 6): a Digitalização rápida montada na instância PRIMÁRIA — motor + ícone da bandeja + atalho
/// global + Run do HKCU + notificações. Só COLA (não testável headless, como o App.OnStartup): cada peça tem seus
/// testes com fakes (ServicoDigitalizacaoRapidaTests, BandejaAtalhoEInicioTests, ConfiguracoesDigitalizacaoTests…).
/// Cada etapa é melhor-esforço: uma falha aqui (sem área de notificação, registro bloqueado) vai para o CrashLog e o
/// mPDF abre normalmente.
internal sealed class DigitalizacaoRapidaNoApp : IDisposable
{
    private readonly AppConfig _config = new(AppConfig.DefaultDirectory);
    private GerenciadorDeAtalho? _atalho;
    private BandejaViewModel _vm = null!;
    private BandejaDoWindows? _bandeja;
    private InicializacaoComWindows? _inicio;
    private bool _liberado;

    public ServicoDigitalizacaoRapida Servico { get; private set; } = null!;

    public DigitalizacaoRapidaNoApp(Dispatcher ui, Action abrirMpdf, Action abrirConfiguracoes, Func<Task> sair)
    {
        // Revisão final (Minor 15): uma falha no meio da montagem se limpa AQUI — o App só vê `_rapida == null` e não
        // tem como descartar um ícone/atalho já criados (ícone-fantasma com comandos vivos).
        try { Montar(ui, abrirMpdf, abrirConfiguracoes, sair); }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// O ícone da bandeja está de pé (revisão final I8: sem ícone, o mPDF nunca se esconde).
    public bool TemIcone => _bandeja is not null;

    private void Montar(Dispatcher ui, Action abrirMpdf, Action abrirConfiguracoes, Func<Task> sair)
    {
        var balao = new BalaoAdiado();
        var notificador = new NotificadorDigitalizacao(new ExibidorDeToastCompat(), balao);
        var catalogo = CatalogoDeFontes.CriarPadrao();
        Servico = new ServicoDigitalizacaoRapida(catalogo, LerConfig, notificador);

        IAtalhoGlobal global;
        try { global = new AtalhoGlobalWin32(); }
        catch (Exception ex) { CrashLog.Append(ex); global = new AtalhoGlobalInerte(); }
        _atalho = new GerenciadorDeAtalho(global, notificador);
        _atalho.Pressionado += Acionar;

        _vm = new BandejaViewModel(Servico, abrirMpdf, abrirConfiguracoes, sair, () => _atalho.Ativo, a => ui.BeginInvoke(a),
            modalAberto: () => System.Windows.Interop.ComponentDispatcher.IsThreadModal);
        try
        {
            _bandeja = new BandejaDoWindows(_vm, MostrarNaPasta);
            balao.Alvo = _bandeja;
        }
        catch (Exception ex) { CrashLog.Append(ex); }

        var cfg = LerConfig();
        if (Environment.ProcessPath is { Length: > 0 } exe)
        {
            _inicio = new InicializacaoComWindows(new RegistroRunHkcu(), exe);
            // reescreve o caminho de um .exe que mudou de lugar — só a cópia instalada (revisão final, Minor 14)
            _inicio.Sincronizar(cfg.IniciarComWindows, InicializacaoComWindows.EhCopiaInstalada(exe), File.Exists);
        }
        _atalho.Aplicar(cfg.Atalho, avisar: true);
        _vm.Atualizar();
        var atalho = _atalho;

        ServicosDaConfigDigitalizacao.Atual = new ServicosDaConfigDigitalizacao
        {
            Catalogo = catalogo,
            // T7: "Testar agora" abre a prévia (modal sobre as Configurações), que reserva o motor — a bandeja recebe "em
            // andamento" enquanto a prévia segura a câmera.
            Testar = formulario =>
            {
                var dono = Application.Current?.Windows.OfType<ConfiguracoesDialog>().FirstOrDefault(w => w.IsVisible)
                    ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
                DialogoTesteDigitalizacao.Mostrar(dono, formulario, catalogo, () => Servico.Reservar());
                return Task.CompletedTask;
            },
            EscolherPasta = EscolherPasta,
            VerificarPasta = new VerificadorDePasta().Verificar,
            AtalhoDisponivel = atalho.EstaDisponivel,
            Aplicar = AplicarConfig,
            ConflitoAtual = () => atalho.Conflito,
            // Revisão final I12: caixa de captura em foco = atalho fora do Windows; o ícone mostra o estado real.
            SuspenderAtalho = atalho.Suspender,
            RetomarAtalho = () => { atalho.Retomar(); _vm.Atualizar(); },
        };
    }

    public ConfigRapida LerConfig() => ConfigRapida.De(_config.DigitalizacaoRapida);

    /// Atalho global, clique no ícone e `--digitalizar`: o motor decide (1 clique / lote / finalizar o lote).
    public void Acionar() => _ = Servico.AcionarAsync();

    private string? AplicarConfig(ConfigRapida c)
    {
        string? avisoDoRun = null;
        try { _inicio?.Aplicar(c.IniciarComWindows); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            CrashLog.Append(ex);
            avisoDoRun = "Não foi possível alterar \"Iniciar com o Windows\" (sem acesso ao registro do usuário).";
        }
        _atalho!.Aplicar(c.Atalho, avisar: false);
        _vm.Atualizar();
        return _atalho.Conflito ?? avisoDoRun;
    }

    private static string? EscolherPasta(string? inicial)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = "Pasta das digitalizações" };
        if (inicial is not null && Directory.Exists(inicial)) d.InitialDirectory = inicial;
        var dono = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        bool? ok = dono is null ? d.ShowDialog() : d.ShowDialog(dono);
        return ok == true ? d.FolderName : null;
    }

    /// Abre o Explorer na pasta com o arquivo selecionado (botão "Abrir pasta" do toast, clique no balão).
    public static void MostrarNaPasta(string caminhoDoArquivo)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", RoteadorDeAtivacaoDoToast.ArgumentosDoExplorer(caminhoDoArquivo)) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { CrashLog.Append(ex); }
    }

    /// Desinstalação (`--limpar-notificacoes`, chamado pelo [UninstallRun] do mpdf.iss): apaga o registro do toast
    /// (AUMID + servidor COM do ativador + ícone em cache, gravados no HKCU/LocalAppData pelo
    /// ToastNotificationManagerCompat na 1ª notificação) e o valor do Run. Nunca lança.
    public static void LimparNotificacoes()
    {
        try { ToastNotificationManagerCompat.Uninstall(); }
        catch (Exception ex) { CrashLog.Append(ex); }
        try { new RegistroRunHkcu().Apagar(InicializacaoComWindows.NomeDoValor); }
        catch (Exception ex) { CrashLog.Append(ex); }
    }

    /// Ao sair: um lote em andamento é FINALIZADO (salva as páginas já capturadas) antes de o processo terminar.
    public void Encerrar(TimeSpan prazo)
    {
        try { Task.Run(() => Servico.EncerrarAsync()).Wait(prazo); }
        catch (AggregateException ex) { CrashLog.Append(ex); }
    }

    public void Dispose()
    {
        if (_liberado) return;
        _liberado = true;
        ServicosDaConfigDigitalizacao.Atual = null;
        if (_atalho is { } a)
        {
            a.Pressionado -= Acionar;
            try { a.Dispose(); } catch (Exception ex) { CrashLog.Append(ex); }
        }
        try { _bandeja?.Dispose(); } catch (Exception ex) { CrashLog.Append(ex); }
    }

    /// O notificador nasce antes do ícone (o ícone precisa do VM, que precisa do motor, que precisa do notificador).
    private sealed class BalaoAdiado : IBalaoDaBandeja
    {
        public IBalaoDaBandeja? Alvo { get; set; }
        public void Mostrar(string titulo, string texto, bool erro, string? caminhoAoClicar) =>
            Alvo?.Mostrar(titulo, texto, erro, caminhoAoClicar);
    }
}
