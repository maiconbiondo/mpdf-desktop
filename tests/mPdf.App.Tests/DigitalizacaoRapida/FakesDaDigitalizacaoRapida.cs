using System.IO;
using mPdf.App.Services;
using mPdf.App.Services.Digitalizacao;
using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.Tests.DigitalizacaoRapida;

// Digitalizar (Tarefa 6): fakes do modo rápido — nunca câmera real, toast real, registro real nem atalho real.

internal sealed class NotificadorFake : INotificadorDigitalizacao
{
    private readonly object _t = new();
    public List<(string Tipo, string Texto, string? Aviso)> Eventos { get; } = [];

    public void Salva(string caminho, string? aviso) { lock (_t) Eventos.Add(("salva", caminho, aviso)); }
    public void Erro(string mensagem) { lock (_t) Eventos.Add(("erro", mensagem, null)); }
    public void Aviso(string mensagem) { lock (_t) Eventos.Add(("aviso", mensagem, null)); }

    public List<(string Tipo, string Texto, string? Aviso)> Copia() { lock (_t) return [.. Eventos]; }
    public IEnumerable<string> Salvos => Copia().Where(e => e.Tipo == "salva").Select(e => e.Texto);
    public IEnumerable<string> Erros => Copia().Where(e => e.Tipo == "erro").Select(e => e.Texto);
    public IEnumerable<string> Avisos => Copia().Where(e => e.Tipo == "aviso").Select(e => e.Texto);
}

internal sealed class RelogioFake : IRelogio
{
    private readonly object _t = new();
    private readonly List<(TimeSpan Quanto, TaskCompletionSource Tcs)> _esperas = [];
    public DateTime Agora { get; set; } = new(2026, 12, 4, 14, 32, 0);
    public TimeSpan Decorrido { get; set; }

    public Task Atrasar(TimeSpan quanto, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_t) _esperas.Add((quanto, tcs));
        ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task;
    }

    /// Esperas ainda pendentes com essa duração.
    public int Pendentes(TimeSpan quanto) { lock (_t) return _esperas.Count(e => e.Quanto == quanto && !e.Tcs.Task.IsCompleted); }

    /// Vence todas as esperas pendentes dessa duração.
    public void Vencer(TimeSpan quanto)
    {
        List<TaskCompletionSource> alvo;
        lock (_t) alvo = _esperas.Where(e => e.Quanto == quanto).Select(e => e.Tcs).ToList();
        foreach (var t in alvo) t.TrySetResult();
    }
}

internal sealed class ConclusaoRapidaFake : IConclusaoDaDigitalizacao
{
    private readonly object _t = new();
    public List<IReadOnlyList<PaginaParaMontar>> Montagens { get; } = [];
    public List<bool> Orientacoes { get; } = [];
    public int Ocrs;
    public Exception? FalhaNaMontagem { get; set; }
    public Exception? FalhaNoOcr { get; set; }
    public Action? AoMontar { get; set; }
    /// Como `AoMontar`, recebendo o token da montagem (prova que a saída cancela a orientação/montagem atrasada).
    public Action<CancellationToken>? AoMontarComToken { get; set; }

    public byte[] Montar(IReadOnlyList<PaginaParaMontar> paginas, bool orientar, CancellationToken ct)
    {
        AoMontar?.Invoke();
        AoMontarComToken?.Invoke(ct);
        ct.ThrowIfCancellationRequested();
        if (FalhaNaMontagem is { } f) throw f;
        lock (_t) { Montagens.Add(paginas); Orientacoes.Add(orientar); }
        return [(byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)paginas.Count];
    }

    /// Espelha o ServicoDeOcr real: uma página que falha CONTA em `Falhas` e o laço segue — sem exceção; com todas
    /// falhando devolve a MESMA referência do PDF (nada reconhecido). `FalhaNoOcr` = o que lança de verdade (motor que
    /// nem cria, tessdata ausente).
    public bool TodasAsPaginasDoOcrFalham { get; set; }
    public int FalhasParciaisNoOcr { get; set; }

