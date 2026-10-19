using System.Globalization;
using System.Text;

namespace mPdf.Documents;

/// Tamanho/margens da página declarados no RTF (`\paperw \paperh \margl \margr \margt \margb`, em twips), já em
/// pontos. Nulo = o RTF não disse (ou disse algo inválido); o motor usa o padrão (A4, 2,5 cm).
public sealed record ConfiguracaoDePaginaRtf(
    float? LarguraPt, float? AlturaPt,
    float? MargemEsquerdaPt, float? MargemDireitaPt, float? MargemSuperiorPt, float? MargemInferiorPt);

/// RTF pronto para o leitor do WPF, quantos elementos foram tirados (imagens, objetos OLE) e a página declarada.
/// `MarcaDeQuebraDePagina`: o caractere que o saneador pôs no lugar de cada `\page`/`\pagebb` — escolhido entre
/// candidatas que o documento NÃO usa (revisão M3); o App transforma cada ocorrência em quebra de página.
public sealed record RtfSaneado(byte[] Bytes, int ElementosDescartados, ConfiguracaoDePaginaRtf Pagina)
{
    public char MarcaDeQuebraDePagina { get; init; } = SaneadorRtf.PrimeiraMarca;
}

/// Abrir textos, Task 4 (plano 2026-10-17): saneamento do RTF ANTES de `TextRange.Load` (WPF), sem interpretar o
/// texto — é uma passada só pelos bytes, iterativa (nenhuma recursão: aninhamento não estoura a pilha).
///
/// - Grupos REMOVIDOS inteiros: os que contêm, em QUALQUER posição (revisão final I1 — antes só a 1ª palavra do
///   grupo contava, e `{\b0\pict` ou `{ \pict` chegavam ao WPF/GDI+), `\pict` (imagem), `\shppict`/`\nonshppict` (as
///   duas cópias da imagem do Word), `\object` (OLE), `\objdata`, `\fldinst` e `\datafield` (instrução de campo) e os
///   destinos que só carregam dados binários (`\datastore`, `\themedata`, `\colorschememapping`, `\blipuid`). O
///   grupo que some é o ENVOLVENTE da palavra: a saída volta até o `{` dele e o resto é pulado até o `}` que o fecha,
///   então a saída continua equilibrada. No lugar fica `{}` (revisão M11): um grupo vazio encerra a contagem de
///   caracteres substitutos de um `\ucN\uN` imediatamente anterior — sem ele, o leitor comia texto real depois da
///   imagem como "substituto". Palavra removível solta no grupo RAIZ (sem grupo próprio) -> recusa.
///   Motivos, medidos no WPF do .NET 10 (relatório abrir-task-4-report.md): (1) uma imagem com dados malformados faz
///   o `TextRange.Load` recusar o documento INTEIRO (e WMF/EMF chegam ao GDI+ dentro do processo); (2) a instrução
///   de campo é o único caminho do RTF para conteúdo EXTERNO (INCLUDEPICTURE/INCLUDETEXT/LINK/IMPORT) — o WPF de
///   hoje não busca nada, mas tirar a instrução fecha a porta independentemente da versão; o resultado guardado do
///   campo (`\fldrslt`) fica como texto comum; (3) imagens são descartadas nesta versão, de qualquer jeito.
///   `\binN` (N bytes crus, que podem conter chaves) é pulado pelos bytes, nunca interpretado; `\'hh` e `\{ \} \\`
///   não contam como chaves.
/// - Quebra de página: o leitor do WPF DESCARTA `\page` e `\pagebb` (medido). Os dois viram a marca
///   `RtfSaneado.MarcaDeQuebraDePagina` num grupo próprio, que o App transforma em quebra de página. A marca é a 1ª
///   de U+F8E0..U+F8FE (uso privado) que o documento não usa em nenhum `\uN` (revisão M3: com a marca fixa U+E000, um
///   caractere legítimo de fonte de símbolos virava quebra). Nenhuma página de código do Windows (nem as DBCS, cujas
///   áreas do usuário terminam antes de U+F849) produz essa faixa a partir de `\'hh`. Só no corpo — dentro de
///   tabela de estilos, cabeçalho/rodapé ou destinos `\*` a palavra fica como está.
/// - Aninhamento acima de `MaxProfundidade` grupos -> recusa imediata (inclusive dentro de um grupo removido).
/// - Arquivo acima de `MaxBytes` -> recusa (antes de ler, em `LerArquivo`).
///
/// Erros: `ArquivoDeTextoException` com mensagem pt-BR em minúscula (o App acrescenta o nome do arquivo).
public static class SaneadorRtf
{
    /// Teto do arquivo RTF (bytes). Um RTF de texto de 20 MB já passa de milhares de páginas; RTF grande de verdade
    /// é quase sempre imagem embutida, que é descartada.
    public const int MaxBytes = 20 * 1024 * 1024;

