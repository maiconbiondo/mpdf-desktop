using mPdf.App.Services.DigitalizacaoRapida;

namespace mPdf.App.Tests.DigitalizacaoRapida;

// Digitalizar (Tarefa 6): captura automática do Lote com sequências SINTÉTICAS de miniaturas (movimento → parado →
// mudança). Tempo injetado (15 quadros/s).
public sealed class DetectorDeTrocaDeFolhaTests
{
    private static readonly TimeSpan Quadro = TimeSpan.FromMilliseconds(66);

    private sealed class Sequencia(DetectorDeTrocaDeFolha d)
    {
        private TimeSpan _t;
        private int _k;
        public int Disparos;

        public void Cena(int semente, int quadros, bool confirmar = true)
        {
            var r = new Random(semente * 7 + _k);
            for (int i = 0; i < quadros; i++) Passo(Miniatura(semente, r), confirmar);
        }

        /// A mesma cena com a exposição automática em outro nível: ganho e deslocamento globais.
        public void CenaExposta(int semente, int quadros, double ganho, int deslocamento, bool confirmar = true)
        {
            var r = new Random(semente * 7 + _k);
            for (int i = 0; i < quadros; i++)
            {
                var m = Miniatura(semente, r);
                for (int j = 0; j < m.Length; j++) m[j] = (byte)Math.Clamp((int)Math.Round(m[j] * ganho) + deslocamento, 0, 255);
                Passo(m, confirmar);
            }
        }

        public void Movimento(int quadros, bool confirmar = true)
        {
            for (int i = 0; i < quadros; i++)
            {
                var m = new byte[DetectorDeTrocaDeFolha.Largura * DetectorDeTrocaDeFolha.Altura];
                new Random(5000 + _k).NextBytes(m);
                Passo(m, confirmar);
            }
        }

        private void Passo(byte[] m, bool confirmar)
        {
            _k++;
            _t += Quadro;
            if (d.Alimentar(m, _t))
            {
                Disparos++;
                if (confirmar) d.ConfirmarCaptura();
            }
        }
    }

    /// Miniatura de uma cena fixa + ruído de ±1 (abaixo do limiar "parado" de 2,25).
    private static byte[] Miniatura(int semente, Random ruido)
    {
        var baseR = new Random(semente);
        var m = new byte[DetectorDeTrocaDeFolha.Largura * DetectorDeTrocaDeFolha.Altura];
        baseR.NextBytes(m);
        for (int i = 0; i < m.Length; i++) m[i] = (byte)Math.Clamp(m[i] / 2 + 64 + ruido.Next(-1, 2), 0, 255);
        return m;
    }