    public Task<ResultadoDoOcrEmPdf> AplicarOcrAsync(byte[] pdf, CancellationToken ct)
    {
        Interlocked.Increment(ref Ocrs);
        if (FalhaNoOcr is { } f) throw f;
        int paginas = pdf.Length > 4 ? pdf[4] : 1;
        if (TodasAsPaginasDoOcrFalham) return Task.FromResult(new ResultadoDoOcrEmPdf(pdf, paginas, 0, paginas));
        int falhas = Math.Min(FalhasParciaisNoOcr, paginas);
        return Task.FromResult(new ResultadoDoOcrEmPdf(pdf.Concat(new byte[] { 0x0C }).ToArray(), paginas, paginas - falhas, falhas));
    }
}

/// Disco em memória: pastas e arquivos num dicionário; pastas marcadas como "só leitura" recusam gravar.
internal sealed class SistemaDeArquivosFake : ISistemaDeArquivos
{
    public HashSet<string> Pastas { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, byte[]> Arquivos { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SoLeitura { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Existe(string caminho) => Arquivos.ContainsKey(caminho) || Pastas.Contains(caminho);
    public bool PastaExiste(string pasta) => Pastas.Contains(pasta);

    public void CriarPasta(string pasta)
    {
        if (SoLeitura.Contains(pasta)) throw new UnauthorizedAccessException(pasta);
        Pastas.Add(pasta);
    }

    /// Falha de E/S genérica ao gravar (pasta de rede caída etc.), com a mensagem técnica em inglês do Windows.
    public Exception? FalhaAoGravar { get; set; }

    public void GravarNovo(string caminho, byte[] dados)
    {
        var pasta = Path.GetDirectoryName(caminho)!;
        if (FalhaAoGravar is not null) throw FalhaAoGravar;
        if (SoLeitura.Contains(pasta)) throw new UnauthorizedAccessException(caminho);
        if (!Pastas.Contains(pasta)) throw new DirectoryNotFoundException(pasta);
        if (Arquivos.ContainsKey(caminho)) throw new IOException("já existe");
        Arquivos[caminho] = dados;
    }

    public List<string> Apagados { get; } = [];

    public void Apagar(string caminho)
    {
        Apagados.Add(caminho);
        Arquivos.Remove(caminho);
    }
}

/// Quadros BGRA sintéticos para a captura automática (nada de câmera): uma "cena" = textura fixa por semente, com
/// ruído de ±1 nível por quadro (a webcam parada mediu p99 1,53 de diferença média).
internal static class QuadrosSinteticos
{
    public const int L = 160, A = 120;

    public static byte[] Cena(int semente, int ruido, Random? r = null)
    {
        var baseR = new Random(semente);
        var q = new byte[L * A * 4];
        // blocos grandes de luminância (a miniatura média 2×2 px por célula; a textura sobrevive)
        var blocos = new byte[(L / 8) * (A / 8)];
        baseR.NextBytes(blocos);
        r ??= new Random(semente * 31 + ruido);
        for (int y = 0; y < A; y++)
        for (int x = 0; x < L; x++)
        {
            int v = blocos[(y / 8) * (L / 8) + x / 8] / 2 + 64 + r.Next(-1, 2);
            var b = (byte)Math.Clamp(v, 0, 255);
            int i = (y * L + x) * 4;
            q[i] = b; q[i + 1] = b; q[i + 2] = b; q[i + 3] = 255;
        }
        return q;
    }

    /// Quadro de "mão passando": ruído forte (diferença média alta entre quadros consecutivos).
    public static byte[] Movimento(int k)
    {
        var r = new Random(1000 + k);
        var q = new byte[L * A * 4];
        r.NextBytes(q);
        return q;
    }
}
