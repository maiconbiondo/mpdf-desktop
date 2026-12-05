namespace mPdf.App.Services.Digitalizacao;

/// Revisão final (Minor 5): erro por quadro da câmera (≈30 por segundo) não pode inundar o CrashLog nem deixar a
/// prévia congelada em silêncio. Registra no máximo uma entrada por tipo de exceção por <see cref="Intervalo"/> e, depois
/// de <see cref="TetoDeFalhasSeguidas"/> quadros seguidos com erro, manda a câmera falhar (uma vez por sequência; um
/// quadro bom zera a contagem). Puro e com relógio injetado — a `CameraWinRt` só chama.
public sealed class ErrosDeQuadro
{
    public const int TetoDeFalhasSeguidas = 60; // ~2 s de prévia a 30 fps
    public static readonly TimeSpan Intervalo = TimeSpan.FromMinutes(1);

    private readonly Func<DateTime> _agora;
    private readonly Dictionary<Type, DateTime> _ultimoRegistro = [];
    private int _seguidas;
    private bool _avisada;

    public ErrosDeQuadro(Func<DateTime>? agora = null) => _agora = agora ?? (() => DateTime.UtcNow);

    /// Um quadro com erro. `Registrar` = gravar no CrashLog agora; `Falhar` = a prévia deve parar com erro pt-BR.
    public (bool Registrar, bool Falhar) Falha(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var agora = _agora();
        var tipo = ex.GetType();
        bool registrar = !_ultimoRegistro.TryGetValue(tipo, out var ultimo) || agora - ultimo >= Intervalo;
        if (registrar) _ultimoRegistro[tipo] = agora;
        _seguidas++;
        bool falhar = !_avisada && _seguidas >= TetoDeFalhasSeguidas;
        if (falhar) _avisada = true;
        return (registrar, falhar);
    }

    /// Um quadro convertido e entregue sem erro.
    public void Sucesso()
    {
        _seguidas = 0;
        _avisada = false;
    }
}
