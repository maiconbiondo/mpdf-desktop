using System.Globalization;
using System.Text;

namespace mPdf.Documents;

/// Abrir imagens e textos, Task 3 (2026-10-17): falha ao LER um TXT/CSV antes da conversão (arquivo grande demais,
/// CSV acima dos limites). Mensagem pt-BR pronta para o usuário; o App acrescenta o nome do arquivo.
public sealed class ArquivoDeTextoException : Exception
{
    public ArquivoDeTextoException(string message, Exception? inner = null) : base(message, inner) { }
}

/// Decodificação de arquivos de texto (TXT/CSV) para `string`, sem iText (camada neutra, usada pelo App).
/// Ordem: BOM (UTF-8, UTF-32 LE/BE, UTF-16 LE/BE) -> UTF-8 se os bytes forem UTF-8 válido OU se as sequências
/// multibyte VÁLIDAS forem a grande maioria (>= 90% das sequências não-ASCII; revisão final M8 — um byte 1252 perdido
/// num arquivo UTF-8 vira só um U+FFFD, em vez de todos os acentos virarem "Ã©") -> windows-1252 (o "ANSI" do
/// Windows/Excel pt-BR). O 1252 vem de `CodePagesEncodingProvider.Instance` consultado DIRETO — nunca
/// `Encoding.RegisterProvider` (não muda o comportamento do processo; mesma decisão do motor de SVG).
/// Quebras de linha CRLF e CR viram LF.
public static class DecodificacaoDeTexto
{
    /// Teto do arquivo de texto (bytes). Um TXT de 50 MB já passa de 10.000 páginas A4 — acima disso é recusado
    /// antes de ler.
    public const int MaxBytes = 50 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8Estrito = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static Encoding Windows1252 =>
        CodePagesEncodingProvider.Instance.GetEncoding(1252)
        ?? throw new InvalidOperationException("Página de código 1252 indisponível.");

    /// Lê e decodifica o arquivo. O tamanho é conferido ANTES de ler (um arquivo de vários GB nunca é carregado).
    public static string LerArquivo(string path)
    {
        long tamanho = new FileInfo(path).Length;
        if (tamanho > MaxBytes) throw GrandeDemais();
        return Decodificar(File.ReadAllBytes(path));
    }

