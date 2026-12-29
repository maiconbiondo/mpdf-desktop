using mPdf.Editing;

namespace mPdf.App.Services;

/// Senhas de UMA operação que lê vários PDFs (Juntar, Inserir, Assinar em lote; v2.25): pergunta a de cada arquivo que
/// precisa e tenta antes as já digitadas, para não repetir a pergunta quando todos têm a mesma. Vive só durante a
/// operação. Chamar na thread da interface (o diálogo é modal); a criptografia roda no pool.
internal sealed class SenhasDaOperacao(ISenhaDePdfDialogService? dialogo)
{
    private readonly List<string> _digitadas = [];
    private readonly List<string> _soLeitura = []; // abriram um arquivo sem liberar a edição

    internal static string EdicaoBloqueada(string nome) =>
        $"Quem criou '{nome}' bloqueou a edição. Para usar este arquivo aqui, digite a senha de permissões do autor.";

    /// `(false, null)` = o PDF não pede senha. `Cancelado` = o usuário desistiu. Edição bloqueada pelo autor ou PDF que
    /// não dá para destravar: `PdfEditingException` nomeando o arquivo.
    public async Task<(bool Cancelado, PdfDestravado? Aberto)> DestravarAsync(string nome, byte[] pdf)
    {
        try
        {
            if (!await Task.Run(() => SenhaDePdf.ExigeSenha(pdf))) return (false, null);
            foreach (string senha in _digitadas)
                // Só serve se libera a edição: senão pergunta, para o usuário poder dar a senha de permissões.
                if (await Task.Run(() => SenhaDePdf.Destravar(pdf, senha)) is { PodeEditar: true } conhecido) return (false, conhecido);
            // O usuário já respondeu com esta senha a um arquivo bloqueado igual: recusa sem repetir a pergunta (lote).
            foreach (string senha in _soLeitura)
                if (await Task.Run(() => SenhaDePdf.Destravar(pdf, senha)) is not null) throw new PdfEditingException(EdicaoBloqueada(nome));
            for (bool incorreta = false; ; incorreta = true)
            {
                if ((dialogo ?? UiPrompts.CreateSenhaDePdfDialog()).PedirSenha(nome, incorreta) is not { } senha) return (true, null);
                if (await Task.Run(() => SenhaDePdf.Destravar(pdf, senha)) is not { } aberto) continue;
                if (!aberto.PodeEditar)
                {
                    _soLeitura.Add(senha);
                    throw new PdfEditingException(EdicaoBloqueada(nome));
                }
                _digitadas.Add(senha);
                return (false, aberto);
            }
        }
        catch (PdfEditingException ex) when (!ex.Message.Contains(nome, StringComparison.OrdinalIgnoreCase))
        {
            throw new PdfEditingException($"'{nome}': {ex.Message}", ex);
        }
    }
}
