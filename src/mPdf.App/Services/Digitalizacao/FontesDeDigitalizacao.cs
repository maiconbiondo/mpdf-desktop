namespace mPdf.App.Services.Digitalizacao;

/// Lista os aparelhos que o Windows reconhece (câmeras + scanners WIA) e abre um deles. Listar não abre nada;
/// as capacidades vêm de <see cref="IFonteDeDigitalizacao"/> já aberta. Zero aparelhos = lista vazia, nunca exceção.
public interface ICatalogoDeFontes
{
    Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct = default);

    /// Abre o aparelho (câmera: controle exclusivo). Falhas chegam como <see cref="DigitalizacaoException"/> pt-BR;
    /// cancelamento como <see cref="OperationCanceledException"/>. Quem abre faz o Dispose (libera a câmera).
    Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct = default);
}

/// Um tipo de aparelho (câmeras OU scanners) — o catálogo junta vários provedores.
public interface IProvedorDeFontes
{
    TipoDeFonte Tipo { get; }
    Task<IReadOnlyList<DispositivoDeDigitalizacao>> ListarAsync(CancellationToken ct);
    Task<IFonteDeDigitalizacao> AbrirAsync(DispositivoDeDigitalizacao dispositivo, CancellationToken ct);
}

/// Um aparelho aberto. `CapturarAsync` é a API comum: scanner = todas as folhas da origem pedida; câmera = 1 foto
/// na resolução máxima. Dispose libera o aparelho (idempotente).
public interface IFonteDeDigitalizacao : IAsyncDisposable, IDisposable
{
    DispositivoDeDigitalizacao Dispositivo { get; }

    Task<IReadOnlyList<PaginaCapturada>> CapturarAsync(
        OpcoesDeCaptura opcoes, IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct);
}

public interface IScannerDeDocumentos : IFonteDeDigitalizacao
{
    CapacidadesDoScanner Capacidades { get; }
}

public interface ICameraDeDocumentos : IFonteDeDigitalizacao
{
    CapacidadesDaCamera Capacidades { get; }

    /// Liga a prévia; cada quadro vai ao receptor em thread do Media Foundation (nunca a UI thread). `modo` nulo =
    /// <see cref="CapacidadesDaCamera.ModoPrevia"/>.
    Task IniciarPreviaAsync(ReceptorDeQuadro receptor, ModoDeVideo? modo, CancellationToken ct);

    Task PararPreviaAsync();

    /// Foto na resolução máxima: troca para o modo da foto, pega um quadro já assentado e volta à prévia (spike A
    /// §8.1, opção A). Funciona com ou sem prévia ligada.
    Task<PaginaCapturada> CapturarFotoAsync(IProgress<ProgressoDaCaptura>? progresso, CancellationToken ct);

    /// A câmera falhou com a prévia ligada (desconectada, tomada por outro app...). Vem em thread qualquer.
    event EventHandler<DigitalizacaoException>? Falhou;
}
