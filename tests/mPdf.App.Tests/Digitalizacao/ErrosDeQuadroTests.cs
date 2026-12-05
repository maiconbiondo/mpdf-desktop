using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Tests.Digitalizacao;

/// Revisão final (Minor 5): o limitador dos erros por quadro da câmera.
public class ErrosDeQuadroTests
{
    private DateTime _agora = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void MesmoErroACadaQuadro_RegistraUmaVezPorMinuto()
    {
        var e = new ErrosDeQuadro(() => _agora);
        int registros = 0;
        for (int i = 0; i < 30 * 60 * 5; i++) // 5 min a 30 fps
        {
            if (e.Falha(new ArgumentException("stride")).Registrar) registros++;
            _agora += TimeSpan.FromMilliseconds(1000.0 / 30);
        }
        Assert.InRange(registros, 5, 6);
    }

    [Fact]
    public void TiposDiferentes_CadaUmTemOSeuRegistro()
    {
        var e = new ErrosDeQuadro(() => _agora);
        Assert.True(e.Falha(new ArgumentException()).Registrar);
        Assert.True(e.Falha(new InvalidOperationException()).Registrar);
        Assert.False(e.Falha(new ArgumentException()).Registrar);
    }

    [Fact]
    public void FalhasSeguidas_MandaFalharUmaVez_EUmQuadroBomRearma()
    {
        var e = new ErrosDeQuadro(() => _agora);
        int falhas = 0;
        for (int i = 0; i < ErrosDeQuadro.TetoDeFalhasSeguidas * 3; i++)
            if (e.Falha(new ArgumentException()).Falhar) falhas++;
        Assert.Equal(1, falhas);

        e.Sucesso();
        for (int i = 0; i < ErrosDeQuadro.TetoDeFalhasSeguidas - 1; i++) Assert.False(e.Falha(new ArgumentException()).Falhar);
        Assert.True(e.Falha(new ArgumentException()).Falhar);
    }

    [Fact]
    public void FalhasIntercaladasComQuadrosBons_NuncaMandaFalhar()
    {
        var e = new ErrosDeQuadro(() => _agora);
        for (int i = 0; i < ErrosDeQuadro.TetoDeFalhasSeguidas * 10; i++)
        {
            Assert.False(e.Falha(new ArgumentException()).Falhar);
            if (i % 10 == 9) e.Sucesso();
        }
    }
}
