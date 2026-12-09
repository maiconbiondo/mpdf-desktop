using mPdf.App.Services.Navegadores;

namespace mPdf.App.Tests.Navegadores;

/// Registro da máquina (HKLM) em memória: nenhum teste toca o registro real. `NegarEscrita` simula o processo sem
/// admin (a gravação real lança UnauthorizedAccessException); `Gravacoes` conta as mutações (idempotência).
public sealed class RegistroFalso : IRegistroDaMaquina
{
    private readonly Dictionary<(string Chave, string Nome), object> _valores = new(new Comparador());

    /// Por padrão o mPDF está registrado como leitor (instalador com a task fileassoc), como numa máquina normal.
    public RegistroFalso(bool mpdfRegistrado = true)
    {
        if (mpdfRegistrado) Definir(PoliticasDosNavegadores.ChaveAplicativosRegistrados, "mPDF", @"Software\mPDF\Capabilities");
    }

    public bool NegarEscrita { get; set; }
    /// Nega a gravação só nesta chave (ACL estranha numa chave de política): falha no meio do laço.
    public string? NegarChave { get; set; }
    public int Gravacoes { get; private set; }

    public object? Ler(string chave, string nome) => _valores.TryGetValue((chave, nome), out var v) ? v : null;

    public void GravarDword(string chave, string nome, int valor) => Gravar(chave, nome, valor);

    public void GravarMultiTexto(string chave, string nome, string[] valor) => Gravar(chave, nome, valor.ToArray());

    public void Apagar(string chave, string nome)
    {
        if (!_valores.ContainsKey((chave, nome))) return;
        if (NegarEscrita || Negada(chave)) throw new UnauthorizedAccessException("sem permissão (falso)");
        Gravacoes++;
        _valores.Remove((chave, nome));
    }

    /// Valor posto "por outro administrador" (antes do mPDF), sem passar pelo gravador.
    public void Definir(string chave, string nome, object valor) => _valores[(chave, nome)] = valor;

    public IReadOnlyCollection<(string Chave, string Nome)> Nomes => _valores.Keys;

    private bool Negada(string chave) => NegarChave is { } n && string.Equals(n, chave, StringComparison.OrdinalIgnoreCase);

    private void Gravar(string chave, string nome, object valor)
    {
        if (NegarEscrita || Negada(chave)) throw new UnauthorizedAccessException("sem permissão (falso)");
        Gravacoes++;
        _valores[(chave, nome)] = valor;
    }

    private sealed class Comparador : IEqualityComparer<(string Chave, string Nome)>
    {
        public bool Equals((string Chave, string Nome) a, (string Chave, string Nome) b) =>
            string.Equals(a.Chave, b.Chave, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Nome, b.Nome, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Chave, string Nome) x) =>
            HashCode.Combine(x.Chave.ToUpperInvariant(), x.Nome.ToUpperInvariant());
    }
}
