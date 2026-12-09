namespace mPdf.App.Services.Navegadores;

public enum ComandoNavegadores
{
    Nenhum,
    Ligar,
    Desligar,
    /// O `[Run]` do instalador: liga, a menos que alguém tenha desligado antes (ver <see cref="GravadorDePoliticas.AplicarNaInstalacao"/>).
    Instalacao,
    Invalido,
}

/// Resultado do modo de linha de comando: código de saída + UMA linha ASCII (stdout se ok, stderr se erro).
public sealed record ResultadoDaLinhaDeComando(int Codigo, string Linha, bool Erro);

/// `mPdf.App.exe --navegadores=ligar|desligar|instalacao` — o ÚNICO lugar que grava as políticas dos navegadores
/// (instalador, desinstalador, RMM e a chave das Configurações, elevada pelo UAC). Precisa de administrador. Roda no
/// App.OnStartup ANTES de tudo (sem janela, sem instância única, sem bandeja) e sai com o código:
///  0 = ok (inclusive "mantido desligado" e políticas de outro dono preservadas — a linha diz quais);
///  1 = erro inesperado; 2 = argumento inválido; 3 = o mPDF não está registrado como leitor de PDF (instalado sem a
///  task fileassoc: ligar só faria o navegador baixar o PDF para o leitor antigo) — nada é gravado;
///  5 = sem permissão de administrador (ERROR_ACCESS_DENIED).
/// Decisões puras e testáveis com o registro falso; o App só escreve a linha e encerra.
public static class LinhaDeComandoNavegadores
{
    public const string Prefixo = "--navegadores";
    public const int CodigoOk = 0;
    public const int CodigoErro = 1;
    public const int CodigoArgumentoInvalido = 2;
    public const int CodigoNaoRegistrado = 3;
    public const int CodigoSemPermissao = 5;

    public static ComandoNavegadores Ler(IReadOnlyList<string> args)
    {
        foreach (var bruto in args)
        {
            var a = bruto?.Trim() ?? "";
            if (string.Equals(a, Prefixo, StringComparison.OrdinalIgnoreCase)) return ComandoNavegadores.Invalido;
            if (!a.StartsWith(Prefixo + "=", StringComparison.OrdinalIgnoreCase)) continue;
            return a[(Prefixo.Length + 1)..].ToLowerInvariant() switch
            {
                "ligar" => ComandoNavegadores.Ligar,
                "desligar" => ComandoNavegadores.Desligar,
                "instalacao" => ComandoNavegadores.Instalacao,
                _ => ComandoNavegadores.Invalido,
            };
        }
        return ComandoNavegadores.Nenhum;
    }

    public static string Argumento(ComandoNavegadores c) => c switch
    {
        ComandoNavegadores.Ligar => Prefixo + "=ligar",
        ComandoNavegadores.Desligar => Prefixo + "=desligar",
        ComandoNavegadores.Instalacao => Prefixo + "=instalacao",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    public static ResultadoDaLinhaDeComando Executar(ComandoNavegadores comando, GravadorDePoliticas gravador)
    {
        if (comando is ComandoNavegadores.Nenhum or ComandoNavegadores.Invalido)
            return new(CodigoArgumentoInvalido,
                "mPDF --navegadores: erro=argumento invalido (use --navegadores=ligar|desligar|instalacao)", true);

        var nome = Argumento(comando);
        try
        {
            var r = comando switch
            {
                ComandoNavegadores.Ligar => gravador.Ligar(),
                ComandoNavegadores.Desligar => gravador.Desligar(),
                _ => gravador.AplicarNaInstalacao(),
            };
            if (r.NaoRegistrado)
                return new(CodigoNaoRegistrado,
                    $"mPDF {nome}: erro=mPDF nao registrado como leitor de PDF (reinstale com a tarefa fileassoc); nada mudou", true);
            return new(CodigoOk, $"mPDF {nome}: {Descrever(r)}", false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(CodigoSemPermissao, $"mPDF {nome}: erro=sem permissao (execute como administrador)", true);
        }
        catch (Exception ex)
        {
            return new(CodigoErro, $"mPDF {nome}: erro={Ascii(ex.Message)}", true);
        }
    }

    private static string Descrever(ResultadoDaGravacao r)
    {
        if (r.Ignorado) return "ok mantido desligado (desligado antes pelo usuario ou administrador)";
        var partes = new List<string> { "ok" };
        if (r.Criados.Count > 0) partes.Add("criados=" + string.Join(",", r.Criados));
        if (r.JaEramDoMpdf.Count > 0) partes.Add("ja-ligados=" + string.Join(",", r.JaEramDoMpdf));
        if (r.Removidos.Count > 0) partes.Add("removidos=" + string.Join(",", r.Removidos));
        if (r.DeOutroDono.Count > 0) partes.Add("de-outro-dono=" + string.Join(",", r.DeOutroDono));
        return string.Join(" ", partes);
    }

    /// A linha vai para o Output do agente do RMM (ConsoleStatus escreve ASCII): troca acentos e o resto por '?'.
    private static string Ascii(string s)
    {
        var normal = s.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normal.Length);
        foreach (var c in normal)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c is >= ' ' and < (char)127 ? c : '?');
        }
        return sb.ToString();
    }
}
