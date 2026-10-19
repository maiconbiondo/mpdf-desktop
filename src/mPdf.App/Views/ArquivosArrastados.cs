using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using mPdf.App.Services;
using mPdf.App.ViewModels;

namespace mPdf.App.Views;

/// Task 5 (plano 2026-10-17): arrastar e soltar arquivos do Explorer na janela (tela de boas-vindas OU área do
/// documento). Só a ponte com o WPF: QUAIS arquivos abrir e o aviso dos ignorados ficam em
/// `MainViewModel.AbrirArrastadosAsync` (testado no nível de VM). Arrastos que não são de ARQUIVOS (texto arrastado
/// numa caixa de texto etc.) não são tocados — nem `Effects` nem `Handled`.
internal static class ArquivosArrastados
{
    public static string[] Caminhos(IDataObject? data) =>
        data is not null && data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] caminhos
            ? caminhos
            : [];

    /// Efeito do arrasto: QUALQUER arrasto com ao menos um arquivo -> `Copy` (revisão final M1: decidir pela extensão
    /// aqui devolvia "None" para um PDF de extensão desconhecida, e o OLE nunca chamava o Drop; quem decide o que abre
    /// e avisa os ignorados é `MainViewModel.AbrirArrastadosAsync`). Não é arrasto de arquivo -> null (não mexe).
    internal static DragDropEffects? Efeito(IDataObject? data) =>
        Caminhos(data).Length > 0 ? DragDropEffects.Copy : null;

    public static void AoArrastarPorCima(DragEventArgs e)
    {
        if (Efeito(e.Data) is not { } efeito) return; // não é arrasto de arquivo: deixa como está
        e.Effects = efeito;
        e.Handled = true;
    }

    public static async Task AoSoltarAsync(DragEventArgs e, object? dataContext)
    {
        var caminhos = Caminhos(e.Data);
        if (caminhos.Length == 0) return;
        e.Handled = true;
        if (dataContext is MainViewModel vm) await vm.AbrirArrastadosAsync(caminhos);
    }
}
