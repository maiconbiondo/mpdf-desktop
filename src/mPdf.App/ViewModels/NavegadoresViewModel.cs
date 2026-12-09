using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.App.Services.Navegadores;

namespace mPdf.App.ViewModels;

/// Seção "Navegadores e leitor padrão" da aba Geral das Configurações (v2.22.0). Mostra se o mPDF é o leitor padrão
/// (reconferido quando a janela volta a ficar ativa), leva à tela do Windows para escolhê-lo e liga/desliga as
/// políticas dos navegadores rodando `mPdf.App.exe --navegadores=...` elevado (UAC). O estado da chave é SEMPRE o lido
/// do registro: depois de cada tentativa (inclusive UAC recusado) ela volta ao que o registro diz.
public sealed partial class NavegadoresViewModel : ObservableObject
{
    public const string DicaDoDownload =
        "No Chrome e no Edge o PDF é baixado: clique no download para abri-lo no mPDF. Para abrir sozinho daqui em diante, " +
        "no menu \"…\" do download escolha \"Sempre abrir arquivos deste tipo\".";

    public const string ComoEscolher =
        "Na tela do Windows, escolha o mPDF para o tipo .pdf (\"Definir padrão\").";

    private readonly ServicosDeNavegadores _servicos;
    private readonly Action<Exception> _logCrash;
    private bool _sincronizando;

    public NavegadoresViewModel(ServicosDeNavegadores servicos, Action<Exception>? logCrash = null)
    {
        _servicos = servicos;
        _logCrash = logCrash ?? CrashLog.Append;
        Reconferir();
    }

    /// Produção: os serviços do Windows postos pelo App; testes/sondas: inertes (nada real é lido nem alterado).
    public static NavegadoresViewModel CriarPadrao() => new(ServicosDeNavegadores.Atual ?? ServicosDeNavegadores.Inertes());

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextoLeitorPadrao))]
    private bool leitorPadraoEhMpdf;

    public string TextoLeitorPadrao => "O mPDF é o leitor padrão de PDF: " + (LeitorPadraoEhMpdf ? "Sim" : "Não");

    /// A chave "PDFs clicados no navegador abrem no mPDF". Mudada pela pessoa = roda o comando elevado.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeAlterar))]
    private bool navegadoresLigados;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeAlterar))]
    private bool ocupado;

    /// O instalador registrou o mPDF como leitor (task fileassoc). Sem isso a chave só pode DESLIGAR (ligar faria o
    /// navegador baixar o PDF para o leitor antigo) — ver <see cref="AvisoNaoRegistrado"/>.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PodeAlterar))]
    [NotifyPropertyChangedFor(nameof(AvisoNaoRegistrado))]
    private bool mpdfRegistrado;

    public bool PodeAlterar => !Ocupado && (MpdfRegistrado || NavegadoresLigados);

    public const string TextoNaoRegistrado =
        "O mPDF não está registrado como leitor de PDF neste computador, então não aparece na tela do Windows. " +
        "Reinstale o mPDF com a opção \"Registrar o mPDF como opção para abrir arquivos PDF\".";

    public string? AvisoNaoRegistrado => MpdfRegistrado ? null : TextoNaoRegistrado;

    /// Janela dona do prompt do UAC (o diálogo põe o próprio hwnd): sem ela o prompt pode abrir atrás.
    public Func<IntPtr> JanelaDona { get; set; } = () => IntPtr.Zero;

    /// Resultado da última tentativa (aviso de reabrir o navegador, UAC recusado, erro).
    [ObservableProperty] private string? mensagem;

    /// Navegadores com a política contrária posta por outro administrador.
    [ObservableProperty] private string? avisoBloqueio;

    /// A aplicação em curso (os testes aguardam por ela).
    public Task? Aplicacao { get; private set; }

    /// Relê o registro e a associação do .pdf. Chamado ao abrir e quando a janela volta a ficar ativa.
    public void Reconferir()
    {
        if (Ocupado) return;
        _sincronizando = true;
        try
        {
            LeitorPadraoEhMpdf = Ler(_servicos.LerLeitorPadrao, SituacaoLeitorPadrao.SemAssociacao) == SituacaoLeitorPadrao.Mpdf;
            var politicas = Ler(_servicos.LerPoliticas, EstadoDosNavegadores.Desligado);
            NavegadoresLigados = politicas.Ligado;
            MpdfRegistrado = politicas.MpdfRegistrado;
            OnPropertyChanged(nameof(PodeAlterar));
            AvisoBloqueio = politicas.NavegadoresBloqueados.Count == 0
                ? null
                : $"Em {string.Join(" e ", politicas.NavegadoresBloqueados)}, outro administrador definiu o contrário; o mPDF não altera essa regra.";
        }
        finally { _sincronizando = false; }
    }

    private T Ler<T>(Func<T> ler, T seFalhar)
    {
        try { return ler(); }
        catch (Exception ex) { _logCrash(ex); return seFalhar; }
    }

    [RelayCommand]
    private void TornarPadrao() => _servicos.AbrirUri(_servicos.UriDaTelaDePadroes);

    partial void OnNavegadoresLigadosChanged(bool value)
    {
        if (_sincronizando) return;
        Aplicacao = AplicarAsync(value);
    }

    private async Task AplicarAsync(bool ligar)
    {
        Ocupado = true;
        Mensagem = null;
        bool deuCerto = false;
        try
        {
            IntPtr dona;
            try { dona = JanelaDona(); }
            catch (Exception ex) { _logCrash(ex); dona = IntPtr.Zero; }
            var r = await _servicos.ExecutarElevado(ligar ? ComandoNavegadores.Ligar : ComandoNavegadores.Desligar, dona);
            deuCerto = !r.Cancelado && !r.TempoEsgotado && r.Codigo == LinhaDeComandoNavegadores.CodigoOk;
            Mensagem = r switch
            {
                { Cancelado: true } => "A permissão do Windows não foi dada. Nada mudou.",
                { TempoEsgotado: true } => "Não foi possível confirmar a alteração (o Windows demorou a responder). A chave mostra o estado atual.",
                { Codigo: LinhaDeComandoNavegadores.CodigoOk } => "Pronto. Feche e abra o navegador para valer.",
                { Codigo: LinhaDeComandoNavegadores.CodigoSemPermissao } => "É preciso permissão de administrador. Nada mudou.",
                { Codigo: LinhaDeComandoNavegadores.CodigoNaoRegistrado } => TextoNaoRegistrado,
                _ => $"Não foi possível alterar os navegadores (código {r.Codigo}).",
            };
        }
        catch (Exception ex)
        {
            _logCrash(ex);
            Mensagem = "Não foi possível pedir a permissão do Windows. Nada mudou.";
        }
        finally
        {
            Ocupado = false;
            Reconferir();
            // Só quando o desligar DEU CERTO: recusa/erro já têm a mensagem certa ("Nada mudou").
            if (deuCerto && !ligar && NavegadoresLigados)
                Mensagem = "Parte das regras foi definida por outro administrador e continua valendo.";
        }
    }
}