    public static string Decodificar(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaxBytes) throw GrandeDemais();
        var codificacao = DetectarCodificacao(bytes, out int bom);
        string texto = codificacao.GetString(bytes, bom, bytes.Length - bom);
        return NormalizarQuebras(texto);
    }

    /// Codificação detectada e o tamanho da BOM (0 se não houver).
    public static Encoding DetectarCodificacao(byte[] bytes, out int bom)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ReadOnlySpan<byte> b = bytes;
        // UTF-32 LE (FF FE 00 00) ANTES do UTF-16 LE (FF FE): a BOM de um começa com a do outro.
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00])) { bom = 4; return new UTF32Encoding(false, false); }
        if (b.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF])) { bom = 4; return new UTF32Encoding(true, false); }
        if (b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) { bom = 3; return Encoding.UTF8; }
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) { bom = 2; return Encoding.Unicode; }
        if (b.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) { bom = 2; return Encoding.BigEndianUnicode; }
        bom = 0;
        return Utf8Predominante(b) ? Encoding.UTF8 : Windows1252; // Encoding.UTF8: byte inválido -> U+FFFD
    }

    /// Fração mínima de sequências multibyte válidas (entre as não-ASCII) para ler como UTF-8.
    private const double MaioriaUtf8 = 0.9;

    private static bool Utf8Predominante(ReadOnlySpan<byte> b)
    {
        if (System.Text.Ascii.IsValid(b)) return true;
        try { Utf8Estrito.GetCharCount(b); return true; }
        catch (DecoderFallbackException) { }
        long validas = 0, invalidas = 0;
        while (!b.IsEmpty)
        {
            int ascii = IndiceDoPrimeiroNaoAscii(b);
            b = b[ascii..];
            if (b.IsEmpty) break;
            var status = Rune.DecodeFromUtf8(b, out _, out int consumidos);
            if (status == System.Buffers.OperationStatus.Done) validas++; else invalidas++;
            b = b[Math.Max(1, consumidos)..];
        }
        return validas > 0 && validas >= MaioriaUtf8 * (validas + invalidas);
    }

    private static int IndiceDoPrimeiroNaoAscii(ReadOnlySpan<byte> b)
    {
        int i = b.IndexOfAnyInRange((byte)0x80, (byte)0xFF);
        return i < 0 ? b.Length : i;
    }

    /// CRLF e CR isolado -> LF (um único passe; texto sem CR volta a mesma instância).
    public static string NormalizarQuebras(string texto)
    {
        if (texto.IndexOf('\r') < 0) return texto;
        var sb = new StringBuilder(texto.Length);
        for (int i = 0; i < texto.Length; i++)
        {
            char c = texto[i];
            if (c == '\r')
            {
                sb.Append('\n');
                if (i + 1 < texto.Length && texto[i + 1] == '\n') i++;
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static ArquivoDeTextoException GrandeDemais() =>
        new($"o arquivo é grande demais para converter (o limite é {MaxBytes / (1024 * 1024)} MB).");
}

/// CSV lido: `Preambulo` = linhas de TÍTULO antes do cabeçalho (extrato/relatório de banco ou ERP: "Extrato, conta
/// 1234-5"), já como texto (campos não vazios juntados); `Linhas` = a tabela a partir do cabeçalho.
public sealed record CsvLido(IReadOnlyList<string> Preambulo, IReadOnlyList<IReadOnlyList<string>> Linhas);

/// Leitura de CSV (texto já decodificado) em linhas de células — a 1ª linha da tabela é o cabeçalho (o chamador decide
/// se a trata como tal). Regras:
/// - `sep=X` na 1ª linha (o Excel grava) define o separador e a linha é descartada;
/// - senão o separador (`;`, `,` ou tab) é DETECTADO nas primeiras `LinhasDeAmostra` linhas, aspas respeitadas, pela
///   MODA do nº de colunas (revisão final I3 — antes valia a largura da 1ª linha, e um título com vírgula antes do
///   cabeçalho fazia a `,` vencer e partir "1.234,56"): para cada candidato, a largura mais frequente na amostra (só
///   larguras >= 2; empate -> a que aparece primeiro) e quantas linhas a têm; vence o de mais linhas na moda; empate
///   -> `;` (Excel pt-BR), depois `,`, depois tab; nenhum válido (coluna única) -> `;`. A largura de uma linha ignora
///   campos vazios no FIM (exportação que termina toda linha com `;` não muda a moda);
/// - vírgula DECIMAL não é separador: se a `,` venceria com moda 2 e a maioria das linhas na moda é um número pt-BR
///   partido na vírgula ("1,50" -> "1" | "50"), a `,` sai da disputa. Decisão: um CSV genuíno de 2 colunas de inteiros
///   separados por vírgula ("1,2") também cai nessa regra e vira coluna única — o texto aparece INTEIRO ("1,2"), só
///   sem a divisão; o contrário (partir um valor monetário em duas células) adulteraria o dado;
/// - preâmbulo: as linhas do começo (dentro da amostra) mais estreitas que a moda são TÍTULO, não tabela — saem em
///   `CsvLido.Preambulo` (linhas vazias descartadas) e o cabeçalho é a 1ª linha com a largura da moda (ou maior);
/// - aspas RFC 4180: campo entre aspas pode conter separador e quebra de linha, `""` é uma aspa; aspa no meio de
///   um campo sem aspas é literal; aspas não fechadas até o fim viram o resto do texto (nunca exceção);
/// - linhas vazias no FIM são descartadas; campos vazios no fim de cada linha são descartados (revisão M5: coluna
///   vazia final em TODAS as linhas some; nem conta no limite) e as linhas irregulares são completadas com "" até a
///   mais larga;
/// - limites (`MaxLinhas`, `MaxColunas`, `MaxCaracteresPorCelula`) -> `ArquivoDeTextoException` pt-BR. São os
///   mesmos números do motor (`IPdfEditor.CsvParaPdf`), conferidos por teste no App.
public static class LeitorCsv
{
    public const int MaxLinhas = 100_000;
    /// Revisão M6: era 50 (recusava planilhas reais de ERP/folha). Acima de ~25 colunas o motor pagina por FAIXAS de
    /// colunas; o teto agora é só trava de recurso.
    public const int MaxColunas = 200;
    public const int MaxCaracteresPorCelula = 5_000;
    public const int LinhasDeAmostra = 20;

    private static readonly char[] Candidatos = [';', ',', '\t'];
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// Número pt-BR partido na vírgula decimal: parte inteira (com milhar opcional, sinal, R$) | só dígitos (+ %).
    private static readonly System.Text.RegularExpressions.Regex ParteInteira = new(
        @"^\s*[-+]?(?:R\$\s?)?[-+]?(?:\d{1,3}(?:\.\d{3})+|\d+)\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex ParteDecimal = new(
        @"^\d+\s?%?\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// Só a tabela (o preâmbulo, se houver, fica de fora — use `LerComPreambulo` para tê-lo).
    public static IReadOnlyList<IReadOnlyList<string>> Ler(string texto) => LerComPreambulo(texto).Linhas;

    public static CsvLido LerComPreambulo(string texto)
    {
        ArgumentNullException.ThrowIfNull(texto);
        var (sep, inicio, moda) = Detectar(texto);
        var registros = Analisar(texto, inicio, sep, int.MaxValue, aplicarLimites: true);

        int p = 0;
        if (moda >= 2)
        {
            while (p < registros.Count && p < LinhasDeAmostra - 1 && Largura(registros[p]) < moda) p++;
            if (p >= registros.Count) p = 0; // nenhuma linha na moda depois do "título": não há título
        }
        var preambulo = new List<string>(p);
        for (int i = 0; i < p; i++)
        {
            string linha = string.Join(sep == '\t' ? "  " : sep + " ", registros[i].Where(c => c.Trim().Length > 0)).Trim();
            if (linha.Length > 0) preambulo.Add(linha);
        }

        int largura = 0;
        for (int i = p; i < registros.Count; i++) largura = Math.Max(largura, registros[i].Length);
        var resultado = new List<IReadOnlyList<string>>(registros.Count - p);
        for (int i = p; i < registros.Count; i++)
        {
            var l = registros[i];
            if (l.Length == largura) { resultado.Add(l); continue; }
            var completa = new string[largura];
            Array.Copy(l, completa, l.Length);
            for (int k = l.Length; k < largura; k++) completa[k] = "";
            resultado.Add(completa);
        }
        return new CsvLido(preambulo, resultado);
    }

    public static char DetectarSeparador(string texto) => Detectar(texto).Sep;

    /// Separador, início do texto (depois da linha `sep=`) e a moda da largura das linhas da amostra com ele.
    private static (char Sep, int Inicio, int Moda) Detectar(string texto)
    {
        if (LinhaSep(texto, out char declarado, out int fim))
            return (declarado, fim, Moda(Analisar(texto, fim, declarado, LinhasDeAmostra, aplicarLimites: false)).Moda);

        char melhor = ';';
        int melhorPontos = 0, melhorModa = 1;
        foreach (char c in Candidatos)
        {
            var amostra = Analisar(texto, 0, c, LinhasDeAmostra, aplicarLimites: false);
            var (moda, pontos) = Moda(amostra);
            if (moda < 2) continue;
            if (c == ',' && moda == 2 && VirgulaDecimal(amostra)) continue;
            if (pontos > melhorPontos) { melhor = c; melhorPontos = pontos; melhorModa = moda; } // '>': empate fica com o anterior
        }
        return (melhor, 0, melhorModa);
    }

    /// Largura mais frequente (>= 2; empate -> a que aparece primeiro) e quantas linhas a têm. Nenhuma linha com 2+
    /// colunas -> (1, 0).
    private static (int Moda, int Pontos) Moda(List<string[]> amostra)
    {
        var contagem = new Dictionary<int, int>();
        var ordem = new List<int>();
        foreach (var l in amostra)
        {
            int w = Largura(l);
            if (w < 2) continue;
            if (!contagem.TryAdd(w, 1)) contagem[w]++;
            else ordem.Add(w);
        }
        int moda = 1, pontos = 0;
        foreach (int w in ordem)
            if (contagem[w] > pontos) { moda = w; pontos = contagem[w]; }
        return (moda, pontos);
    }

    /// A maioria das linhas de 2 campos é um número pt-BR partido na vírgula ("1" | "50", "1.234" | "56", "-3" | "5")?
    private static bool VirgulaDecimal(List<string[]> amostra)
    {
        int naModa = 0, partidas = 0;
        foreach (var l in amostra)
        {
            if (Largura(l) != 2) continue;
            naModa++;
            if (ParteInteira.IsMatch(l[0]) && ParteDecimal.IsMatch(l[1])) partidas++;
        }
        return naModa > 0 && partidas * 2 >= naModa;
    }

    /// Nº de colunas de uma linha sem contar os campos vazios do fim (mínimo 1).
    private static int Largura(string[] linha)
    {
        int w = linha.Length;
        while (w > 1 && linha[w - 1].Length == 0) w--;
        return Math.Max(1, w);
    }

    /// `sep=X` (ou `"sep=X"`) sozinho na 1ª linha. `fim` = índice logo após a quebra de linha.
    private static bool LinhaSep(string texto, out char sep, out int fim)
    {
        sep = '\0'; fim = 0;
        int nl = texto.IndexOfAny(['\n', '\r']);
        string primeira = (nl < 0 ? texto : texto[..nl]).Trim(' ');
        if (primeira.Length >= 2 && primeira[0] == '"' && primeira[^1] == '"') primeira = primeira[1..^1];
        if (primeira.Length != 5 || !primeira.StartsWith("sep=", StringComparison.OrdinalIgnoreCase)) return false;
        sep = primeira[4];
        if (nl < 0) fim = texto.Length;
        else fim = nl + (texto[nl] == '\r' && nl + 1 < texto.Length && texto[nl + 1] == '\n' ? 2 : 1);
        return true;
    }

    private static List<string[]> Analisar(string t, int inicio, char sep, int maxRegistros, bool aplicarLimites)
    {
        var registros = new List<string[]>();
        var campos = new List<string>();
        var campo = new StringBuilder();
        int linhasVaziasPendentes = 0;
        int i = inicio, n = t.Length;

        void FecharCampo()
        {
            if (aplicarLimites && campo.Length > MaxCaracteresPorCelula) throw CelulaGrande();
            if (aplicarLimites && campos.Count >= MaxColunas)
            {
                // além do limite só cabem campos VAZIOS (descartados: são colunas vazias do fim) — revisão M5
                if (campo.Length > 0) throw ColunasDemais();
                return;
            }
            campos.Add(campo.ToString());
            campo.Clear();
        }

        void FecharRegistro(bool vazio)
        {
            if (vazio) { linhasVaziasPendentes++; campos.Clear(); return; }
            for (; linhasVaziasPendentes > 0; linhasVaziasPendentes--) Adicionar([""]);
            if (aplicarLimites)
            {
                int w = campos.Count;
                while (w > 1 && campos[w - 1].Length == 0) w--; // campos vazios do fim saem (revisão M5)
                if (w < campos.Count) campos.RemoveRange(w, campos.Count - w);
            }
            Adicionar(campos.ToArray());
            campos.Clear();
        }

        void Adicionar(string[] r)
        {
            if (aplicarLimites && registros.Count >= MaxLinhas) throw LinhasDemais();
            registros.Add(r);
        }

        while (i < n && registros.Count < maxRegistros)
        {
            bool comAspas = false;
            if (t[i] == '"')
            {
                comAspas = true;
                i++;
                while (i < n)
                {
                    char c = t[i];
                    if (c == '"')
                    {
                        if (i + 1 < n && t[i + 1] == '"') { campo.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    if (c == '\r') { campo.Append('\n'); i += i + 1 < n && t[i + 1] == '\n' ? 2 : 1; }
                    else { campo.Append(c); i++; }
                    if (aplicarLimites && campo.Length > MaxCaracteresPorCelula) throw CelulaGrande();
                }
            }
            // resto do campo (sem aspas, ou texto colado depois da aspa de fechamento — leniente)
            while (i < n)
            {
                char c = t[i];
                if (c == sep || c == '\n' || c == '\r') break;
                campo.Append(c);
                i++;
                if (aplicarLimites && campo.Length > MaxCaracteresPorCelula) throw CelulaGrande();
            }

            bool vazio = !comAspas && campos.Count == 0 && campo.Length == 0;
            if (i >= n)
            {
                if (!(vazio)) { FecharCampo(); FecharRegistro(false); }
                break;
            }
            char d = t[i];
            if (d == sep)
            {
                FecharCampo();
                i++;
                // separador no fim do texto: o campo vazio final passa pela MESMA checagem (revisão M5)
                if (i >= n) { FecharCampo(); FecharRegistro(false); }
                continue;
            }
            // quebra de linha
            i += d == '\r' && i + 1 < n && t[i + 1] == '\n' ? 2 : 1;
            if (vazio) { FecharRegistro(true); continue; }
            FecharCampo();
            FecharRegistro(false);
        }
        return registros;
    }

    private static ArquivoDeTextoException LinhasDemais() =>
        new($"o CSV tem linhas demais para converter (o limite é {MaxLinhas.ToString("N0", PtBr)} linhas).");

    private static ArquivoDeTextoException ColunasDemais() =>
        new($"o CSV tem colunas demais para converter em PDF (o limite é {MaxColunas} colunas).");

    private static ArquivoDeTextoException CelulaGrande() =>
        new($"o CSV tem uma célula grande demais (o limite é {MaxCaracteresPorCelula.ToString("N0", PtBr)} caracteres por célula).");
}
