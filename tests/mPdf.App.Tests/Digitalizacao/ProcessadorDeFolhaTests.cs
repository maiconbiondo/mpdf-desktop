using System.Diagnostics;
using System.IO;
using mPdf.App.Services.Digitalizacao;
using OpenCvSharp;

namespace mPdf.App.Tests.Digitalizacao;

/// Digitalizar (Tarefa 3): foto da câmera -> folha. Tudo sobre imagens SINTÉTICAS (`FolhaSintetica`).
public class ProcessadorDeFolhaTests(Xunit.Abstractions.ITestOutputHelper saida)
{
    // A4 a 150 dpi (1240×1754) fotografada num quadro 2400×1800 (4,3 MP): rápido o bastante para a suíte.
    private static (PaginaCapturada Captura, Point2f[] Verdade) FotoA4(int fw = 2400, int fh = 1800, bool cor = false, bool preto = false,
        double graus = 8, double keystone = 0.07)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754, blocoVermelho: cor, blocoPreto: preto);
        var (foto, verdade) = FolhaSintetica.Fotografar(pagina, fw, fh, graus, keystone);
        using (foto) return (FolhaSintetica.ComoCaptura(foto), verdade);
    }

    // Revisão final (Minor 7): quadro BGRA mais curto que Stride × Altura é recusado (não lê memória fora do buffer),
    // no processamento e na compactação do lote.
    [Fact]
    public void QuadroBgraIncompleto_ERecusado()
    {
        var (cap, _) = FotoA4(640, 480);
        var curto = cap with { Imagem = cap.Imagem[..(cap.Imagem.Length - 1)] };
        Assert.Equal("Quadro da câmera incompleto.", Assert.Throws<ArgumentException>(() => ProcessadorDeFolha.Detectar(curto)).Message.Split(" (")[0]);
        Assert.Throws<ArgumentException>(() => ProcessamentoPadrao.Instancia.Compactar(curto));
        Assert.Equal(FormatoDaImagem.Jpeg, ProcessamentoPadrao.Instancia.Compactar(cap).Formato);
    }

    [Fact]
    public void Detectar_AchaOsQuatroCantos_ComErroPequeno()
    {
        var (cap, verdade) = FotoA4();
        var d = ProcessadorDeFolha.Detectar(cap);
        Assert.True(d.Encontrada);
        Assert.Equal(4, d.Cantos.Count);
        double diagonal = Math.Sqrt(2400.0 * 2400 + 1800.0 * 1800);
        double erro = FolhaSintetica.ErroMaximo(d.Cantos, verdade);
        saida.WriteLine($"2400×1800: erro máx. de canto {erro:0.0} px");
        Assert.True(erro < 0.004 * diagonal, $"erro máx. de canto {erro:0.0} px (limite {0.004 * diagonal:0.0})");
    }

    [Fact]
    public void Processar_A4_EncaixaNoPapel_EDerivaODpi()
    {
        var (cap, verdade) = FotoA4();
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        Assert.True(f.BordaEncontrada);
        Assert.False(f.BordaNaoEncontrada);
        Assert.Equal(PapelDaFolha.A4, f.Papel);
        Assert.InRange((double)f.Altura / f.Largura, 1.414 * 0.995, 1.414 * 1.005);
        // DPI = px do lado curto (antes do recorte de 0,4 %) ÷ 8,27 pol.
        Assert.InRange(f.Dpi, f.Largura / 8.268 * 0.98, f.Largura / 8.268 * 1.03);
        // O lado curto na foto tem ~ (1 - k/2) × largura projetada: o DPI cai na faixa esperada para 2400×1800.
        Assert.InRange(f.Dpi, 110, 180);
        Assert.Equal(verdade.Length, f.Cantos.Count);
    }

    [Theory]
    [InlineData(1100, 1423, PapelDaFolha.Carta, 11.0 / 8.5)]
    [InlineData(1100, 1812, PapelDaFolha.Oficio, 14.0 / 8.5)]
    [InlineData(1240, 1754, PapelDaFolha.A4, 297.0 / 210)]
    public void Processar_EncaixaNoPapelMaisProximo(int w, int h, PapelDaFolha papel, double aspecto)
    {
        using var pagina = FolhaSintetica.Pagina(w, h);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800, graus: 5, keystone: 0.03);
        using (foto)
        {
            var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(foto), new OpcoesDaFolha());
            Assert.Equal(papel, f.Papel);
            Assert.InRange((double)f.Altura / f.Largura, aspecto * 0.995, aspecto * 1.005);
        }
    }

    [Fact]
    public void Processar_ProporcaoLivre_MantemOAspecto()
    {
        using var pagina = FolhaSintetica.Pagina(1300, 1500); // 1,154 — longe de todos os papéis
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800, graus: 4, keystone: 0.0);
        using (foto)
        {
            var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(foto), new OpcoesDaFolha());
            Assert.Equal(PapelDaFolha.Livre, f.Papel);
            Assert.InRange((double)f.Altura / f.Largura, 1.154 * 0.97, 1.154 * 1.03);
            Assert.True(f.Dpi > 0); // DPI suposto pela largura de uma A4 (página com tamanho plausível)
        }
    }

    [Fact]
    public void Processar_A5Preferido_UsaAsPolegadasDaA5_SemPreferenciaFicaA4()
    {
        // A4 e A5 têm a mesma proporção (√2): só a preferência do usuário distingue — e muda o DPI.
        var (cap, _) = FotoA4();
        var a4 = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var a5 = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(PapelPreferido: PapelDaFolha.A5));
        Assert.Equal(PapelDaFolha.A4, a4.Papel);
        Assert.Equal(PapelDaFolha.A5, a5.Papel);
        Assert.InRange(a5.Dpi / a4.Dpi, 210.0 / 148 * 0.99, 210.0 / 148 * 1.01);
    }

    [Fact]
    public void Processar_FolhaDeitada_SaiEmPaisagem()
    {
        using var retrato = FolhaSintetica.Pagina(1240, 1754);
        using var pagina = new Mat();
        Cv2.Rotate(retrato, pagina, RotateFlags.Rotate90Clockwise);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800, graus: 6, keystone: 0.04);
        using (foto)
        {
            var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(foto), new OpcoesDaFolha());
            Assert.Equal(PapelDaFolha.A4, f.Papel);
            Assert.True(f.Largura > f.Altura);
            Assert.InRange((double)f.Largura / f.Altura, 1.414 * 0.995, 1.414 * 1.005);
        }
    }

    [Fact]
    public void ModoCinza_Sai8BitsCinza_ESemSombra()
    {
        var (cap, _) = FotoA4();
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        Assert.Equal(FormatoDePixels.Cinza8, f.Formato);
        Assert.Equal(f.Largura * f.Altura, f.Pixels.Length);
        Assert.Equal(f.Largura, f.Stride);
        // A foto tinha 35 % de sombra de cima para baixo: o papel (margem direita, sem texto) fica igual em cima e embaixo.
        double topo = MediaCinza(f, 0.90, 0.97, 0.03, 0.10), base_ = MediaCinza(f, 0.90, 0.97, 0.88, 0.95);
        Assert.True(Math.Abs(topo - base_) < 12, $"papel topo {topo:0} vs base {base_:0}");
        Assert.True(topo > 225, $"papel não ficou branco: {topo:0}");
        Assert.Contains(f.Pixels, p => p < 100); // o texto continua lá
    }

    /// Página A4 sintética com um bloco SÓLIDO de 15 % da largura (x 0,70–0,85; y 0,40–0,55), fotografada com a sombra
    /// de 35 %. O oráculo do miolo é a cor de origem passada pela curva de contraste (papel 230 → 255).
    private static PaginaCapturada FotoComBloco15(Scalar cor)
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754);
        Cv2.Rectangle(pagina, new Rect((int)(1240 * 0.70), (int)(1754 * 0.40), (int)(1240 * 0.15), (int)(1754 * 0.15)), cor, -1);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800);
        using (foto) return FolhaSintetica.ComoCaptura(foto);
    }

    private static double Contraste(double v) => Math.Min(255, v * 255 / 230);

    [Theory]
    [InlineData(110)] // cinza médio
    [InlineData(50)]  // cinza escuro
    public void ModoCinza_BlocoSolidoGrande_ContinuaCheio_EASombraSome(int nivel)
    {
        // Defeito da T4: em Tons de cinza (o padrão) o bloco sólido saía como contorno vazado — a divisão pelo fundo
        // LOCAL tratava o miolo como "papel escuro". Só o P&B pode vazar preenchimentos.
        var f = ProcessadorDeFolha.Processar(FotoComBloco15(Scalar.All(nivel)), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        double miolo = MediaCinza(f, 0.73, 0.82, 0.43, 0.52);
        saida.WriteLine($"nível {nivel}: miolo {miolo:0} (esperado ≈ {Contraste(nivel):0})");
        Assert.InRange(miolo, Contraste(nivel) - 20, Contraste(nivel) + 20);
        // e a sombra continua aplainada (papel da margem direita igual em cima e embaixo, e branco)
        double topo = MediaCinza(f, 0.90, 0.97, 0.03, 0.10), base_ = MediaCinza(f, 0.90, 0.97, 0.88, 0.95);
        Assert.True(Math.Abs(topo - base_) < 12, $"papel topo {topo:0} vs base {base_:0}");
        Assert.True(topo > 225 && base_ > 225, $"papel não ficou branco: {topo:0}/{base_:0}");
    }

    [Fact]
    public void ModoColorido_BlocoSolidoGrande_ContinuaCheio_EASombraSome()
    {
        var f = ProcessadorDeFolha.Processar(FotoComBloco15(new Scalar(30, 30, 220)), new OpcoesDaFolha(ModoDeCor.Colorido));
        var (b, g, r) = MediaBgr(f, 0.73, 0.82, 0.43, 0.52);
        saida.WriteLine($"miolo B{b:0} G{g:0} R{r:0} (esperado ≈ B{Contraste(30):0} G{Contraste(30):0} R{Contraste(220):0})");
        Assert.InRange(r, Contraste(220) - 25, 255);
        Assert.InRange(g, 0, Contraste(30) + 25);
        Assert.InRange(b, 0, Contraste(30) + 25);
        var (tb, tg, tr) = MediaBgr(f, 0.90, 0.97, 0.03, 0.10);
        var (bb, bg, br) = MediaBgr(f, 0.90, 0.97, 0.88, 0.95);
        Assert.True(Math.Abs((tb + tg + tr) - (bb + bg + br)) / 3 < 12, $"papel topo {(tb + tg + tr) / 3:0} vs base {(bb + bg + br) / 3:0}");
    }

    [Fact]
    public void ModoPretoEBranco_SoDoisNiveis()
    {
        var (cap, _) = FotoA4();
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco));
        Assert.Equal(FormatoDePixels.PretoEBranco, f.Formato);
        Assert.Equal(f.Largura * f.Altura, f.Pixels.Length);
        Assert.All(f.Pixels.Distinct(), v => Assert.True(v is 0 or 255, $"nível {v}"));
        int pretos = f.Pixels.Count(p => p == 0);
        Assert.InRange(pretos, f.Pixels.Length / 200, f.Pixels.Length / 4); // texto, não página preta nem vazia
    }

    [Fact]
    public void ModoPretoEBranco_VazaBlocoSolido_DefeitoConhecidoEAceito()
    {
        // Limiar adaptativo: o miolo de um bloco preto grande vira branco (só o contorno fica). Aceito: P&B é para texto.
        var (cap, _) = FotoA4(preto: true);
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.PretoEBranco));
        double miolo = MediaCinza(f, 0.20, 0.30, 0.74, 0.78);
        Assert.True(miolo > 128, $"miolo do bloco preto = {miolo:0} (esperado vazado)");
    }

    [Fact]
    public void ModoColorido_MantemOCroma_EBrancoNeutro()
    {
        var (cap, _) = FotoA4(cor: true);
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.Colorido));
        Assert.Equal(FormatoDePixels.Bgr24, f.Formato);
        Assert.Equal(f.Largura * f.Altura * 3, f.Pixels.Length);
        Assert.Equal(f.Largura * 3, f.Stride);
        var (b, g, r) = MediaBgr(f, 0.62, 0.78, 0.73, 0.79); // miolo do bloco vermelho
        Assert.True(r - g > 80 && r - b > 80, $"bloco vermelho perdeu o croma: B{b:0} G{g:0} R{r:0}");
        // O fundo da foto era azulado e sombreado: o papel sai neutro (balanço de branco).
        var (pb, pg, pr) = MediaBgr(f, 0.90, 0.97, 0.05, 0.12);
        Assert.True(Math.Max(pb, Math.Max(pg, pr)) - Math.Min(pb, Math.Min(pg, pr)) < 12, $"papel com dominante: B{pb:0} G{pg:0} R{pr:0}");
        Assert.True(pr > 220);
    }

    [Fact]
    public void QuadroSemFolha_UsaOQuadroInteiro_EAvisaBordaNaoEncontrada()
    {
        using var fundo = FolhaSintetica.Fundo(1600, 1200);
        var cap = FolhaSintetica.ComoCaptura(fundo);
        var d = ProcessadorDeFolha.Detectar(cap);
        Assert.False(d.Encontrada);
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        Assert.False(f.BordaEncontrada);
        Assert.True(f.BordaNaoEncontrada);
        Assert.Equal(1600, f.Largura);
        Assert.Equal(1200, f.Altura);
        Assert.Equal(PapelDaFolha.Livre, f.Papel);
        Assert.Equal(new PontoDaFolha(0, 0), f.Cantos[0]);
        Assert.Equal(new PontoDaFolha(1599, 1199), f.Cantos[2]);
        Assert.True(f.Dpi > 0);
    }

    [Fact]
    public void SemBorda_EndireitaOTexto()
    {
        // Folha maior que o quadro (nenhuma borda visível), texto inclinado 3°: o fallback endireita pelo texto.
        using var pagina = FolhaSintetica.Pagina(1240, 1754);
        using var recorte = new Mat(pagina, new Rect(60, 200, 1100, 1300)).Clone();
        using var girada = new Mat();
        using (var m = Cv2.GetRotationMatrix2D(new Point2f(550, 650), -3, 1))
            Cv2.WarpAffine(recorte, girada, m, recorte.Size(), InterpolationFlags.Linear, BorderTypes.Replicate);
        var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(girada), new OpcoesDaFolha());
        Assert.True(f.BordaNaoEncontrada);
        Assert.InRange(f.AnguloEndireitado, 2.5, 3.5);
    }

    // Teste real (T7, C925e na mão, 2304×1536 sem folha detectada, Tons de cinza): as bordas esquerda e de baixo saíam
    // com faixas "esticadas". Causa: o endireitamento sem borda girava o quadro inteiro com BorderTypes.Replicate — as
    // cunhas dos cantos (fora do quadro original) eram preenchidas repetindo o pixel da borda. Agora: branco do papel.
    [Fact]
    public void SemBorda_EndireitarNaoReplicaABorda_OsCantosSaemBrancos()
    {
        using var pagina = FolhaSintetica.Pagina(1240, 1754);
        using var recorte = new Mat(pagina, new Rect(60, 200, 1100, 1300)).Clone();
        using var girada = new Mat();
        using (var m = Cv2.GetRotationMatrix2D(new Point2f(550, 650), -3, 1))
            Cv2.WarpAffine(recorte, girada, m, recorte.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
        // Moldura escura de 8 px (a mesa aparecendo na beira do quadro): estreita demais para virar "folha".
        Cv2.Rectangle(girada, new Rect(0, 0, girada.Width, girada.Height), Scalar.All(20), 8);
        var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(girada), new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
        Assert.True(f.BordaNaoEncontrada);
        Assert.NotEqual(0, f.AnguloEndireitado);
        int w = f.Largura, h = f.Altura;
        // Os 4 cantos do quadro endireitado vêm de FORA do quadro original: com Replicate eram a moldura escura esticada.
        foreach (var (x, y) in new[] { (2, 2), (w - 3, 2), (2, h - 3), (w - 3, h - 3) })
            Assert.True(f.Pixels[y * w + x] > 200, $"canto ({x},{y}) = {f.Pixels[y * w + x]} (borda replicada)");
    }

    [Fact]
    public void ComBorda_NaoEndireitaDeNovo()
    {
        var (cap, _) = FotoA4();
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        Assert.Equal(0, f.AnguloEndireitado);
    }

    [Fact]
    public void CantosManuais_SaoUsados_EDevolvidos()
    {
        var (cap, verdade) = FotoA4();
        var manuais = verdade.Select(p => new PontoDaFolha(p.X, p.Y)).ToArray();
        // fora de ordem de propósito: o processador ordena TL/TR/BR/BL
        var embaralhados = new[] { manuais[2], manuais[0], manuais[3], manuais[1] };
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(CantosManuais: embaralhados));
        Assert.True(f.CantosManuais);
        Assert.False(f.BordaNaoEncontrada);
        Assert.Equal(PapelDaFolha.A4, f.Papel);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(manuais[i].X, f.Cantos[i].X, 3);
            Assert.Equal(manuais[i].Y, f.Cantos[i].Y, 3);
        }
    }

    [Fact]
    public void CantosManuais_Invalidos_Lancam()
    {
        var (cap, _) = FotoA4();
        Assert.Throws<ArgumentException>(() => ProcessadorDeFolha.Processar(cap,
            new OpcoesDaFolha(CantosManuais: [new(0, 0), new(10, 0), new(10, 10)])));
        Assert.Throws<ArgumentException>(() => ProcessadorDeFolha.Processar(cap,
            new OpcoesDaFolha(CantosManuais: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]))); // área degenerada
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(90, true)]
    [InlineData(180, false)]
    [InlineData(270, true)]
    [InlineData(-90, true)]
    [InlineData(450, true)]
    public void Rotacao_EmPassosDe90(int graus, bool troca)
    {
        var (cap, _) = FotoA4();
        var base0 = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
        var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Rotacao: graus));
        Assert.Equal(troca ? base0.Altura : base0.Largura, f.Largura);
        Assert.Equal(troca ? base0.Largura : base0.Altura, f.Altura);
        Assert.Equal(base0.Dpi, f.Dpi, 6);
    }

    [Fact]
    public void Rotacao_90_GiraNoSentidoHorario()
    {
        // Um ponto escuro no canto superior esquerdo de uma página "livre" vai para o canto superior direito.
        using var img = new Mat(400, 300, MatType.CV_8UC3, Scalar.White);
        Cv2.Rectangle(img, new Rect(0, 0, 40, 40), Scalar.Black, -1);
        var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(img), new OpcoesDaFolha(Rotacao: 90));
        Assert.Equal(400, f.Largura);
        Assert.True(f.Pixels[10 * f.Largura + (f.Largura - 10)] < 60);
        Assert.True(f.Pixels[10 * f.Largura + 10] > 200);
    }

    [Fact]
    public void Rotacao_ForaDe90_Lanca()
    {
        var (cap, _) = FotoA4();
        Assert.Throws<ArgumentException>(() => ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(Rotacao: 45)));
    }

    [Fact]
    public void BufferCurto_Lanca()
    {
        var cap = new PaginaCapturada(new byte[10], FormatoDaImagem.Bgra32, 0, 0, 100, 100, TipoDeFonte.Camera);
        Assert.Throws<ArgumentException>(() => ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha()));
    }

    [Fact]
    public void ImagemCodificada_TambemEntra()
    {
        // Um still JPEG (CapturePhotoToStreamAsync) passa pelo mesmo pipeline.
        using var pagina = FolhaSintetica.Pagina(1240, 1754);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 2400, 1800);
        using (foto)
        {
            byte[] jpg = foto.ToBytes(".jpg");
            var cap = new PaginaCapturada(jpg, FormatoDaImagem.Jpeg, 0, 0, 2400, 1800, TipoDeFonte.Camera);
            var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha());
            Assert.True(f.BordaEncontrada);
            Assert.Equal(PapelDaFolha.A4, f.Papel);
        }
    }

    [Fact]
    public void ResolucaoBaixa_SinalizadaAbaixoDe150Dpi()
    {
        // 1920×1080 dá ~74 dpi numa A4 (spike A §8.3): o diálogo avisa que o OCR pode sofrer.
        using var pagina = FolhaSintetica.Pagina(1240, 1754);
        var (foto, _) = FolhaSintetica.Fotografar(pagina, 1920, 1080, graus: 5, keystone: 0.03);
        using (foto)
        {
            var f = ProcessadorDeFolha.Processar(FolhaSintetica.ComoCaptura(foto), new OpcoesDaFolha());
            Assert.Equal(PapelDaFolha.A4, f.Papel);
            Assert.True(f.Dpi < 150);
            Assert.True(f.ResolucaoBaixaParaOcr);
        }
    }

    [Fact]
    public void Tempo_12MP_DentroDeUmLimiteFolgado()
    {
        using var pagina = FolhaSintetica.Pagina(2480, 3508);
        var (foto, verdade) = FolhaSintetica.Fotografar(pagina, 4000, 3000);
        using (foto)
        {
            var cap = FolhaSintetica.ComoCaptura(foto);
            ProcessadorDeFolha.Processar(FotoA4(800, 600).Captura, new OpcoesDaFolha()); // aquece o nativo
            var sw = Stopwatch.StartNew();
            var f = ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(ModoDeCor.TonsDeCinza));
            sw.Stop();
            saida.WriteLine($"12 MP: {sw.ElapsedMilliseconds} ms, erro {FolhaSintetica.ErroMaximo(f.Cantos, verdade):0.0} px, {f.Largura}×{f.Altura} {f.Papel} {f.Dpi:0} dpi");
            foreach (var modo in new[] { ModoDeCor.Colorido, ModoDeCor.PretoEBranco })
            {
                var sw2 = Stopwatch.StartNew();
                ProcessadorDeFolha.Processar(cap, new OpcoesDaFolha(modo));
                saida.WriteLine($"12 MP {modo}: {sw2.ElapsedMilliseconds} ms");
            }
            Assert.True(f.BordaEncontrada);
            Assert.True(FolhaSintetica.ErroMaximo(f.Cantos, verdade) < 0.004 * 5000);
            Assert.True(sw.ElapsedMilliseconds < 4000, $"12 MP levou {sw.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void SaidaDosTestes_TemONativoDoOpenCv_ENaoTemOFfmpeg()
    {
        string dir = AppContext.BaseDirectory;
        var arquivos = Directory.EnumerateFiles(dir, "*.dll", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
        Assert.Contains("OpenCvSharpExtern.dll", arquivos); // controle positivo: a varredura enxerga os nativos
        Assert.DoesNotContain(arquivos, a => a!.StartsWith("opencv_videoio_ffmpeg", StringComparison.OrdinalIgnoreCase));
    }

    private static double MediaCinza(FolhaProcessada f, double x0, double x1, double y0, double y1)
    {
        long soma = 0; int n = 0;
        for (int y = (int)(f.Altura * y0); y < (int)(f.Altura * y1); y++)
            for (int x = (int)(f.Largura * x0); x < (int)(f.Largura * x1); x++) { soma += f.Pixels[y * f.Largura + x]; n++; }
        return (double)soma / n;
    }

    private static (double B, double G, double R) MediaBgr(FolhaProcessada f, double x0, double x1, double y0, double y1)
    {
        double b = 0, g = 0, r = 0; int n = 0;
        for (int y = (int)(f.Altura * y0); y < (int)(f.Altura * y1); y++)
            for (int x = (int)(f.Largura * x0); x < (int)(f.Largura * x1); x++)
            {
                int i = y * f.Stride + x * 3;
                b += f.Pixels[i]; g += f.Pixels[i + 1]; r += f.Pixels[i + 2]; n++;
            }
        return (b / n, g / n, r / n);
    }
}
