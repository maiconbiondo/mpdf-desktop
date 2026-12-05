using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.ViewModels;

/// Digitalizar (Tarefa 6): o ícone da bandeja — dica (tooltip) com o estado, e os comandos do clique e do menu:
/// Digitalizar agora / Cancelar lote (só com lote ativo) / Abrir mPDF / Configurações de digitalização / Sair.
/// O host WPF (BandejaDoWindows, H.NotifyIcon) só liga estes comandos e propriedades; tudo aqui é testável sem ícone.
public sealed partial class BandejaViewModel : ObservableObject
{
    private readonly IDigitalizacaoRapida _servico;
    private readonly Action _abrirMpdf;
    private readonly Action _abrirConfiguracoes;
    private readonly Func<Task> _sair;
    private readonly Func<AtalhoTeclado?> _atalho;
    private readonly Action<Action> _naUi;
    private readonly Func<bool> _modalAberto;

    /// `modalAberto` (revisão final, Minor 4): o modal do app não desabilita a janela só-de-mensagens do ícone — com um
    /// diálogo modal aberto (Digitalizar, Assinar, Configurações), "Configurações de digitalização" e "Sair" ficam
    /// desabilitados (um 2º diálogo aninhado, ou fechar a janela por baixo de um modal, quebravam o chamador).
    public BandejaViewModel(IDigitalizacaoRapida servico, Action abrirMpdf, Action abrirConfiguracoes, Func<Task> sair,
        Func<AtalhoTeclado?> atalho, Action<Action>? naUi = null, Func<bool>? modalAberto = null)
    {
        _modalAberto = modalAberto ?? (() => false);
        _servico = servico ?? throw new ArgumentNullException(nameof(servico));
        _abrirMpdf = abrirMpdf;
        _abrirConfiguracoes = abrirConfiguracoes;
        _sair = sair;
        _atalho = atalho;
        _naUi = naUi ?? (a => a());
        _servico.EstadoMudou += () => _naUi(Atualizar);
        Atualizar();
    }

    /// Texto do tooltip (o Windows corta em 127 caracteres).
    [ObservableProperty] private string dica = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelarLoteCommand))]
    private bool loteAtivo;

    /// Digitalizando, lote, salvando ou a prévia do teste segurando o aparelho — o host troca o ícone pela variante
    /// "ocupado" (o clique, nesses estados, só recebe "em andamento").
    [ObservableProperty] private bool ocupado;

    public static string TextoDaDica(EstadoDaDigitalizacaoRapida estado, int paginas, AtalhoTeclado? atalho)
    {
        var t = estado switch
        {
            EstadoDaDigitalizacaoRapida.Digitalizando => "mPDF — digitalizando…",
            EstadoDaDigitalizacaoRapida.LoteAtivo => $"mPDF — lote: {(paginas == 1 ? "1 página" : $"{paginas} páginas")}\nClique para finalizar",
            EstadoDaDigitalizacaoRapida.Salvando => "mPDF — salvando o PDF…",
            EstadoDaDigitalizacaoRapida.Testando => "mPDF — testando a digitalização",
            _ => atalho is null ? "mPDF — Digitalização rápida\nClique para digitalizar"
                : $"mPDF — Digitalização rápida\nClique para digitalizar ({atalho})",
        };
        return t.Length <= 127 ? t : t[..127];
    }

    public void Atualizar()
    {
        var estado = _servico.Estado;
        Dica = TextoDaDica(estado, _servico.PaginasNoLote, _atalho());
        LoteAtivo = _servico.LoteAtivo;
        Ocupado = estado != EstadoDaDigitalizacaoRapida.Ocioso;
    }

    /// Clique esquerdo no ícone = o mesmo que o atalho global. Execuções concorrentes PERMITIDAS: quem decide a
    /// reentrada é o motor (2º clique do lote = finalizar; clique durante uma digitalização = aviso "em andamento").
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DigitalizarAgora() => _servico.AcionarAsync();

    [RelayCommand(CanExecute = nameof(LoteAtivo))]
    private Task CancelarLote() => _servico.CancelarLoteAsync();

    [RelayCommand]
    private void AbrirMpdf() => _abrirMpdf();

    /// Sem janela modal aberta (ver o construtor).
    public bool PodeUsarMenuDoApp() => !_modalAberto();

    /// O host chama ao abrir o menu: reavalia "Configurações"/"Sair" (o estado modal muda sem aviso ao VM).
    public void AoAbrirMenu()
    {
        ConfiguracoesCommand.NotifyCanExecuteChanged();
        SairCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(PodeUsarMenuDoApp))]
    private void Configuracoes()
    {
        if (!PodeUsarMenuDoApp()) return;
        _abrirConfiguracoes();
    }

    /// Uma saída por vez (sem execuções concorrentes: o 2º clique em "Sair" durante a saída não faz nada).
    [RelayCommand(CanExecute = nameof(PodeUsarMenuDoApp))]
    private Task Sair() => PodeUsarMenuDoApp() ? _sair() : Task.CompletedTask;
}
