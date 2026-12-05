using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): nome do PDF da Digitalização rápida a partir do padrão da configuração.
/// Tokens (sem diferenciar maiúsculas): `{data}` = yyyy-MM-dd, `{hora}` = HH'h'mm, `{seq}` = número com 3 dígitos (o
/// menor livre na pasta). Token desconhecido fica como está. Caracteres proibidos em nome de arquivo viram "-"; nomes
/// reservados do Windows (CON, PRN, COM1…) ganham "_" na frente. NUNCA sobrescreve: sem `{seq}`, o 2º arquivo do mesmo
/// minuto vira "… (2).pdf", depois "(3)" e assim por diante.
public static partial class NomeDeArquivoDigitalizacao
{
    /// Teto do nome (sem a extensão nem o sufixo " (n)"), folgado para caber em MAX_PATH com uma pasta comum.
    public const int TamanhoMaximoDoNome = 120;

    private const string NomeVazio = "Digitalização";

    [GeneratedRegex(@"\{(data|hora|seq)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    private static readonly HashSet<string> Reservados = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string Expandir(string padrao, DateTime quando, int seq) =>
        Token().Replace(padrao ?? "", m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "data" => quando.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            "hora" => quando.ToString("HH'h'mm", System.Globalization.CultureInfo.InvariantCulture),
            _ => seq.ToString("000", System.Globalization.CultureInfo.InvariantCulture),
        });

    public static string Sanitizar(string nome)
    {
        var invalidos = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder((nome ?? "").Length);
        foreach (var c in nome ?? "") sb.Append(Array.IndexOf(invalidos, c) >= 0 ? '-' : c);
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > TamanhoMaximoDoNome) s = s[..TamanhoMaximoDoNome].TrimEnd('.', ' ');
        if (s.Length == 0) return NomeVazio;
        var raiz = s.Split('.')[0].TrimEnd();
        return Reservados.Contains(raiz) ? "_" + s : s;
    }

    /// "Exemplo: Digitalização 2026-12-04 14h32.pdf" da aba de configurações.
    public static string Exemplo(string padrao, DateTime quando) => NomeBase(padrao, quando, 1) + ".pdf";

    /// Quantos nomes cada laço tenta antes de desistir (revisão final, Minor 6: cada tentativa é um File.Exists, que
    /// numa pasta de rede custa caro).
    public const int TetoDeTentativas = 10_000;

    /// Caminho completo que ainda não existe (`existe` = File.Exists na produção; os testes passam um conjunto).
    /// Lança IOException (pt-BR) se a pasta já tiver nomes demais — o gravador tenta então a pasta de reserva.
    public static string CaminhoLivre(string pasta, string padrao, DateTime quando, Func<string, bool> existe)
    {
        ArgumentNullException.ThrowIfNull(existe);
        var p = Normalizar(padrao);
        if (Token().Matches(p).Any(m => m.Groups[1].Value.Equals("seq", StringComparison.OrdinalIgnoreCase)))
        {
            string? anterior = null;
            for (int seq = 1; seq <= TetoDeTentativas; seq++)
            {
                var nomeSeq = NomeBase(p, quando, seq);
                // O teto de tamanho cortou o {seq}: todo número daria o mesmo nome. Vai para o sufixo " (n)".
                if (nomeSeq == anterior) break;
                anterior = nomeSeq;
                var c = Path.Combine(pasta, nomeSeq + ".pdf");
                if (!existe(c)) return c;
            }
        }
        var nome = NomeBase(p, quando, 1);
        var caminho = Path.Combine(pasta, nome + ".pdf");
        for (int n = 2; existe(caminho); n++)
        {
            if (n > TetoDeTentativas)
                throw new IOException($"Há arquivos demais com esse nome na pasta \"{pasta}\". " +
                    "Mude o nome dos arquivos em Configurações > Digitalização ou escolha outra pasta.");
            caminho = Path.Combine(pasta, $"{nome} ({n}).pdf");
        }
        return caminho;
    }

    private static string NomeBase(string padrao, DateTime quando, int seq) => Sanitizar(Expandir(Normalizar(padrao), quando, seq));

    private static string Normalizar(string? padrao)
    {
        var p = string.IsNullOrWhiteSpace(padrao) ? ConfigRapida.PadraoNomePadrao : padrao.Trim();
        if (p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) p = p[..^4].TrimEnd();
        return p.Length == 0 ? ConfigRapida.PadraoNomePadrao : p;
    }
}
