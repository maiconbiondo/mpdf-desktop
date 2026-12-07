using mPdf.Editing;

namespace mPdf.App.Services.Digitalizacao;

/// Uma página da lista do diálogo: a captura crua + como tratá-la (modo de cor, giro, cantos ajustados, papel).
/// Câmera passa pelo `ProcessadorDeFolha`; scanner só pelo modo de cor e giro (`CodificadorDeDigitalizacao`).
/// `OrientacaoAutomatica = false`: a página nunca passa pelo orientador (revisão M5: o usuário já a girou à mão).
/// `Pronta` (v2.21.0, revisão I3): a página JÁ codificada com exatamente estas opções (o diálogo codifica a página
/// selecionada para mostrar o tamanho estimado) — o montador usa ela em vez de processar de novo. Quem monta o registro
/// garante que ela corresponde às `Opcoes`; o re-preparo do orientador (giro novo) a descarta.
public sealed record PaginaParaMontar(PaginaCapturada Captura, OpcoesDaFolha Opcoes, bool OrientacaoAutomatica = true,
    PaginaCodificada? Pronta = null);

/// PDF montado + a escolha de codificador de cada página (na ordem).
public sealed record ResultadoDaMontagem(byte[] Pdf, IReadOnlyList<string> Escolhas);

/// Digitalizar (Tarefa 3): páginas -> PDF pelo motor existente (`IPdfEditor.ImagesToPdf`, JPEG/PNG com DPI no arquivo).
/// STREAMING: a sequência de entrada é consumida 1 página por vez, sob demanda do motor (que escreve página a página) —
/// cada página é processada/codificada só quando o motor a pede, e os buffers dela saem antes da próxima. O pico de
/// memória não cresce com o nº de páginas (mesmo contrato do "abrir imagens").
public sealed class MontadorDePdfDigitalizado
{
    private readonly IPdfEditor _editor;
    private readonly Action<Exception> _registrarFalha;

    public MontadorDePdfDigitalizado(IPdfEditor editor, Action<Exception>? registrarFalha = null)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _registrarFalha = registrarFalha ?? TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada;
    }

    /// Processa e codifica uma página (sem montar) — o diálogo pode usar para a miniatura/estimativa.
    public static PaginaCodificada Preparar(PaginaParaMontar pagina)
    {
        ArgumentNullException.ThrowIfNull(pagina);
        if (pagina.Pronta is { } pronta) return pronta;
        return pagina.Captura.Fonte == TipoDeFonte.Camera
            ? CodificadorDeDigitalizacao.Codificar(ProcessadorDeFolha.Processar(pagina.Captura, pagina.Opcoes), pagina.Opcoes.Compressao)
            : CodificadorDeDigitalizacao.CodificarDoScanner(pagina.Captura, pagina.Opcoes.Modo, pagina.Opcoes.Rotacao, pagina.Opcoes.Compressao);
    }

    /// Com `orientador` (só quando o OCR vai rodar): a página já codificada vai a ele e, se ele pedir um giro, é
    /// preparada de novo com o giro SOMADO ao do usuário — a imagem da página sai em pé (não só a camada de texto).
    /// Orientador que falha não derruba nada: a página segue como estava (falha registrada). Cancelamento passa — só o
    /// do `ct` (revisão M4: uma `OperationCanceledException` perdida de biblioteca, com o token vivo, é falha da etapa).
    /// Página com `OrientacaoAutomatica = false` não vai ao orientador.
    public static PaginaCodificada Preparar(PaginaParaMontar pagina, IOrientadorDePagina? orientador, CancellationToken ct,
        Action<Exception>? registrarFalha = null)
    {
        var codificada = Preparar(pagina);
        if (orientador is null || !pagina.OrientacaoAutomatica) return codificada;
        int giro;
        try { giro = orientador.RotacaoParaEndireitar(codificada, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            (registrarFalha ?? TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada)(ex);
            return codificada;
        }
        giro = ((giro % 360) + 360) % 360;
        if (giro == 0 || giro % 90 != 0) return codificada;
        ct.ThrowIfCancellationRequested();
        try
        {
            return Preparar(pagina with { Opcoes = pagina.Opcoes with { Rotacao = (pagina.Opcoes.Rotacao + giro) % 360 }, Pronta = null });
        }
        catch (Exception ex) // o re-preparo não usa o token: qualquer exceção aqui é falha (a página segue como estava)
        {
            (registrarFalha ?? TradutorDeErrosDeDigitalizacao.RegistrarFalhaInesperada)(ex);
            return codificada;
        }
    }

    /// `progresso` recebe o nº de páginas já entregues ao motor (1, 2, …). Cancelamento entre páginas ->
    /// `OperationCanceledException`. Erros: `PdfEditingException` (já pt-BR, do motor) passa; o resto vira
    /// `DigitalizacaoException` com frase do produto (detalhe técnico no registro). `orientador`: ver
    /// <see cref="Preparar(PaginaParaMontar, IOrientadorDePagina?, CancellationToken, Action{Exception}?)"/>.
    public ResultadoDaMontagem Montar(IEnumerable<PaginaParaMontar> paginas, IProgress<int>? progresso = null, CancellationToken ct = default,
        IOrientadorDePagina? orientador = null)
    {
        ArgumentNullException.ThrowIfNull(paginas);
        return MontarCodificadas(paginas.Select(p => Preparar(p, orientador, ct, _registrarFalha)), progresso, ct);
    }

    /// Mesma montagem para páginas já codificadas (ex.: o diálogo já preparou cada uma ao capturar).
    public ResultadoDaMontagem Montar(IEnumerable<PaginaCodificada> paginas, IProgress<int>? progresso = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paginas);
        return MontarCodificadas(paginas, progresso, ct);
    }

    private ResultadoDaMontagem MontarCodificadas(IEnumerable<PaginaCodificada> paginas, IProgress<int>? progresso, CancellationToken ct)
    {
        var escolhas = new List<string>();
        IEnumerable<byte[]> Imagens()
        {
            int n = 0;
            foreach (var p in paginas)
            {
                ct.ThrowIfCancellationRequested();
                escolhas.Add(p.Escolha);
                yield return p.Imagem;
                progresso?.Report(++n);
            }
            ct.ThrowIfCancellationRequested();
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            byte[] pdf = _editor.ImagesToPdf(Imagens());
            if (escolhas.Count == 0) throw SemPaginas();
            return new ResultadoDaMontagem(pdf, escolhas);
        }
        catch (OperationCanceledException) { throw; }
        catch (PdfEditingException) { throw; }
        catch (DigitalizacaoException) { throw; }
        catch (ArgumentException) when (escolhas.Count == 0) { throw SemPaginas(); } // motor: "Nenhuma imagem para converter."
        catch (OutOfMemoryException ex)
        {
            throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.Desconhecida,
                "Memória insuficiente para montar o PDF da digitalização. Tente com menos páginas ou numa resolução menor.", ex);
        }
        catch (Exception ex)
        {
            _registrarFalha(ex);
            throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.Desconhecida,
                "Não foi possível montar o PDF da digitalização. Tente digitalizar de novo.", ex);
        }
    }

    private static DigitalizacaoException SemPaginas() =>
        new(TipoDeFalhaDeDigitalizacao.Desconhecida, "Nenhuma página digitalizada para montar o PDF.");
}
