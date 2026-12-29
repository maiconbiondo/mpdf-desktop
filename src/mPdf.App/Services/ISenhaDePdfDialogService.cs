namespace mPdf.App.Services;

/// Pede a senha de um PDF protegido (v2.24). Produção: `Views.SenhaDePdfDialog`; testes injetam um fake.
public interface ISenhaDePdfDialogService
{
    /// `incorreta` = nova tentativa depois de uma senha errada. `null` = o usuário cancelou.
    string? PedirSenha(string nomeDoArquivo, bool incorreta);
}

public sealed class SenhaDePdfDialogService : ISenhaDePdfDialogService
{
    public string? PedirSenha(string nomeDoArquivo, bool incorreta)
    {
        var dialog = new Views.SenhaDePdfDialog(nomeDoArquivo, incorreta);
        // Sem janela principal visível (imprimir pelo menu do Explorer, app ainda abrindo): centraliza na tela.
        if (System.Windows.Application.Current?.MainWindow is { IsVisible: true } dona && !ReferenceEquals(dona, dialog))
        {
            // Arquivo aberto pelo Explorer com o mPDF minimizado: sem isto a pergunta ficaria escondida com a janela.
            if (dona.WindowState == System.Windows.WindowState.Minimized) dona.WindowState = System.Windows.WindowState.Normal;
            dona.Activate();
            // Assinar em lote pergunta com a janela do lote aberta: a senha tem de ficar na frente dela.
            dialog.Owner = dona.OwnedWindows.OfType<Views.BatchSignDialog>().FirstOrDefault(w => w.IsVisible) ?? dona;
        }
        else
            dialog.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true ? dialog.Senha : null;
    }
}
