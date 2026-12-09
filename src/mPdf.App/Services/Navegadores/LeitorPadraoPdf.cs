using System.Runtime.InteropServices;
using System.Text;

namespace mPdf.App.Services.Navegadores;

/// De onde vem o ProgId que abre um .pdf para o usuário atual (fonte falsa nos testes).
public interface IFonteDaAssociacaoPdf
{
    /// O ProgId efetivo do .pdf (ex.: "mPDF.Document", "MSEdgePDF"), ou null se não há associação.
    string? ProgIdDoPdf();
}

public enum SituacaoLeitorPadrao
{
    Mpdf,
    Outro,
    SemAssociacao,
}

/// "O mPDF é o leitor padrão de PDF?" e a tela do Windows onde a pessoa o escolhe (o Windows 10/11 não deixa programa
/// nenhum se declarar padrão sozinho).
public static class LeitorPadraoPdf
{
    /// ProgId gravado pelo instalador (task fileassoc) e apontado por Capabilities\FileAssociations\.pdf.
    public const string ProgIdDoMpdf = "mPDF.Document";
    /// Nome do valor em HKLM\Software\RegisteredApplications (instalador).
    public const string NomeRegistrado = "mPDF";

    public static SituacaoLeitorPadrao Situacao(IFonteDaAssociacaoPdf fonte)
    {
        string? progId;
        try { progId = fonte.ProgIdDoPdf(); }
        catch (Exception ex) { CrashLog.Append(ex); return SituacaoLeitorPadrao.SemAssociacao; }
        if (string.IsNullOrWhiteSpace(progId)) return SituacaoLeitorPadrao.SemAssociacao;
        return string.Equals(progId.Trim(), ProgIdDoMpdf, StringComparison.OrdinalIgnoreCase)
            ? SituacaoLeitorPadrao.Mpdf
            : SituacaoLeitorPadrao.Outro;
    }

    /// Windows 11 (21H2/22H2 com a atualização de 2023-04, 23H2+) aceita `registeredAppMachine` e abre direto a página
    /// do mPDF; num Windows 11 sem essa atualização o parâmetro é ignorado e abre a lista. Windows 10: só a lista.
    public static string UriDaTelaDePadroes(Version versaoDoWindows) =>
        versaoDoWindows.Build >= 22000
            ? "ms-settings:defaultapps?registeredAppMachine=" + Uri.EscapeDataString(NomeRegistrado)
            : "ms-settings:defaultapps";
}

/// A associação real: AssocQueryString(ASSOCSTR_PROGID) devolve o ProgId EFETIVO (considera o UserChoice protegido por
/// hash, o UserChoiceLatest do Windows 11 e os padrões da máquina) — ler o UserChoice à mão erraria nesses casos.
public sealed class FonteDaAssociacaoPdfWindows : IFonteDaAssociacaoPdf
{
    private const int AssocStrProgId = 20; // ASSOCSTR_PROGID (Windows 8+)
    private const int SOk = 0;
    private const int SFalse = 1;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(int flags, int str, string pszAssoc, string? pszExtra, StringBuilder? pszOut, ref uint pcchOut);

    public string? ProgIdDoPdf()
    {
        uint tamanho = 0;
        int hr = AssocQueryStringW(0, AssocStrProgId, ".pdf", null, null, ref tamanho);
        if (hr != SFalse && hr != SOk || tamanho == 0) return null;
        var sb = new StringBuilder((int)tamanho);
        hr = AssocQueryStringW(0, AssocStrProgId, ".pdf", null, sb, ref tamanho);
        return hr == SOk ? sb.ToString() : null;
    }
}
