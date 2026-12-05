using System.IO;
using mPdf.App.Services.Digitalizacao;
using mPdf.Editing;

namespace mPdf.App.Services.DigitalizacaoRapida;

// Digitalizar (Tarefa 6): as costuras do modo rápido — tudo o que o ServicoDigitalizacaoRapida toca fora da memória
// passa por aqui, para os testes usarem fakes (nunca a câmera, o disco do usuário, o relógio real nem um toast de verdade).

/// Saída para o usuário (produção: toast do Windows com botões; balão da bandeja se o toast estiver indisponível).
public interface INotificadorDigitalizacao
{
    /// "Digitalização salva — &lt;nome&gt;" com Abrir arquivo / Abrir pasta. `aviso` = uma linha extra (ex.: pasta de reserva).
    void Salva(string caminho, string? aviso);

    void Erro(string mensagem);

    void Aviso(string mensagem);
}

/// T7: a prévia do "Testar agora" reservou o motor da Digitalização rápida (a bandeja recebe "em andamento" enquanto
/// ela segura a câmera). `SalvarAsync` = "Salvar este teste" (monta/OCR/grava como uma Digitalização rápida, avisos e
/// toast iguais; não lança, salvo cancelamento na saída do mPDF) e devolve o que de fato aconteceu. Dispose libera a
/// reserva.
public interface IReservaDoAparelho : IDisposable
{
    Task<ResultadoDoSalvamento> SalvarAsync(IReadOnlyList<PaginaParaMontar> paginas, ConfigRapida cfg, TipoDeFonte tipo);
}

/// Revisão I3: o desfecho do "Salvar este teste". `Caminho` = o PDF gravado; senão `Erro` = a mensagem em pt-BR (a
/// mesma do toast de erro: o motivo e onde a página foi guardada como imagem).
public sealed record ResultadoDoSalvamento(string? Caminho, string? Erro)
{
    public bool Salvo => Caminho is not null;
}

/// Tempo do lote (prazo de inatividade, espera da foto em curso). Produção: relógio real + Task.Delay.
public interface IRelogio
{
    DateTime Agora { get; }

    /// Tempo monotônico (para o assentamento da captura automática).
    TimeSpan Decorrido { get; }

    Task Atrasar(TimeSpan quanto, CancellationToken ct);
}

public sealed class RelogioReal : IRelogio
{
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
    public static RelogioReal Instancia { get; } = new();
    public DateTime Agora => DateTime.Now;
    public TimeSpan Decorrido => _sw.Elapsed;
    public Task Atrasar(TimeSpan quanto, CancellationToken ct) => Task.Delay(quanto, ct);
}

/// O que o gravador precisa do disco.
public interface ISistemaDeArquivos
{
    bool Existe(string caminho);

    bool PastaExiste(string pasta);

    void CriarPasta(string pasta);

    /// Cria o arquivo (nunca sobrescreve: FileMode.CreateNew) e grava tudo; em falha não deixa arquivo pela metade.
    void GravarNovo(string caminho, byte[] dados);

    /// Apaga um arquivo (sem erro se não existir) — usado pela sonda de gravação da pasta.
    void Apagar(string caminho);
}

public sealed class SistemaDeArquivosReal : ISistemaDeArquivos
{
    public static SistemaDeArquivosReal Instancia { get; } = new();
    public bool Existe(string caminho) => File.Exists(caminho) || Directory.Exists(caminho);
    public bool PastaExiste(string pasta) => Directory.Exists(pasta);
    public void CriarPasta(string pasta) => Directory.CreateDirectory(pasta);
    public void Apagar(string caminho) => File.Delete(caminho);

    public void GravarNovo(string caminho, byte[] dados)
    {
        var fs = new FileStream(caminho, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (fs) fs.Write(dados, 0, dados.Length);
        }
        catch
        {
            try { File.Delete(caminho); } catch { /* melhor esforço: o erro original é o que importa */ }
            throw;
        }
    }
}

/// Montagem do PDF e OCR (produção: MontadorDePdfDigitalizado + ServicoDeOcr, os mesmos do diálogo).
public interface IConclusaoDaDigitalizacao
{
    /// `orientar`: endireita as páginas deitadas/de ponta-cabeça antes (OrientadorPorOcr) — só quando o OCR vai rodar.
    byte[] Montar(IReadOnlyList<PaginaParaMontar> paginas, bool orientar, CancellationToken ct);

    /// O resultado inteiro (não só o PDF): o ServicoDeOcr real CONTA as páginas que falham em vez de lançar (revisão final
    /// I5) — quem chama decide o aviso por `PaginasReconhecidas`/`Falhas`.
    Task<ResultadoDoOcrEmPdf> AplicarOcrAsync(byte[] pdf, CancellationToken ct);
}

public sealed class ConclusaoPadrao : IConclusaoDaDigitalizacao
{
    public static ConclusaoPadrao Instancia { get; } = new();

    public byte[] Montar(IReadOnlyList<PaginaParaMontar> paginas, bool orientar, CancellationToken ct)
    {
        using var orientador = orientar ? new OrientadorPorOcr() : null;
        return new MontadorDePdfDigitalizado(PdfEditorFactory.Create()).Montar(paginas, null, ct, orientador).Pdf;
    }

    public async Task<ResultadoDoOcrEmPdf> AplicarOcrAsync(byte[] pdf, CancellationToken ct)
    {
        using var servico = new ServicoDeOcr(PdfEditorFactory.Create());
        return await servico.AplicarOcrAsync(pdf, null, ct).ConfigureAwait(false);
    }
}
