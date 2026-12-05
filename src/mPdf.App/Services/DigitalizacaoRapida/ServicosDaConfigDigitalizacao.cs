using System.IO;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Services.DigitalizacaoRapida;

/// Digitalizar (Tarefa 6): o que a aba "Digitalização" das Configurações precisa do resto do app — tudo por delegate,
/// para o VM ser testável sem câmera, sem registro do Windows e sem atalho global de verdade.
/// O App preenche <see cref="Atual"/> na inicialização (instância primária); sem ele (sondas, testes) a aba usa
/// <see cref="Inertes"/>: catálogo vazio, nada aplicado, atalho sempre livre.
public sealed class ServicosDaConfigDigitalizacao
{
    public required ICatalogoDeFontes Catalogo { get; init; }

    /// "Testar agora" (T7): abre a prévia do teste sobre a aba — recebe o FORMULÁRIO (valores ainda não salvos), que a
    /// prévia lê e ajusta (Cor/Papel/Girar). Produção: <see cref="Views.DialogoTesteDigitalizacao"/>.
    public Func<ViewModels.ConfiguracoesDigitalizacaoViewModel, Task> Testar { get; init; } = _ => Task.CompletedTask;

    /// Seletor de pasta (pasta inicial -> pasta escolhida, null = cancelou).
    public Func<string?, string?> EscolherPasta { get; init; } = _ => null;

    /// Salvar: null = dá para gravar; senão a frase pt-BR do problema.
    public Func<string, string?> VerificarPasta { get; init; } = new VerificadorDePasta().Verificar;

    /// Caixa de captura: o atalho está livre (o que já é nosso conta como livre)?
    public Func<AtalhoTeclado, bool> AtalhoDisponivel { get; init; } = _ => true;

    /// Depois de salvar: aplica "Iniciar com o Windows" (Run do HKCU) e re-registra o atalho. Devolve o aviso de
    /// conflito do atalho (null = tudo certo).
    public Func<ConfigRapida, string?> Aplicar { get; init; } = _ => null;

    /// Conflito do atalho registrado na inicialização (mostrado ao abrir a aba).
    public Func<string?> ConflitoAtual { get; init; } = () => null;

    /// Revisão final I12: a caixa de captura ganhou/perdeu o foco — o atalho global sai do Windows enquanto isso
    /// (senão a combinação atual dispara uma digitalização em vez de chegar à caixa).
    public Action SuspenderAtalho { get; init; } = () => { };
    public Action RetomarAtalho { get; init; } = () => { };

    /// Preenchido pelo App (instância primária). Null = aba inerte.
    public static ServicosDaConfigDigitalizacao? Atual { get; set; }

    public static ServicosDaConfigDigitalizacao Inertes() => new()
    {
        Catalogo = CatalogoVazio.Instancia,
        VerificarPasta = new VerificadorDePasta().Verificar,
    };

    private sealed class CatalogoVazio : ICatalogoDeFontes
    {
        public static CatalogoVazio Instancia { get; } = new();

        public Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DispositivoDeDigitalizacao>>([]);

        public Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct = default) =>
            throw new DigitalizacaoException(TipoDeFalhaDeDigitalizacao.AparelhoAusente, "Nenhum aparelho disponível.");
    }
}

/// O "Salvar" da aba confere que a pasta aceita gravação: grava e apaga um arquivo-sonda. A pasta PADRÃO é criada
/// (como faz o gravador no 1º uso); uma pasta escolhida que não existe é recusada.
public sealed class VerificadorDePasta
{
    public const string MensagemCaminhoInvalido = "Escolha uma pasta com o caminho completo (por exemplo, C:\\Digitalizações).";

    private readonly ISistemaDeArquivos _fs;
    private readonly string _pastaPadrao;

    public VerificadorDePasta(ISistemaDeArquivos? fs = null, string? pastaPadrao = null)
    {
        _fs = fs ?? SistemaDeArquivosReal.Instancia;
        _pastaPadrao = pastaPadrao ?? ConfigRapida.PastaPadrao;
    }

    public string? Verificar(string pasta)
    {
        if (string.IsNullOrWhiteSpace(pasta)) return MensagemCaminhoInvalido;
        pasta = pasta.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(pasta)) return MensagemCaminhoInvalido;
            if (string.Equals(Path.TrimEndingDirectorySeparator(pasta), Path.TrimEndingDirectorySeparator(_pastaPadrao),
                    StringComparison.OrdinalIgnoreCase))
                _fs.CriarPasta(pasta);
            else if (!_fs.PastaExiste(pasta))
                return $"A pasta \"{pasta}\" não existe. Escolha outra pasta.";

            var sonda = Path.Combine(pasta, $".mpdf-teste-{Guid.NewGuid():N}.tmp");
            _fs.GravarNovo(sonda, []);
            try { _fs.Apagar(sonda); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return $"Sem permissão de gravação em \"{pasta}\". Escolha outra pasta.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            // Revisão final (Minor 8): sem o texto técnico do Windows (muitas vezes em inglês). Não vai para o
            // CrashLog: é um problema que o usuário resolve (escolhe outra pasta), não um defeito do mPDF.
            return $"Não foi possível gravar em \"{pasta}\". Confira se a pasta está acessível (pasta de rede, pen drive) ou escolha outra.";
        }
    }
}