    /// Teto de grupos `{` abertos ao mesmo tempo (documentos reais ficam abaixo de 30).
    public const int MaxProfundidade = 512;

    /// Faixa das marcas de quebra de página candidatas (a 1ª que o documento não usa é a escolhida).
    public const char PrimeiraMarca = '\uF8E0';
    public const char UltimaMarca = '\uF8FE';

    /// Grupos removidos inteiros (o envolvente da palavra) e se contam como elemento descartado.
    private static readonly Dictionary<string, bool> Removidos = new(StringComparer.Ordinal)
    {
        ["pict"] = true,
        ["shppict"] = true,
        ["object"] = true,
        ["nonshppict"] = false, // cópia alternativa da mesma imagem do \shppict
        ["objdata"] = false,
        ["fldinst"] = false,
        ["datafield"] = false,
        // destinos \* que só carregam dados binários (pacotes do Word): nada a mostrar, nada a contar
        ["datastore"] = false,
        ["themedata"] = false,
        ["colorschememapping"] = false,
        ["blipuid"] = false,
    };

    /// Destinos fora do corpo do texto (além dos `\*`): `\page`/`\pagebb` dentro deles não é quebra no texto.
    private static readonly HashSet<string> Destinos = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "listtable", "listoverridetable", "revtbl", "rsidtbl",
        "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf", "footnote",
    };

    public static bool PareceRtf(ReadOnlySpan<byte> bytes)
    {
        int i = Inicio(bytes);
        return bytes[i..].StartsWith("{\\rtf"u8);
    }

    private static int Inicio(ReadOnlySpan<byte> b)
    {
        int i = b.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        while (i < b.Length && b[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        return i;
    }

    /// Lê o arquivo conferindo o tamanho ANTES (um arquivo de vários GB nunca é carregado).
    public static byte[] LerArquivo(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw GrandeDemais();
        return File.ReadAllBytes(path);
    }

    public static RtfSaneado Sanear(byte[] rtf)
    {
        ArgumentNullException.ThrowIfNull(rtf);
        if (rtf.Length > MaxBytes) throw GrandeDemais();
        if (!PareceRtf(rtf)) throw new ArquivoDeTextoException("o arquivo não é um documento RTF válido.");

        char marca = EscolherMarca(rtf);
        int marcaComSinal = marca >= 0x8000 ? marca - 0x10000 : marca;
        var bytesDaMarca = Encoding.ASCII.GetBytes($@"{{\uc1\u{marcaComSinal.ToString(CultureInfo.InvariantCulture)}?}}");

        var saida = new MemoryStream(rtf.Length + 64);
        var foraDoTexto = new bool[MaxProfundidade + 1];
        // posição do `{` de cada profundidade aberta: na saída (para truncar) e na entrada (para pular o grupo)
        var abertura = new (long Saida, int Entrada)[MaxProfundidade + 1];
        var pagina = new float?[6];
        // BOM/brancos antes do "{\rtf" ficam de fora (o leitor do WPF quer o RTF no 1º byte).
        int descartados = 0, profundidade = 0, i = Inicio(rtf), n = rtf.Length, copiarDe = i;

        void Copiar(int ate) { if (ate > copiarDe) saida.Write(rtf, copiarDe, ate - copiarDe); copiarDe = ate; }

        while (i < n)
        {
            byte c = rtf[i];
            if (c == '{')
            {
                if (++profundidade > MaxProfundidade) throw Aninhado();
                // o que falta copiar (copiarDe..i) sai verbatim: o `{` cai nesta posição da saída
                abertura[profundidade] = (saida.Length + (i - copiarDe), i);
                var (asterisco, palavra) = PrimeiraPalavra(rtf, i + 1);
                foraDoTexto[profundidade] = foraDoTexto[profundidade - 1] || asterisco ||
                                            (palavra is not null && Destinos.Contains(palavra));
                i++;
            }
            else if (c == '}')
            {
                if (profundidade > 0) profundidade--;
                i++;
            }
            else if (c == '\\')
            {
                if (i + 1 < n && EhLetra(rtf[i + 1]))
                {
                    var (palavra, parametro, fim) = PalavraDeControle(rtf, i);
                    if (palavra == "bin")
                    {
                        i = (int)Math.Min(n, (long)fim + Math.Max(0, parametro ?? 0));
                        continue;
                    }
                    if (Removidos.TryGetValue(palavra, out bool conta))
                    {
                        // sem grupo próprio (palavra solta no grupo raiz): tirar o envolvente seria tirar o documento
                        if (profundidade <= 1) throw Corrompido();
                        Copiar(i);
                        var (posSaida, posEntrada) = abertura[profundidade];
                        saida.SetLength(posSaida);
                        i = copiarDe = PularGrupo(rtf, posEntrada, profundidade);
                        profundidade--;
                        saida.Write("{}"u8);
                        if (conta) descartados++;
                        continue;
                    }
                    if (!foraDoTexto[profundidade])
                    {
                        if (palavra is "page" or "pagebb")
                        {
                            Copiar(i);
                            saida.Write(bytesDaMarca);
                            i = copiarDe = fim;
                            continue;
                        }
                        int k = Array.IndexOf(PalavrasDePagina, palavra);
                        if (k >= 0 && pagina[k] is null && parametro is { } v && (k < 2 ? v > 0 : v >= 0) && v <= 1_000_000)
                            pagina[k] = v / 20f;
                    }
                    i = fim;
                }
                else if (i + 1 < n && rtf[i + 1] == '\'') i = Math.Min(n, i + 4);
                else if (i + 1 < n && rtf[i + 1] == '*')
                {
                    // `\*` em qualquer posição: o grupo é um destino (opcional), fora do texto
                    foraDoTexto[profundidade] = true;
                    i += 2;
                }
                else i = Math.Min(n, i + 2);
            }
            else i++;
        }
        Copiar(n);
        return new RtfSaneado(saida.ToArray(), descartados,
            new ConfiguracaoDePaginaRtf(pagina[0], pagina[1], pagina[2], pagina[3], pagina[4], pagina[5]))
        {
            MarcaDeQuebraDePagina = marca,
        };
    }

    /// 1ª de `PrimeiraMarca..UltimaMarca` que nenhum `\uN` do documento usa (N com ou sem sinal). Varredura crua:
    /// um `\\u123` literal também conta (só exclui uma candidata a mais — inofensivo). Documento que usa as 31 ->
    /// recusa (não há marca segura; nenhum documento real chega perto).
    private static char EscolherMarca(byte[] b)
    {
        var usadas = new bool[UltimaMarca - PrimeiraMarca + 1];
        for (int i = 0; i + 2 < b.Length; i++)
        {
            if (b[i] != '\\' || b[i + 1] != 'u') continue;
            int j = i + 2;
            bool negativo = j < b.Length && b[j] == '-';
            if (negativo) j++;
            long v = 0;
            int ini = j;
            while (j < b.Length && j - ini < 10 && b[j] is >= (byte)'0' and <= (byte)'9') v = v * 10 + (b[j++] - '0');
            if (j == ini) continue;
            if (negativo) v = -v;
            long cp = ((v % 65536) + 65536) % 65536;
            if (cp >= PrimeiraMarca && cp <= UltimaMarca) usadas[cp - PrimeiraMarca] = true;
        }
        for (int k = 0; k < usadas.Length; k++)
            if (!usadas[k]) return (char)(PrimeiraMarca + k);
        throw Corrompido();
    }

    private static readonly string[] PalavrasDePagina = ["paperw", "paperh", "margl", "margr", "margt", "margb"];

    private static bool EhLetra(byte b) => b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z';

    /// `\palavra[-]N` + espaço delimitador opcional. Palavra e parâmetro são limitados (32 letras, 10 dígitos), como
    /// manda a especificação; o resto fica para a próxima volta.
    private static (string Palavra, int? Parametro, int Fim) PalavraDeControle(byte[] b, int i)
    {
        int j = i + 1, ini = j;
        while (j < b.Length && j - ini < 32 && EhLetra(b[j])) j++;
        string palavra = Encoding.ASCII.GetString(b, ini, j - ini);
        int? parametro = null;
        int iniNum = j;
        if (j < b.Length && b[j] == '-') j++;
        int iniDig = j;
        while (j < b.Length && j - iniDig < 10 && b[j] is >= (byte)'0' and <= (byte)'9') j++;
        if (j > iniDig)
        {
            if (long.TryParse(Encoding.ASCII.GetString(b, iniNum, j - iniNum), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out long v))
                parametro = (int)Math.Clamp(v, int.MinValue, int.MaxValue);
        }
        else j = iniNum; // "-" sem dígitos não é parâmetro
        if (j < b.Length && b[j] == ' ') j++;
        return (palavra, parametro, j);
    }

    /// Primeira palavra de controle do grupo que começa em `i` (logo depois do `{`), pulando quebras de linha e o
    /// `\*` de destino opcional. Só decide se o grupo é um destino fora do texto (a remoção olha toda palavra).
    private static (bool Asterisco, string? Palavra) PrimeiraPalavra(byte[] b, int i)
    {
        bool asterisco = false;
        while (i < b.Length && b[i] is (byte)'\r' or (byte)'\n') i++;
        if (i + 1 < b.Length && b[i] == '\\' && b[i + 1] == '*')
        {
            asterisco = true;
            i += 2;
            while (i < b.Length && b[i] is (byte)' ' or (byte)'\r' or (byte)'\n') i++;
        }
        if (i + 1 < b.Length && b[i] == '\\' && EhLetra(b[i + 1])) return (asterisco, PalavraDeControle(b, i).Palavra);
        return (asterisco, null);
    }

    /// Índice logo depois da `}` que fecha o grupo aberto em `i` (ou o fim, se não fechar). Conta a profundidade
    /// (bomba escondida dentro de imagem também é recusada) e pula `\binN` e escapes.
    private static int PularGrupo(byte[] b, int i, int profundidade)
    {
        int alvo = profundidade - 1, n = b.Length;
        i++;
        while (i < n)
        {
            byte c = b[i];
            if (c == '{') { if (++profundidade > MaxProfundidade) throw Aninhado(); i++; }
            else if (c == '}') { i++; if (--profundidade == alvo) return i; }
            else if (c == '\\')
            {
                if (i + 1 < n && EhLetra(b[i + 1]))
                {
                    var (palavra, parametro, fim) = PalavraDeControle(b, i);
                    i = palavra == "bin" ? (int)Math.Min(n, (long)fim + Math.Max(0, parametro ?? 0)) : fim;
                }
                else i = Math.Min(n, i + 2);
            }
            else i++;
        }
        return n;
    }

    private static ArquivoDeTextoException Aninhado() =>
        new($"o RTF tem grupos aninhados demais (o limite é {MaxProfundidade} níveis).");

    private static ArquivoDeTextoException Corrompido() =>
        new("o arquivo RTF está corrompido ou usa recursos que não são suportados.");

    private static ArquivoDeTextoException GrandeDemais() =>
        new($"o arquivo é grande demais para converter (o limite é {MaxBytes / (1024 * 1024)} MB).");
}
