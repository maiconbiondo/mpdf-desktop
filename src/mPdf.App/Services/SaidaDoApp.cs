using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.Services;

/// Revisão final (C1, I1, I2, Minor 4): as decisões de SAÍDA do processo primário, fora do App.OnStartup (que não é
/// testável headless). O App só liga os delegates; a ordem dos passos mora aqui e tem testes com fakes.
///
///  - <see cref="SairAsync"/> ("Sair" no menu do ícone, I2): pergunta pelos documentos pendentes ANTES de encerrar o
///    motor da Digitalização rápida. Cancelar = nada encerrado (o ícone e o atalho continuam vivos). Se mesmo assim a
///    janela não fechar, o motor é reaberto.
///  - <see cref="PrepararParaAtualizarAsync"/> (botão "Atualizar", I1): os documentos já foram resolvidos pelo fluxo de
///    instalação; encerra o motor (salva o lote, solta a câmera) e LIBERA o farol do instalador ANTES do Process.Start
///    — o instalador silencioso não encontra mais o AppMutex preso e não cancela. <see cref="DesfazerPreparo"/> volta
///    atrás se o instalador nem chegou a abrir (UAC recusado).
///  - <see cref="AoPedidoDeAtualizacaoAsync"/> (evento global do instalador, C1): sem pendências nem modal, faz o mesmo
///    preparo e fecha sem perguntar; com pendências, ignora (ver <see cref="PoliticaDeEncerramentoParaAtualizar"/>).
/// Uma saída por vez: um 2º "Sair" (ou o pedido do instalador) durante uma saída em curso não faz nada.
public sealed class SaidaDoApp
{
    private readonly IDigitalizacaoRapida? _motor;
    private readonly Func<bool> _confirmarPendentes;
    private readonly Func<bool> _temPendentes;
    private readonly Func<bool> _modalAberto;
    private readonly Func<bool> _fecharSemPerguntar;
    private readonly Action _liberarFarol;
    private readonly Action _readquirirFarol;
    private readonly Action<Exception> _registrar;
    private bool _saindo;

    public SaidaDoApp(IDigitalizacaoRapida? motor, Func<bool> confirmarPendentes, Func<bool> temPendentes, Func<bool> modalAberto,
        Func<bool> fecharSemPerguntar, Action liberarFarol, Action readquirirFarol, Action<Exception>? registrar = null)
    {
        _motor = motor;
        _confirmarPendentes = confirmarPendentes ?? throw new ArgumentNullException(nameof(confirmarPendentes));
        _temPendentes = temPendentes ?? throw new ArgumentNullException(nameof(temPendentes));
        _modalAberto = modalAberto ?? throw new ArgumentNullException(nameof(modalAberto));
        _fecharSemPerguntar = fecharSemPerguntar ?? throw new ArgumentNullException(nameof(fecharSemPerguntar));
        _liberarFarol = liberarFarol ?? throw new ArgumentNullException(nameof(liberarFarol));
        _readquirirFarol = readquirirFarol ?? throw new ArgumentNullException(nameof(readquirirFarol));
        _registrar = registrar ?? CrashLog.Append;
    }

    /// Uma saída está em curso.
    public bool Saindo => _saindo;

    public async Task<bool> SairAsync()
    {
        if (_saindo) return false;
        _saindo = true;
        bool fechou = false;
        try
        {
            if (!_confirmarPendentes()) return false;
            if (_motor is not null) await _motor.EncerrarAsync();
            fechou = _fecharSemPerguntar();
            if (!fechou) _motor?.Reabrir();
            return fechou;
        }
        finally { if (!fechou) _saindo = false; }
    }

    public async Task PrepararParaAtualizarAsync()
    {
        if (_motor is not null)
        {
            try { await _motor.EncerrarAsync(); }
            catch (Exception ex) { _registrar(ex); }
        }
        try { _liberarFarol(); }
        catch (Exception ex) { _registrar(ex); }
    }

    public void DesfazerPreparo()
    {
        _motor?.Reabrir();
        try { _readquirirFarol(); }
        catch (Exception ex) { _registrar(ex); }
    }

    public async Task<bool> AoPedidoDeAtualizacaoAsync()
    {
        if (_saindo) return false;
        if (!PoliticaDeEncerramentoParaAtualizar.PodeEncerrar(_temPendentes(), _modalAberto()))
        {
            _registrar(new InvalidOperationException(
                "[atualizar] pedido de encerramento do instalador ignorado: documento pendente ou janela modal aberta."));
            return false;
        }
        _saindo = true;
        await PrepararParaAtualizarAsync();
        if (_fecharSemPerguntar()) return true;
        DesfazerPreparo();
        _saindo = false;
        return false;
    }
}
