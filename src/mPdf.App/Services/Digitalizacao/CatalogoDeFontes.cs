namespace mPdf.App.Services.Digitalizacao;

/// Junta os provedores (câmeras + scanners). Um provedor que falha ao listar NÃO derruba a lista (o WIA travado não
/// pode esconder a câmera) — a falha vai para o registro e a lista segue com os outros.
public sealed class CatalogoDeFontes(IReadOnlyList<IProvedorDeFontes> provedores) : ICatalogoDeFontes
{
    /// Catálogo real (WinRT): câmeras primeiro (fonte principal), depois scanners WIA.
    public static CatalogoDeFontes CriarPadrao() => new([new ProvedorDeCamerasWinRt(), new ProvedorDeScannersWinRt()]);

    internal Action<Exception> RegistrarFalha { get; init; } = CrashLog.Append;

    public async Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var todos = new List<DispositivoDeDigitalizacao>();
        foreach (var p in provedores)
        {
            try
            {
                todos.AddRange(await p.ListarAsync(ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex) && ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RegistrarFalha(ex);
            }
        }
        return todos;
    }

    public async Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var provedor = provedores.FirstOrDefault(p => p.Tipo == dispositivo.Tipo)
            ?? throw TradutorDeErrosDeDigitalizacao.Criar(TipoDeFalhaDeDigitalizacao.AparelhoAusente, dispositivo.Tipo);
        IFonteDeDigitalizacao fonte;
        try
        {
            fonte = await provedor.AbrirAsync(dispositivo, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (TradutorDeErrosDeDigitalizacao.EhCancelamento(ex))
        {
            throw new OperationCanceledException("Abertura cancelada.", ex, ct);
        }
        catch (Exception ex)
        {
            throw TradutorDeErrosDeDigitalizacao.Traduzir(ex, dispositivo.Tipo);
        }
        if (ct.IsCancellationRequested)
        {
            // Cancelou enquanto abria: quem chamou nunca recebe a fonte, então a câmera tem de ser liberada aqui.
            await fonte.DisposeAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        return fonte;
    }
}

/// Passos de liberação de um aparelho, executados em ordem INVERSA à de aquisição (leitor antes da captura), uma vez
/// só, cada um com prazo — um `StopAsync` que trava não pode impedir o `MediaCapture.Dispose` (que é o que solta a
/// câmera de verdade; spike A §8.1: reabrir em modo exclusivo logo depois funcionou). Nunca lança.
public sealed class LiberacaoDeRecursos(Action<Exception> registrarFalha)
{
    private readonly List<(string Nome, Func<Task> Passo)> _passos = [];
    private readonly object _trava = new();
    private bool _liberado;

    public bool Liberado { get { lock (_trava) return _liberado; } }

    public void Adicionar(string nome, Action passo) => Adicionar(nome, () => { passo(); return Task.CompletedTask; });

    public void Adicionar(string nome, Func<Task> passo)
    {
        lock (_trava)
        {
            if (!_liberado) { _passos.Add((nome, passo)); return; }
        }
        // Adquirido depois da liberação (corrida com o Dispose): libera na hora.
        _ = Executar(nome, passo, TimeSpan.FromSeconds(5));
    }

    public async Task LiberarAsync(TimeSpan prazoPorPasso)
    {
        List<(string Nome, Func<Task> Passo)> passos;
        lock (_trava)
        {
            if (_liberado) return;
            _liberado = true;
            passos = [.. _passos];
            _passos.Clear();
        }
        for (int i = passos.Count - 1; i >= 0; i--)
            await Executar(passos[i].Nome, passos[i].Passo, prazoPorPasso).ConfigureAwait(false);
    }

    private async Task Executar(string nome, Func<Task> passo, TimeSpan prazo)
    {
        try
        {
            await passo().WaitAsync(prazo).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            registrarFalha(new InvalidOperationException($"Liberação '{nome}' falhou.", ex));
        }
    }
}
