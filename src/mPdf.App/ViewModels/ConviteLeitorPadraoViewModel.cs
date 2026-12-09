using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services;
using mPdf.App.Services.Navegadores;
using mPdf.Documents;

namespace mPdf.App.ViewModels;

/// Convite único (v2.22.0): com as políticas dos navegadores ligadas e o mPDF ainda NÃO escolhido como leitor padrão,
/// os PDFs baixados continuam abrindo no leitor antigo. Uma faixa discreta na janela principal convida a escolher.
/// Só o App o cria (fora da linha de comando e da automação) e o avalia quando a janela fica visível — inclusive a
/// primeira vez que a janela escondida na bandeja ("Iniciar com o Windows") aparece.
/// "Agora não" adia <see cref="DiasDeAdiamento"/> dias (gravado no AppConfig): com "Iniciar com o Windows" o mPDF mora
/// no ícone por semanas, então "no próximo início" quase nunca chegaria; e quem abre o mPDF várias vezes ao dia não
/// deve ser cobrado a cada abertura. "Não perguntar de novo" grava para sempre.
public sealed partial class ConviteLeitorPadraoViewModel : ObservableObject
{
    public const int DiasDeAdiamento = 3;

    public const string Texto =
        "Para os PDFs dos navegadores abrirem no mPDF, falta escolhê-lo como leitor padrão do Windows.";

    private readonly ServicosDeNavegadores _servicos;
    private readonly AppConfig _config;
    private readonly Func<DateTimeOffset> _agora;
    private readonly Action<Exception> _logCrash;

    public ConviteLeitorPadraoViewModel(ServicosDeNavegadores servicos, AppConfig config,
        Func<DateTimeOffset>? agora = null, Action<Exception>? logCrash = null)
    {
        _servicos = servicos;
        _config = config;
        _agora = agora ?? (() => DateTimeOffset.Now);
        _logCrash = logCrash ?? CrashLog.Append;
    }

    [ObservableProperty] private bool visivel;

    public static bool DeveConvidar(EstadoDosNavegadores politicas, SituacaoLeitorPadrao leitor, bool naoPerguntar,
        DateTimeOffset? adiadoAte, DateTimeOffset agora) =>
        politicas.Ligado
        && politicas.MpdfRegistrado // sem o registro (task fileassoc) a pessoa não teria o mPDF para escolher
        && leitor != SituacaoLeitorPadrao.Mpdf
        && !naoPerguntar
        && (adiadoAte is null || agora >= adiadoAte);

    /// No início do app (janela normal): decide se mostra. Falha ao ler = não convida (nunca atrapalha a abertura).
    public void Avaliar()
    {
        try
        {
            Visivel = DeveConvidar(_servicos.LerPoliticas(), _servicos.LerLeitorPadrao(),
                _config.NaoConvidarLeitorPadrao, _config.ConviteLeitorPadraoAdiadoAte, _agora());
        }
        catch (Exception ex)
        {
            _logCrash(ex);
            Visivel = false;
        }
    }

    /// A janela passou de escondida para visível (no início normal, ou a primeira vez que a janela escondida na bandeja
    /// aparece: abrir pelo ícone, ou abrir o mPDF/um PDF de novo com ele no ícone). Quem inicia com o Windows também é
    /// convidado; o adiamento e o "não perguntar" continuam valendo, e um convite já na tela não é reavaliado.
    public void AoMostrarJanela()
    {
        if (Visivel) return;
        Avaliar();
    }

    /// Automação que sobe o exe real com o config isolado (MPDF_CONFIG_DIR) nunca vê a faixa (ela desloca o layout medido).
    public static bool PermitidoNesteProcesso(Func<string, string?> variavel) =>
        string.IsNullOrEmpty(variavel("MPDF_CONFIG_DIR"));

    /// A janela voltou a ficar ativa: se a pessoa já escolheu o mPDF, o convite some. Nunca o faz aparecer.
    public void Reconferir()
    {
        if (!Visivel) return;
        try
        {
            if (_servicos.LerLeitorPadrao() == SituacaoLeitorPadrao.Mpdf) Visivel = false;
        }
        catch (Exception ex) { _logCrash(ex); }
    }

    /// Abre a tela do Windows. O convite fica até a pessoa voltar com o mPDF escolhido (Reconferir) ou dispensá-lo.
    [RelayCommand]
    private void EscolherAgora() => _servicos.AbrirUri(_servicos.UriDaTelaDePadroes);

    [RelayCommand]
    private void AgoraNao()
    {
        Visivel = false;
        try { _config.ConviteLeitorPadraoAdiadoAte = _agora().AddDays(DiasDeAdiamento); }
        catch (Exception ex) { _logCrash(ex); }
    }

    [RelayCommand]
    private void NaoPerguntar()
    {
        Visivel = false;
        try { _config.NaoConvidarLeitorPadrao = true; }
        catch (Exception ex) { _logCrash(ex); }
    }
}
