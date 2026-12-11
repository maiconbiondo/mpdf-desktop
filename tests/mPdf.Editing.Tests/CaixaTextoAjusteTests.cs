using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using static mPdf.Editing.Tests.AnnotationRotationRenderTests;

namespace mPdf.Editing.Tests;

/// Caixa de texto v2.23: (1) a caixa NOVA se ajusta ao texto (`EncaixarNoTexto`), (2) o redimensionamento pela alça
/// recalcula a altura exata do texto (`AjustarAlturaAoTexto`, pode encolher), (3) alinhamento Esquerda/Centro/Direita
/// (`/Q` + /AP) e o alargamento da edição ancorado pelo alinhamento. Oráculos: releitura (`ReadAnnotations`, frame
/// exibido), o `/Q` cru e o render PDFium (onde a tinta cai dentro da caixa).
public class CaixaTextoAjusteTests
{
    private static IPdfEditor Ed => PdfEditorFactory.Create();
    private const string Curto = "TESTE";
    private const string LinhaLonga = "Esta linha inteira precisa caber sem quebrar nada"; // ~270 pt em 12 pt Helvetica
    private const string LinhaMedia = "Uma linha media de teste"; // ~135 pt
    private static readonly string TextoEnorme = string.Join(" ", Enumerable.Repeat("palavra", 60));
    private const double M = 18;

    private static AnnotationData Caixa(string texto, double l, double b, double r, double t,
        AlinhamentoTexto al = AlinhamentoTexto.Esquerda, int? giro = null) => new()
    {
        Id = "ft", Kind = AnnotationKind.FreeText, PageIndex = 0, Content = texto, FontSizePt = 12,
        LeftPt = l, BottomPt = b, RightPt = r, TopPt = t, ConteudoRotacaoGraus = giro, Alinhamento = al,
    };

    private static (AnnotationData Lida, Blob Tinta, byte[] Pdf) Colocar(byte[] pagina, AnnotationData a)
    {
        var pdf = Ed.AddAnnotation(pagina, a);
        var lida = Assert.Single(Ed.ReadAnnotations(pdf));
        Assert.False(lida.EncaixarNoTexto); // pedidos, nunca gravados
        Assert.False(lida.AjustarAlturaAoTexto);
        return (lida, Find(Render(pdf), Dark), pdf);
    }

