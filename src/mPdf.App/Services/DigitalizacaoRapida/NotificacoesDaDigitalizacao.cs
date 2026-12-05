using System.IO;
using Microsoft.Toolkit.Uwp.Notifications;

namespace mPdf.App.Services.DigitalizacaoRapida;

public enum AcaoDoToast { Nenhuma, AbrirArquivo, AbrirPasta }

/// Argumentos dos botões do toast ("acao=abrirArquivo;caminho=C:\…", formato do `ToastArguments`). O clique volta pelo
/// `ToastNotificationManagerCompat.OnActivated` — na instância aberta ou num processo novo com `-ToastActivated`.
public static class ArgumentosDoToast
{
    private const string ChaveAcao = "acao", ChaveCaminho = "caminho";

    public static string Montar(AcaoDoToast acao, string caminho) =>
        new ToastArguments().Add(ChaveAcao, Nome(acao)).Add(ChaveCaminho, caminho).ToString();

    /// Argumento ilegível, ação desconhecida ou caminho não absoluto = Nenhuma (nunca lança: vem de fora do processo).
    public static (AcaoDoToast Acao, string? Caminho) Ler(string? argumentos)
    {
        if (string.IsNullOrWhiteSpace(argumentos)) return (AcaoDoToast.Nenhuma, null);
        try
        {
            var a = ToastArguments.Parse(argumentos);
            if (!a.TryGetValue(ChaveAcao, out string? acao) || !a.TryGetValue(ChaveCaminho, out string? caminho)) return (AcaoDoToast.Nenhuma, null);
            if (string.IsNullOrWhiteSpace(caminho) || !Path.IsPathFullyQualified(caminho)) return (AcaoDoToast.Nenhuma, null);
            return acao switch
            {
                "abrirArquivo" => (AcaoDoToast.AbrirArquivo, caminho),
                "abrirPasta" => (AcaoDoToast.AbrirPasta, caminho),
                _ => (AcaoDoToast.Nenhuma, null),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException) { return (AcaoDoToast.Nenhuma, null); }
    }

    private static string Nome(AcaoDoToast a) => a switch
    {
        AcaoDoToast.AbrirArquivo => "abrirArquivo",
        AcaoDoToast.AbrirPasta => "abrirPasta",
        _ => "nenhuma",
    };
}

/// Um toast já decidido (texto + botões), sem tipo do Toolkit — o notificador é testado sem mostrar nada.
public sealed record ConteudoDoToast(string Titulo, IReadOnlyList<string> Linhas, string? ArgumentoAoClicar,
    IReadOnlyList<(string Rotulo, string Argumento)> Botoes);

/// Toast do Windows atrás de interface (os testes nunca mostram um toast de verdade).
public interface IExibidorDeToast
{
    /// False = notificações desligadas (usuário/política de grupo) ou indisponíveis — usar o balão da bandeja.
    bool Disponivel { get; }

    void Mostrar(ConteudoDoToast conteudo);
}

/// O balão do ícone da bandeja (fallback; no Windows 10/11 vira um toast simples, sem botões).
public interface IBalaoDaBandeja
{
    /// `caminhoAoClicar` = o que o clique no balão abre (a pasta, com o arquivo selecionado).
    void Mostrar(string titulo, string texto, bool erro, string? caminhoAoClicar);
}

/// Produção: `ToastNotificationManagerCompat` (Microsoft.Toolkit.Uwp.Notifications). Desempacotado, o próprio Toolkit
/// grava o AUMID/CLSID em HKCU na 1ª exibição (sem atalho no Menu Iniciar); a limpeza é
/// `ToastNotificationManagerCompat.Uninstall()` (`--limpar-notificacoes`, chamado pela desinstalação).
public sealed class ExibidorDeToastCompat : IExibidorDeToast
{
    public bool Disponivel
    {
        get
        {
            try { return ToastNotificationManagerCompat.CreateToastNotifier().Setting == Windows.UI.Notifications.NotificationSetting.Enabled; }
            catch (Exception) { return false; }
        }
    }

    public void Mostrar(ConteudoDoToast conteudo)
    {
        var b = new ToastContentBuilder();
        if (conteudo.ArgumentoAoClicar is { } arg) AdicionarArgumentos(b, arg);
        b.AddText(conteudo.Titulo);
        foreach (var l in conteudo.Linhas.Take(2)) b.AddText(l);
        foreach (var (rotulo, argumento) in conteudo.Botoes)
        {
            var botao = new ToastButton().SetContent(rotulo);
            foreach (var (k, v) in ToastArguments.Parse(argumento)) botao.AddArgument(k, v);
            b.AddButton(botao);
        }
        b.Show();
    }

    private static void AdicionarArgumentos(ToastContentBuilder b, string argumento)
    {
        foreach (var (k, v) in ToastArguments.Parse(argumento)) b.AddArgument(k, v);
    }
}

/// Digitalizar (Tarefa 6): o que o usuário vê no fim de cada Digitalização rápida. Toast com botões quando dá; senão
/// (notificações desligadas por política, ou o toast falhou) o balão da bandeja — nunca fica sem aviso.
public sealed class NotificadorDigitalizacao : INotificadorDigitalizacao
{
    public const string TituloSalva = "Digitalização salva";
    public const string TituloGeral = "Digitalização rápida";

    private readonly IExibidorDeToast _toast;
    private readonly IBalaoDaBandeja? _balao;
    private readonly Action<Exception> _registrarFalha;

    public NotificadorDigitalizacao(IExibidorDeToast toast, IBalaoDaBandeja? balao, Action<Exception>? registrarFalha = null)
    {
        _toast = toast ?? throw new ArgumentNullException(nameof(toast));
        _balao = balao;
        _registrarFalha = registrarFalha ?? CrashLog.Append;
    }

    public void Salva(string caminho, string? aviso)
    {
        var nome = Path.GetFileName(caminho);
        var linhas = aviso is null ? new[] { caminho } : new[] { aviso };
        var conteudo = new ConteudoDoToast($"{TituloSalva} — {nome}", linhas,
            ArgumentosDoToast.Montar(AcaoDoToast.AbrirArquivo, caminho),
            [("Abrir arquivo", ArgumentosDoToast.Montar(AcaoDoToast.AbrirArquivo, caminho)),
             ("Abrir pasta", ArgumentosDoToast.Montar(AcaoDoToast.AbrirPasta, caminho))]);
        Enviar(conteudo, TituloSalva, aviso is null ? nome : $"{nome}\n{aviso}", erro: false, caminho);
    }

    public void Erro(string mensagem) =>
        Enviar(new ConteudoDoToast(TituloGeral, [mensagem], null, []), TituloGeral, mensagem, erro: true, null);

    public void Aviso(string mensagem) =>
        Enviar(new ConteudoDoToast(TituloGeral, [mensagem], null, []), TituloGeral, mensagem, erro: false, null);

    private void Enviar(ConteudoDoToast conteudo, string tituloBalao, string textoBalao, bool erro, string? caminho)
    {
        try
        {
            if (_toast.Disponivel)
            {
                _toast.Mostrar(conteudo);
                return;
            }
        }
        catch (Exception ex) { _registrarFalha(ex); }
        try { _balao?.Mostrar(tituloBalao, textoBalao, erro, caminho); }
        catch (Exception ex) { _registrarFalha(ex); }
    }
}
