using System.Windows;

namespace mPdf.App.Services;

/// Decisão do usuário ao fechar um documento SUJO (Task 3, Plano 3a).
public enum CloseConfirmation
{
    Save,
    Discard,
    Cancel,
}

/// Serviço injetável (mesmo padrão de `IFileDialogService`) para o prompt de "salvar antes de
/// fechar?" — abstrai o `MessageBox.Show` real para permitir testar os 3 caminhos (Salvar/Descartar/
/// Cancelar) headless, sem travar a sessão de teste esperando um clique que nunca vem.
public interface IConfirmCloseService
{
    CloseConfirmation Confirm(string documentTitle);

    /// Validação 6b: prompt ÚNICO ao fechar a JANELA com MAIS DE UM documento pendente (sujo ou convertido nunca
    /// salvo) — Salvar todos… / Descartar todos / Cancelar (`MainViewModel.ConfirmCloseAll`). A implementação padrão
    /// responde pelo prompt simples: serve aos fakes de resposta fixa dos testes (e mantém a guarda de
    /// `UiPromptsTestGuard`, que lança em `Confirm`); a produção sobrescreve com o diálogo próprio.
    CloseConfirmation ConfirmAll(IReadOnlyList<string> documentTitles) =>
        Confirm(string.Join(", ", documentTitles));
}

/// Implementação de produção — `MessageBox.Show` com 3 botões (Sim/Não/Cancelar), pt-BR. Mesmo
/// precedente já aberto por `MainViewModel.DefaultNotifyError` (MessageBox direto, sem mediação).
public sealed class MessageBoxConfirmCloseService : IConfirmCloseService
{
    public CloseConfirmation Confirm(string documentTitle)
    {
        var result = MessageBox.Show(
            $"\"{documentTitle}\" tem alterações não salvas.\nDeseja salvar antes de fechar?",
            "mPDF", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        return result switch
        {
            MessageBoxResult.Yes => CloseConfirmation.Save,
            MessageBoxResult.No => CloseConfirmation.Discard,
            _ => CloseConfirmation.Cancel,
        };
    }

    /// Diálogo do tema (`FecharVariosDialog`) com os botões nomeados "Salvar todos…" / "Descartar todos" /
    /// "Cancelar" e a lista dos documentos pendentes. Fechar pelo X/Esc = Cancelar.
    public CloseConfirmation ConfirmAll(IReadOnlyList<string> documentTitles)
    {
        var d = new Views.FecharVariosDialog(documentTitles);
        var dono = Application.Current?.MainWindow;
        if (dono is { IsLoaded: true }) d.Owner = dono;
        d.ShowDialog();
        return d.Escolha;
    }
}
