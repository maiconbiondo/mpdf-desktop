using mPdf.App.ViewModels;
using mPdf.Documents;

namespace mPdf.App.Services;

/// Digitalizar (Tarefa 5): o diálogo de digitalização atrás de uma interface — mesma disciplina de
/// <see cref="IConfiguracoesDialogService"/>. Produção abre <see cref="Views.DialogoDigitalizar"/> (modal, câmera ou
/// scanner reais); os testes injetam um fake com um resultado fixo e nunca abrem janela nem câmera.
/// Usado pelos dois chamadores: <c>MainViewModel.Digitalizar</c> (tela inicial, barra, Ctrl+Shift+D — aba nova) e
/// <c>OrganizerViewModel.InsertScan</c> (Inserir páginas → Digitalizar…).
public interface IDigitalizarDialogService
{
    /// null = cancelado (ou já havia um diálogo de digitalização aberto).
    ResultadoDigitalizacao? Digitalizar(AppConfig? config);
}

/// Produção: abre o diálogo como filho da janela principal. Uma digitalização por vez no app inteiro — a câmera é
/// um recurso exclusivo: um 2º pedido enquanto o diálogo está aberto (outro ponto de entrada, outra aba) devolve
/// null em vez de abrir uma 2ª janela.
public sealed class DigitalizarDialogService : IDigitalizarDialogService
{
    private static bool _aberto;

    public ResultadoDigitalizacao? Digitalizar(AppConfig? config)
    {
        if (_aberto) return null;
        _aberto = true;
        try { return Views.DialogoDigitalizar.Mostrar(System.Windows.Application.Current?.MainWindow, config: config); }
        finally { _aberto = false; }
    }
}