    [Fact]
    public void PrimeiraFolha_CapturadaQuandoAcenaFicaParada_PorAssentamento()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 12); // 12 × 66 ms = 792 ms: ainda não assentou
        Assert.Equal(0, s.Disparos);
        s.Cena(1, 2);
        Assert.Equal(1, s.Disparos);
    }

    [Fact]
    public void MesmaCenaParada_NuncaCapturaDuasVezes()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 200);
        Assert.Equal(1, s.Disparos);
        Assert.Equal(1, d.Capturas);
    }

    [Fact]
    public void Movimento_DepoisParado_DepoisMudanca_CapturaAFolhaNova()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20);
        s.Movimento(10);
        Assert.Equal(1, s.Disparos); // durante o movimento, nada
        s.Cena(2, 20);
        Assert.Equal(2, s.Disparos);
        s.Movimento(8);
        s.Cena(3, 20);
        Assert.Equal(3, s.Disparos);
    }

    [Fact]
    public void MesmaFolhaDevolvida_DepoisDoMovimento_NaoDuplica()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20);
        s.Movimento(10);
        s.Cena(1, 40); // a mão saiu e a mesma folha ficou
        Assert.Equal(1, s.Disparos);
        s.Movimento(5);
        s.Cena(2, 20); // agora sim uma folha nova
        Assert.Equal(2, s.Disparos);
    }

    // S6 (revisão final, I7): depois da foto a câmera volta do modo máximo e a exposição automática reassenta noutro
    // nível (+8 tons, ganho diferente). A mesma folha, mais clara ou mais escura, NÃO pode virar página repetida.
    [Theory]
    [InlineData(1.0, 8)]
    [InlineData(1.0, -10)]
    [InlineData(1.12, 0)]
    [InlineData(0.9, 6)]
    public void MesmaFolha_ComOutraExposicao_DepoisDaTrocaDeModo_NaoDuplica(double ganho, int deslocamento)
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20);
        Assert.Equal(1, s.Disparos);
        s.Movimento(3); // os primeiros quadros pós-troca diferem muito (outra proporção/exposição)
        s.CenaExposta(1, 60, ganho, deslocamento);
        Assert.Equal(1, s.Disparos);
    }

    [Fact]
    public void FolhaNova_ComOutraExposicao_AindaECapturada()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20);
        s.Movimento(5);
        s.CenaExposta(2, 30, 1.1, 8);
        Assert.Equal(2, s.Disparos);
    }

    [Fact]
    public void DiferencaNormalizada_IgnoraGanhoEDeslocamentoGlobais()
    {
        var a = new byte[] { 10, 50, 90, 130 };
        var b = a.Select(v => (byte)(v * 1.2 + 7)).ToArray();
        Assert.True(DetectorDeTrocaDeFolha.DiferencaNormalizada(a, b) < 1.0);
        var c = new byte[] { 130, 90, 50, 10 }; // outra "folha"
        Assert.True(DetectorDeTrocaDeFolha.DiferencaNormalizada(a, c) > 30);
        var liso = new byte[] { 80, 80, 80, 80 };
        Assert.Equal(0, DetectorDeTrocaDeFolha.DiferencaNormalizada(liso, liso.Select(v => (byte)(v + 9)).ToArray()));
    }

    [Fact]
    public void MovimentoContinuo_NuncaDispara()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Movimento(300);
        Assert.Equal(0, s.Disparos);
    }

    [Fact]
    public void ParadoPorMenosQueOAssentamento_EntreMovimentos_NaoDispara()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20);
        for (int i = 0; i < 10; i++) { s.Movimento(3); s.Cena(10 + i, 6); } // pausas de ~400 ms
        Assert.Equal(1, s.Disparos);
    }

    [Fact]
    public void AguardandoCaptura_NaoDisparaDeNovo_EFalhaPermiteRepetir()
    {
        var d = new DetectorDeTrocaDeFolha();
        var s = new Sequencia(d);
        s.Cena(1, 20, confirmar: false);
        Assert.Equal(1, s.Disparos);
        Assert.True(d.AguardandoCaptura);
        s.Cena(1, 30, confirmar: false);
        Assert.Equal(1, s.Disparos); // esperando a foto: não dispara de novo
        d.CapturaFalhou();
        Assert.False(d.AguardandoCaptura);
        s.Cena(1, 20, confirmar: false);
        Assert.Equal(2, s.Disparos); // a falha permite tentar a mesma folha de novo
        d.ConfirmarCaptura();
        s.Cena(1, 30);
        Assert.Equal(2, s.Disparos);
    }

    [Theory]
    [InlineData(SensibilidadeDoLote.Baixa, 12.0, 10.0)]
    [InlineData(SensibilidadeDoLote.Normal, 8.0, 6.0)]
    [InlineData(SensibilidadeDoLote.Alta, 5.0, 3.0)]
    public void Sensibilidade_AjustaOsLimiares(SensibilidadeDoLote s, double movimento, double folhaNova)
    {
        var d = new DetectorDeTrocaDeFolha(s);
        Assert.Equal(movimento, d.LimiarMovimento);
        Assert.Equal(folhaNova, d.LimiarFolhaNova);
        Assert.Equal(2.25, DetectorDeTrocaDeFolha.LimiarParado);
        Assert.InRange(DetectorDeTrocaDeFolha.LimiarParado, 2.0, 2.5); // faixa do spike A §8.4
    }

    [Fact]
    public void Miniatura_DeQuadroBgra_UsaLuminancia()
    {
        int w = 320, h = 240;
        var q = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            if (x < w / 2) { q[i + 2] = 255; } // metade esquerda vermelha (luma 76)
            else { q[i] = 255; q[i + 1] = 255; q[i + 2] = 255; } // direita branca
            q[i + 3] = 255;
        }
        var m = DetectorDeTrocaDeFolha.Miniatura(q, w, h);
        Assert.Equal(80 * 60, m.Length);
        Assert.Equal(76, m[0]);
        Assert.Equal(255, m[79]);
        Assert.Throws<ArgumentException>(() => DetectorDeTrocaDeFolha.Miniatura(new byte[10], w, h));
    }

    [Fact]
    public void Diferenca_MediaAbsoluta()
    {
        var a = new byte[] { 0, 10, 20, 30 };
        var b = new byte[] { 4, 6, 20, 40 };
        Assert.Equal(4.5, DetectorDeTrocaDeFolha.Diferenca(a, b));
    }
}
