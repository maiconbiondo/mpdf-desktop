using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

/// Fumaça MANUAL contra o hardware real — ignorada por padrão. Só roda com `MPDF_TESTE_CAMERA=1` (câmera) ou
/// `MPDF_TESTE_SCANNER=1` (scanner; precisa de papel de TESTE no vidro — nunca documento real do escritório).
/// PRIVACIDADE: os quadros ficam só em memória — nada é gravado em disco nem exibido; só dimensões/contagens são
/// verificadas. A câmera é liberada no fim (Dispose) e reaberta para provar a liberação.
public class DigitalizacaoHardwareSmokeTests
{
    private static bool Ligado(string variavel) => Environment.GetEnvironmentVariable(variavel) == "1";

    [SkippableFact]
    public async Task Camera_Real_Previa_Foto_ELiberacao()
    {
        Skip.IfNot(Ligado("MPDF_TESTE_CAMERA"), "Fumaça de câmera desligada (MPDF_TESTE_CAMERA=1 para rodar).");
        var catalogo = CatalogoDeFontes.CriarPadrao();
        var cameras = (await catalogo.ListarAsync()).Where(d => d.Tipo == TipoDeFonte.Camera).ToList();
        Skip.If(cameras.Count == 0, "Nenhuma câmera conectada.");

        int quadros = 0, largura = 0;
        await using (var fonte = (ICameraDeDocumentos)await catalogo.AbrirAsync(cameras[0]))
        {
            Assert.NotEmpty(fonte.Capacidades.Modos);
            await fonte.IniciarPreviaAsync((bgra, w, h) => { Interlocked.Increment(ref quadros); largura = w; }, null, CancellationToken.None);
            await Task.Delay(2000);
            Assert.True(quadros > 5, $"só {quadros} quadros em 2 s");
            Assert.Equal(fonte.Capacidades.ModoPrevia.Largura, largura);

            var foto = await fonte.CapturarFotoAsync(null, CancellationToken.None);
            Assert.Equal(fonte.Capacidades.ModoFoto.Largura, foto.LarguraPx);
            Assert.Equal(foto.LarguraPx * foto.AlturaPx * 4, foto.Imagem.Length);
            Assert.Contains(foto.Imagem, b => b != 0); // não é um quadro preto vazio
            Array.Clear(foto.Imagem); // nada da imagem sobrevive ao teste
            await fonte.PararPreviaAsync();
        }

        // Liberada de verdade: reabre em controle exclusivo logo em seguida (spike A §8.1).
        await using var denovo = await catalogo.AbrirAsync(cameras[0]);
        Assert.NotNull(denovo);
    }

    [SkippableFact]
    public async Task Scanner_Real_ListaECapacidades()
    {
        Skip.IfNot(Ligado("MPDF_TESTE_SCANNER"), "Fumaça de scanner desligada (MPDF_TESTE_SCANNER=1 para rodar).");
        var catalogo = CatalogoDeFontes.CriarPadrao();
        var scanners = (await catalogo.ListarAsync()).Where(d => d.Tipo == TipoDeFonte.Scanner).ToList();
        Skip.If(scanners.Count == 0, "Nenhum scanner visível.");
        await using var s = (IScannerDeDocumentos)await catalogo.AbrirAsync(scanners[0]);
        Assert.NotEmpty(s.Capacidades.Origens);
    }
}
