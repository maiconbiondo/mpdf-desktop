using System.IO;
using mPdf.Documents;
using mPdf.Editing;

namespace mPdf.App.Services;

/// Abre PDFs com senha (v2.24). O caminho comum não muda e não paga nada: só quando o PDFium recusa o arquivo é que se
/// verifica se o motivo é a senha. Ver `SenhaDePdf` para o desenho (destravar em memória, proteger ao gravar).
public static class AberturaComSenha
{
    internal const string AvisoSemEdicao =
        "Quem criou este PDF bloqueou a edição. Ele abre só para leitura.";
    internal const string AvisoSenhaDePermissoes =
        "Você abriu com a senha de permissões. Se salvar alterações, é ela que passará a abrir o arquivo.";

    internal const string AvisoSenhaDoAutor =
        "Se salvar alterações, a senha digitada continua abrindo o arquivo, mas a senha de permissões do autor deixa de valer.";
    internal const string AvisoAssinado =
        "Este PDF tem senha e já está assinado. Ele abre só para leitura, para não invalidar a assinatura.";

    /// Lê `path`, desembrulhando PDF em Base64. Falha de disco sobe como está.
    public static byte[] Ler(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return PdfEnvelope.TryUnwrap(bytes, out var desembrulhado) ? desembrulhado : bytes;
    }

    /// Bytes do PDF se `path` for um PDF que exige senha para abrir; senão `null` (o chamador mantém o erro original).
    public static byte[]? LerSePedeSenha(string path)
    {
        try
        {
            byte[] bytes = Ler(path);
            return SenhaDePdf.ExigeSenha(bytes) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static DocumentSession CriarSessao(string path, PdfDestravado aberto,
        long maxRamBytes = DocumentSession.DefaultMaxUndoRamBytes, long maxSpillBytes = DocumentSession.DefaultMaxUndoSpillBytes) =>
        DocumentSession.AbrirProtegido(path, aberto.Bytes,
            new ProtecaoDaSessao(aberto.Original, aberto.SenhaUsada, aberto.Proteger), maxRamBytes, maxSpillBytes);

    /// Aviso (faixa sobre o documento) que a proteção pede, ou `null`.
    public static string? Aviso(PdfDestravado aberto, bool assinado) =>
        assinado ? AvisoAssinado
        : !aberto.PodeEditar ? AvisoSemEdicao
        : aberto.SenhaDeAberturaDesconhecida ? AvisoSenhaDePermissoes
        : aberto.SenhaDePermissoesDesconhecida ? AvisoSenhaDoAutor : null;

    /// Versão síncrona, para imprimir pelo menu do Explorer (instância sem janela principal). `null` = cancelado.
    public static DocumentSession? Abrir(string path, ISenhaDePdfDialogService senhas)
    {
        try { return DocumentSession.Open(path); }
        catch (ArgumentException)
        {
            if (LerSePedeSenha(path) is not { } pdf) throw;
            for (bool incorreta = false; ; incorreta = true)
            {
                if (senhas.PedirSenha(Path.GetFileName(path), incorreta) is not { } senha) return null;
                if (SenhaDePdf.Destravar(pdf, senha) is { } aberto) return CriarSessao(path, aberto);
            }
        }
    }
}