    private static PdfObject? QCru(byte[] pdf)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var annot = doc.GetPage(1).GetAnnotations().Single();
        return annot.GetPdfObject().Get(PdfName.Q);
    }

    private static double Largura(AnnotationData a) => a.RightPt - a.LeftPt;
    private static double Altura(AnnotationData a) => a.TopPt - a.BottomPt;

    // ---------------------------------------------------------------- /Q: gravação e leitura

    [Theory]
    [InlineData(AlinhamentoTexto.Esquerda, null)]
    [InlineData(AlinhamentoTexto.Centro, 1)]
    [InlineData(AlinhamentoTexto.Direita, 2)]
    public void Alinhamento_GravaQ_ERelê(AlinhamentoTexto al, int? q)
    {
        var (lida, _, pdf) = Colocar(Page(0, false), Caixa(Curto, 100, 700, 300, 760, al));
        Assert.Equal(al, lida.Alinhamento);
        var cru = QCru(pdf);
        if (q is null) Assert.Null(cru); // Esquerda = padrão do spec: sem /Q (caixas antigas saem iguais)
        else Assert.Equal(q, ((PdfNumber)cru!).IntValue());
    }

    [Theory] // caixa de outro programa: /Q 2 chega como Direita; ausente/inválido = Esquerda
    [InlineData(2, AlinhamentoTexto.Direita)]
    [InlineData(1, AlinhamentoTexto.Centro)]
    [InlineData(0, AlinhamentoTexto.Esquerda)]
    [InlineData(7, AlinhamentoTexto.Esquerda)]
    [InlineData(-1, AlinhamentoTexto.Esquerda)]
    public void Terceiros_LeQ(int q, AlinhamentoTexto esperado)
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var page = doc.AddNewPage(PageSize.A4);
            var ft = new PdfFreeTextAnnotation(new Rectangle(100, 700, 200, 60), new PdfString("x"));
            ft.SetName(new PdfString("ft"));
            ft.GetPdfObject().Put(PdfName.Q, new PdfNumber(q));
            page.AddAnnotation(ft);
        }
        Assert.Equal(esperado, Ed.ReadAnnotations(ms.ToArray()).Single().Alinhamento);
    }

    [Fact] // a caixa Direita mantém o alinhamento num lift (mover)
    public void Direita_LiftMantem()
    {
        var (_, _, pdf) = Colocar(Page(0, false), Caixa(Curto, 100, 700, 300, 760, AlinhamentoTexto.Direita));
        var movida = AnnotationContentRotationTests.Lift(pdf, "ft", a => a with { LeftPt = a.LeftPt + 20, RightPt = a.RightPt + 20 });
        Assert.Equal(AlinhamentoTexto.Direita, Ed.ReadAnnotations(movida).Single().Alinhamento);
    }

    // ---------------------------------------------------------------- /AP com o alinhamento (todos os ramos)

    [Theory, MemberData(nameof(Frames), MemberType = typeof(AnnotationRotationRenderTests))] // legado (0 sem recorte) e girados/recortados: o texto encosta onde pedido
    public void Alinhamento_NoAp_EmTodosOsFrames(int rot, bool crop)
    {
        // caixa larga (300 pt) e texto curto: a tinta denuncia o alinhamento
        var esq = Colocar(Page(rot, crop), Caixa(Curto, 100, 300, 400, 340)).Tinta;
        var cen = Colocar(Page(rot, crop), Caixa(Curto, 100, 300, 400, 340, AlinhamentoTexto.Centro)).Tinta;
        var dir = Colocar(Page(rot, crop), Caixa(Curto, 100, 300, 400, 340, AlinhamentoTexto.Direita)).Tinta;
        string ctx = $"rot {rot} crop {crop}";
        Assert.True(esq.L < 106, $"{ctx}: esquerda começa em {esq.L:F1}");
        Assert.True(Math.Abs(cen.Cx - 250) < 6, $"{ctx}: centro em {cen.Cx:F1}");
        Assert.True(dir.R > 394 && dir.R <= 400.5, $"{ctx}: direita termina em {dir.R:F1}");
        Assert.True(dir.L > 300, $"{ctx}: direita começa em {dir.L:F1}");
    }

    [Fact] // conteúdo girado 90° (texto corre para baixo): Direita = o fim da linha encosta na BASE da caixa na tela
    public void Alinhamento_ConteudoGirado90_Direita()
    {
        var (a, tinta, _) = Colocar(Page(0, false), Caixa(Curto, 300, 300, 330, 600, AlinhamentoTexto.Direita, giro: 90));
        Assert.Equal(AlinhamentoTexto.Direita, a.Alinhamento);
        Assert.True(tinta.B < 306 && tinta.B >= 299.5, $"o fim do texto devia encostar na base: tinta.B={tinta.B:F1}");
        Assert.True(tinta.T < 400, $"o começo do texto devia estar longe do topo: tinta.T={tinta.T:F1}");
    }

    [Theory] // revisão (item 12): conteúdo girado 180/270 — Direita = o fim da linha encosta na borda certa da caixa
    [InlineData(180)]
    [InlineData(270)]
    public void Alinhamento_ConteudoGirado180e270_Direita(int giro)
    {
        if (giro == 180)
        {
            // texto de ponta-cabeça: o fim da linha fica à ESQUERDA na tela
            var (_, t, _) = Colocar(Page(0, false), Caixa(Curto, 100, 300, 400, 340, AlinhamentoTexto.Direita, giro: 180));
            Assert.True(t.L < 106 && t.L >= 99.5, $"o fim do texto devia encostar à esquerda: tinta.L={t.L:F1}");
            Assert.True(t.R < 200, $"o começo do texto devia estar longe da direita: tinta.R={t.R:F1}");
        }
        else
        {
            // texto correndo para cima: o fim da linha fica no TOPO na tela
            var (_, t, _) = Colocar(Page(0, false), Caixa(Curto, 300, 300, 330, 600, AlinhamentoTexto.Direita, giro: 270));
            Assert.True(t.T > 594 && t.T <= 600.5, $"o fim do texto devia encostar no topo: tinta.T={t.T:F1}");
            Assert.True(t.B > 500, $"o começo do texto devia estar longe da base: tinta.B={t.B:F1}");
        }
    }

    [Fact] // revisão (item 11): /Q não inteiro = inválido = Esquerda (não truncado)
    public void Terceiros_QNaoInteiro_Esquerda()
    {
        using var ms = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(ms)))
        {
            var page = doc.AddNewPage(PageSize.A4);
            var ft = new PdfFreeTextAnnotation(new Rectangle(100, 700, 200, 60), new PdfString("x"));
            ft.SetName(new PdfString("ft"));
            ft.GetPdfObject().Put(PdfName.Q, new PdfNumber(2.5));
            page.AddAnnotation(ft);
        }
        Assert.Equal(AlinhamentoTexto.Esquerda, Ed.ReadAnnotations(ms.ToArray()).Single().Alinhamento);
    }

    [Theory] // NoRotate (caixa de outro programa) em página girada: o /AP plano também alinha
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Alinhamento_NoRotate_Direita(int rot)
    {
        const int f28 = PdfAnnotation.PRINT | PdfAnnotation.NO_ZOOM | PdfAnnotation.NO_ROTATE;
        var caixa = Caixa(Curto, 100, 300, 400, 340, AlinhamentoTexto.Direita) with { Flags = f28 };
        var (a, tinta, _) = Colocar(Page(rot, false), caixa);
        Assert.Equal(AlinhamentoTexto.Direita, a.Alinhamento);
        Assert.True(tinta.Count > 0, "nada desenhado");
        Assert.True(a.RightPt - tinta.R < 6 && tinta.L - a.LeftPt > 200,
            $"rot {rot}: caixa ({a.LeftPt:F1}..{a.RightPt:F1}), tinta ({tinta.L:F1}..{tinta.R:F1})");
    }

    // ---------------------------------------------------------------- caixa NOVA abraça o texto

    [Theory, MemberData(nameof(Frames), MemberType = typeof(AnnotationRotationRenderTests))]
    public void Encaixar_CaixaNovaAbracaOTexto_CantoSupEsqFixo(int rot, bool crop)
    {
        // caixa provisória 200×60 com o canto sup.-esq. no clique (100, 400)
        var pedido = Caixa(Curto, 100, 340, 300, 400) with { EncaixarNoTexto = true };
        var (a, tinta, _) = Colocar(Page(rot, crop), pedido);
        double natural = Ed.LarguraDaLinhaMaisLonga(pedido);
        string ctx = $"rot {rot} crop {crop}";
        Assert.Equal(100, a.LeftPt, 0.5);
        Assert.Equal(400, a.TopPt, 0.5);
        Assert.True(Math.Abs(Largura(a) - (natural + 1)) < 0.5, $"{ctx}: largura {Largura(a):F2}, natural+1 {natural + 1:F2}");
        Assert.InRange(Altura(a), 12, 20); // uma linha de 12 pt + padding
        Assert.True(tinta.R <= a.RightPt + 0.5 && tinta.B >= a.BottomPt - 0.5, $"{ctx}: tinta fora da caixa");
    }

    [Fact] // texto maior que a página: alarga até a borda − 18 pt, quebra e a altura é a do texto quebrado
    public void Encaixar_TextoEnorme_AteAMargem_EQuebra()
    {
        var (a, tinta, _) = Colocar(Page(0, false), Caixa(TextoEnorme, 100, 700, 300, 760) with { EncaixarNoTexto = true });
        Assert.Equal(595 - M, a.RightPt, 0.5);
        Assert.Equal(760, a.TopPt, 0.5);
        Assert.True(Altura(a) > 40, $"altura {Altura(a):F1}");
        Assert.True(tinta.B - a.BottomPt < 8, $"a última linha devia encostar na base: tinta.B={tinta.B:F1} base={a.BottomPt:F1}");
    }

    [Fact] // quebras explícitas: largura = linha mais longa, altura = 2 linhas
    public void Encaixar_DuasLinhas()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa("curta\n" + LinhaLonga, 100, 700, 300, 760) with { EncaixarNoTexto = true });
        Assert.InRange(Largura(a), 250, 300);
        Assert.InRange(Altura(a), 25, 34);
    }

    [Fact] // perto do rodapé: a caixa sobe para caber inteira (nunca sai da página)
    public void Encaixar_PertoDoRodape_Sobe()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa("a\nb\nc", 100, 0, 300, 10) with { EncaixarNoTexto = true });
        Assert.True(a.BottomPt >= -0.01, $"base {a.BottomPt:F2}");
        Assert.True(Altura(a) > 35, $"altura {Altura(a):F1}");
    }

    [Fact] // perto da borda direita: não sai da página
    public void Encaixar_PertoDaBordaDireita_DentroDaPagina()
    {
        var pedido = Caixa(Curto, 585, 700, 595, 760) with { EncaixarNoTexto = true };
        var (a, _, _) = Colocar(Page(0, false), pedido);
        double natural = Ed.LarguraDaLinhaMaisLonga(pedido);
        Assert.True(a.RightPt <= 595 - M + 0.5, $"direita {a.RightPt:F2}"); // recua até a margem, não quebra
        Assert.True(Math.Abs(Largura(a) - (natural + 1)) < 0.5, $"largura {Largura(a):F2}");
        Assert.InRange(Altura(a), 12, 20); // uma linha
    }

    /// Largura/altura EXIBIDAS das páginas de `Frames()` (A4 595×842; CropBox 500×720; 90/270 trocam).
    private static (double W, double H) Exibida(int rot, bool crop)
    {
        var (w, h) = crop ? (500.0, 720.0) : (595.0, 842.0);
        return rot is 90 or 270 ? (h, w) : (w, h);
    }

    [Theory, MemberData(nameof(Frames), MemberType = typeof(AnnotationRotationRenderTests))]
    // revisão: clique a menos de (natural + 18) pt da borda direita — a caixa RECUA para dentro (margem de 18 pt) em
    // vez de quebrar a palavra (antes: "TESTE" em x=540 saía com 2 linhas; em x=560, letras empilhadas)
    public void Encaixar_CliquePertoDaBordaDireita_UmaLinha_RecuaParaDentro(int rot, bool crop)
    {
        var (w, _) = Exibida(rot, crop);
        foreach (double folga in new[] { 55.0, 35.0, 15.0, 2.0 })
        {
            double x = w - folga;
            var pedido = Caixa(Curto, x, 300, Math.Min(w, x + 20), 320) with { EncaixarNoTexto = true };
            var (a, tinta, _) = Colocar(Page(rot, crop), pedido);
            double natural = Ed.LarguraDaLinhaMaisLonga(pedido);
            string ctx = $"rot {rot} crop {crop} x={x}";
            Assert.True(Math.Abs(Largura(a) - (natural + 1)) < 0.5, $"{ctx}: largura {Largura(a):F2}");
            Assert.InRange(Altura(a), 12, 20);
            Assert.True(tinta.T - tinta.B < 15, $"{ctx}: o texto quebrou ({tinta.T - tinta.B:F1} pt)");
            Assert.True(a.LeftPt >= -0.01 && a.RightPt <= w - M + 0.5, $"{ctx}: ({a.LeftPt:F1}..{a.RightPt:F1})");
            Assert.Equal(320, a.TopPt, 0.5);
        }
    }

    [Fact] // revisão: a largura mínima ("W" + padding + 1) vale sempre, não só perto da borda
    public void Encaixar_TextoEstreito_UsaALarguraMinima()
    {
        var pedido = Caixa("i", 100, 700, 120, 720) with { EncaixarNoTexto = true };
        var (a, _, _) = Colocar(Page(0, false), pedido);
        double minima = Ed.LarguraDaLinhaMaisLonga(pedido with { Content = "W" }) + 1;
        Assert.True(Ed.LarguraDaLinhaMaisLonga(pedido) + 1 < minima - 1, "o teste precisa de um texto mais estreito que o mínimo");
        Assert.Equal(minima, Largura(a), 0.5);
    }

    [Theory] // revisão: texto vazio / só espaços ganha uma caixa usável — largura mínima × uma linha
    [InlineData("")]
    [InlineData("   ")]
    public void Encaixar_TextoVazio_CaixaMinimaDeUmaLinha(string texto)
    {
        var pedido = Caixa(texto, 100, 600, 300, 720) with { EncaixarNoTexto = true };
        var (a, _, _) = Colocar(Page(0, false), pedido);
        double minima = Ed.LarguraDaLinhaMaisLonga(pedido with { Content = "W" }) + 1;
        Assert.Equal(100, a.LeftPt, 0.5);
        Assert.Equal(720, a.TopPt, 0.5);
        Assert.Equal(minima, Largura(a), 0.5);
        Assert.InRange(Altura(a), 12, 20);
    }

    [Theory] // revisão (item 12): caixa nova com o conteúdo girado 180/270 — canto sup.-esq. DO CONTEÚDO fixo
    [InlineData(180)]
    [InlineData(270)]
    public void Encaixar_ConteudoGirado180e270(int giro)
    {
        var pedido = Caixa(Curto, 300, 300, 360, 500, giro: giro) with { EncaixarNoTexto = true };
        var (a, _, _) = Colocar(Page(0, false), pedido);
        double natural = Ed.LarguraDaLinhaMaisLonga(pedido);
        if (giro == 180)
        {
            // 180°: o começo da linha fica à DIREITA e o topo do texto EMBAIXO na tela
            Assert.Equal(360, a.RightPt, 0.5);
            Assert.Equal(300, a.BottomPt, 0.5);
            Assert.True(Math.Abs(Largura(a) - (natural + 1)) < 0.5, $"largura {Largura(a):F2}");
            Assert.InRange(Altura(a), 12, 20);
        }
        else
        {
            // 270°: o texto corre para CIMA (começo embaixo) e o topo do texto fica à ESQUERDA
            Assert.Equal(300, a.BottomPt, 0.5);
            Assert.Equal(300, a.LeftPt, 0.5);
            Assert.True(Math.Abs(Altura(a) - (natural + 1)) < 0.5, $"altura exibida {Altura(a):F2}");
            Assert.InRange(Largura(a), 12, 20);
        }
    }

    [Fact] // conteúdo girado 90° (texto para baixo): canto "sup.-esq." do CONTEÚDO = topo-direita na tela
    public void Encaixar_ConteudoGirado90()
    {
        var pedido = Caixa(Curto, 300, 500, 360, 700, giro: 90) with { EncaixarNoTexto = true };
        var (a, _, _) = Colocar(Page(0, false), pedido);
        double natural = Ed.LarguraDaLinhaMaisLonga(pedido);
        Assert.Equal(700, a.TopPt, 0.5);
        Assert.Equal(360, a.RightPt, 0.5);
        Assert.True(Math.Abs(Altura(a) - (natural + 1)) < 0.5, $"altura exibida {Altura(a):F2}");
        Assert.InRange(Largura(a), 12, 20);
    }

    // ---------------------------------------------------------------- altura exata (alça de largura)

    [Fact] // caixa alta demais: a altura encolhe para o texto; o topo fica
    public void AlturaAoTexto_Encolhe()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa(Curto, 100, 400, 300, 760) with { AjustarAlturaAoTexto = true });
        Assert.Equal(760, a.TopPt, 0.5);
        Assert.Equal(100, a.LeftPt, 0.5);
        Assert.Equal(300, a.RightPt, 0.5); // a largura escolhida fica
        Assert.InRange(Altura(a), 12, 20);
    }

    [Fact] // estreitou: o texto quebra e a altura cresce exatamente o necessário, sem cortar a última linha
    public void AlturaAoTexto_Cresce_SemCortar()
    {
        var (a, tinta, _) = Colocar(Page(0, false), Caixa(LinhaLonga, 100, 740, 160, 760) with { AjustarAlturaAoTexto = true });
        Assert.Equal(160, a.RightPt, 0.5);
        Assert.True(Altura(a) > 60, $"altura {Altura(a):F1}");
        Assert.True(tinta.B - a.BottomPt < 8, $"a última linha devia encostar na base: tinta.B={tinta.B:F1} base={a.BottomPt:F1}");
    }

    [Fact] // revisão (item 3): estreitar perto do rodapé — a caixa SOBE para caber o texto, nunca corta
    public void AlturaAoTexto_PertoDoRodape_Sobe()
    {
        var (a, tinta, _) = Colocar(Page(0, false), Caixa(LinhaLonga, 100, 10, 160, 30) with { AjustarAlturaAoTexto = true });
        Assert.True(a.BottomPt >= -0.01, $"base {a.BottomPt:F2}");
        Assert.True(Altura(a) > 60, $"altura {Altura(a):F1}");
        Assert.True(a.TopPt > 70, $"topo {a.TopPt:F1}: devia ter subido");
        Assert.True(tinta.B - a.BottomPt < 8, $"a última linha devia caber: tinta.B={tinta.B:F1} base={a.BottomPt:F1}");
    }

    [Theory] // revisão (item 5): NoRotate (outro programa) em página girada — a altura exata também vale
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void AlturaAoTexto_NoRotate_Encolhe(int rot)
    {
        const int f28 = PdfAnnotation.PRINT | PdfAnnotation.NO_ZOOM | PdfAnnotation.NO_ROTATE;
        var (a, tinta, _) = Colocar(Page(rot, false), Caixa(Curto, 100, 200, 300, 400) with { Flags = f28, AjustarAlturaAoTexto = true });
        string ctx = $"rot {rot}";
        Assert.Equal(400, a.TopPt, 0.5);
        Assert.Equal(100, a.LeftPt, 0.5);
        Assert.Equal(300, a.RightPt, 0.5);
        Assert.InRange(Altura(a), 12, 20);
        Assert.True(tinta.Count > 0 && tinta.T <= a.TopPt + 1 && tinta.B >= a.BottomPt - 1, $"{ctx}: tinta ({tinta.B:F1}..{tinta.T:F1}) fora da caixa");
    }

    [Fact] // conteúdo girado 90°: a "altura" do conteúdo é a largura exibida — encolhe com a DIREITA (topo do texto) fixa
    public void AlturaAoTexto_ConteudoGirado90()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa(Curto, 200, 400, 360, 700, giro: 90) with { AjustarAlturaAoTexto = true });
        Assert.Equal(360, a.RightPt, 0.5);
        Assert.Equal(700, a.TopPt, 0.5);
        Assert.Equal(400, a.BottomPt, 0.5);
        Assert.InRange(Largura(a), 12, 20);
    }

    // ---------------------------------------------------------------- edição: alargar ancorado no alinhamento

    [Fact] // Direita: cresce para a ESQUERDA (borda direita fixa), até a margem
    public void Alargar_Direita_CresceParaAEsquerda()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa(LinhaLonga, 400, 700, 500, 760, AlinhamentoTexto.Direita) with { AjustarLarguraAoTexto = true });
        Assert.Equal(500, a.RightPt, 0.5);
        Assert.True(a.LeftPt < 300 && a.LeftPt >= M - 0.5, $"esquerda {a.LeftPt:F1}");

        var (b, _, _) = Colocar(Page(0, false), Caixa(TextoEnorme, 400, 700, 500, 760, AlinhamentoTexto.Direita) with { AjustarLarguraAoTexto = true });
        Assert.Equal(500, b.RightPt, 0.5);
        Assert.Equal(M, b.LeftPt, 0.5);
    }

    [Fact] // Centro: cresce para os dois lados (centro fixo); encostando numa margem, desloca para dentro
    public void Alargar_Centro_CresceParaOsDoisLados()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa(LinhaMedia, 250, 700, 300, 760, AlinhamentoTexto.Centro) with { AjustarLarguraAoTexto = true });
        Assert.Equal(275, (a.LeftPt + a.RightPt) / 2, 0.5);
        Assert.True(Largura(a) > 100, $"largura {Largura(a):F1}");

        var (b, _, _) = Colocar(Page(0, false), Caixa(LinhaLonga, 30, 700, 80, 760, AlinhamentoTexto.Centro) with { AjustarLarguraAoTexto = true });
        Assert.True(b.LeftPt >= M - 0.5 && b.RightPt <= 595 - M + 0.5, $"({b.LeftPt:F1}..{b.RightPt:F1})");
        Assert.True(Largura(b) > 250, $"largura {Largura(b):F1}");
    }

    [Fact] // Esquerda continua crescendo para a direita (comportamento de antes)
    public void Alargar_Esquerda_CresceParaADireita()
    {
        var (a, _, _) = Colocar(Page(0, false), Caixa(LinhaLonga, 100, 700, 200, 760) with { AjustarLarguraAoTexto = true });
        Assert.Equal(100, a.LeftPt, 0.5);
        Assert.True(a.RightPt > 360, $"direita {a.RightPt:F1}");
    }

    [Fact] // conteúdo girado 90° + Direita: o fim da linha (base na tela) fica, a caixa cresce para CIMA
    public void Alargar_ConteudoGirado90_Direita_CresceParaCima()
    {
        var (a, _, _) = Colocar(Page(0, false),
            Caixa(LinhaLonga, 300, 300, 340, 400, AlinhamentoTexto.Direita, giro: 90) with { AjustarLarguraAoTexto = true });
        Assert.Equal(300, a.BottomPt, 0.5);
        Assert.True(a.TopPt > 550, $"topo {a.TopPt:F1}");
    }
}
