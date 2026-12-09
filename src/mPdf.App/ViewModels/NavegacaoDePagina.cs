namespace mPdf.App.ViewModels;

/// Regras puras do campo "Ir para a página" (barra superior): o que foi digitado vira um número de
/// página válido (1..total) ou `null` (vazio/inválido -> o campo volta à página atual).
public static class NavegacaoDePagina
{
    /// Só dígitos ASCII (com espaços nas pontas tolerados). Fora do intervalo é LIMITADO: 0 -> 1,
    /// acima do total -> última (inclusive números que não cabem num int). Sinais, letras, vírgulas,
    /// espaços no meio e dígitos não-ASCII são inválidos.
    public static int? Interpretar(string? texto, int totalDePaginas)
    {
        if (totalDePaginas < 1 || texto is null) return null;
        var t = texto.Trim();
        if (t.Length == 0) return null;
        foreach (char c in t)
            if (c is < '0' or > '9') return null;

        var semZeros = t.TrimStart('0');
        if (semZeros.Length == 0) return 1;                     // "0", "000"
        if (semZeros.Length > 9) return totalDePaginas;         // não cabe num int: certamente além do fim
        int n = int.Parse(semZeros, System.Globalization.CultureInfo.InvariantCulture);
        return System.Math.Clamp(n, 1, totalDePaginas);
    }
}
