using System.Runtime.InteropServices;
using mPdf.App.Services.Digitalizacao;
using OpenCvSharp;

// Fixture de teste: degradê linha a linha com Mat.Row (descartado) é claro e barato o bastante aqui.
#pragma warning disable OCVS003

namespace mPdf.App.Tests.Digitalizacao;

/// Fixtures SINTÉTICAS da Digitalização (Tarefa 3) — nenhuma foto real, nenhum documento real. Uma "folha" branca
/// com texto (e, se pedido, um bloco vermelho e um bloco preto sólidos) é fotografada em perspectiva sobre um fundo
/// texturizado: girada, com keystone, sombra em degradê, ruído e desfoque leve. Devolve a foto (BGR) e os cantos
/// verdadeiros (TL, TR, BR, BL) na foto — o oráculo do erro de canto.
internal static class FolhaSintetica
{
    /// Página com texto preto em fundo branco. `largura`×`altura` em px (a proporção define o "papel").
    public static Mat Pagina(int largura, int altura, bool blocoVermelho = false, bool blocoPreto = false)
    {
        var page = new Mat(altura, largura, MatType.CV_8UC3, Scalar.White);
        double s = largura / 1240.0; // escala do texto: 1240 px = A4 a 150 dpi
        Cv2.PutText(page, "RELATORIO DE TESTE - DIGITALIZAR", new Point(100 * s, 160 * s), HersheyFonts.HersheyDuplex, 1.5 * s, Scalar.Black, Math.Max(1, (int)(3 * s)));
        int passo = Math.Max(8, (int)(35 * s));
        for (int y = (int)(250 * s), i = 0; y < altura - 120 * s; y += passo, i++)
            Cv2.PutText(page, $"Linha {i:00}: o rapido cachorro marrom pula sobre a raposa 0123456789", new Point(100 * s, y),
                HersheyFonts.HersheySimplex, 0.8 * s, Scalar.Black, Math.Max(1, (int)(1.6 * s)));
        if (blocoVermelho)
            Cv2.Rectangle(page, new Rect((int)(largura * 0.55), (int)(altura * 0.70), (int)(largura * 0.3), (int)(altura * 0.12)), new Scalar(30, 30, 220), -1);
        if (blocoPreto)
            Cv2.Rectangle(page, new Rect((int)(largura * 0.10), (int)(altura * 0.70), (int)(largura * 0.3), (int)(altura * 0.12)), Scalar.Black, -1);
        return page;
    }

    /// Fundo texturizado (degradê + veios senoidais + ruído) — uma mesa, não um fundo liso.
    public static Mat Fundo(int largura, int altura, int semente = 7)
    {
        var bg = new Mat(altura, largura, MatType.CV_8UC3);
        for (int y = 0; y < altura; y++)
        {
            using var linhaBg = bg.Row(y);
            linhaBg.SetTo(new Scalar(70 + 40.0 * y / altura, 90 + 30.0 * y / altura, 110));
        }
        using (var veios = new Mat(altura, largura, MatType.CV_32FC1))
        {
            var linha = new float[largura];
            for (int y = 0; y < altura; y++)
            {
                for (int x = 0; x < largura; x++)
                    linha[x] = (float)(12 * Math.Sin((x + 9 * Math.Sin(y / 37.0)) / 6.0));
                Marshal.Copy(linha, 0, veios.Ptr(y), largura);
            }
            using var f = new Mat(); bg.ConvertTo(f, MatType.CV_32FC3);
            using var v3 = new Mat(); Cv2.Merge([veios, veios, veios], v3);
            Cv2.Add(f, v3, f);
            f.ConvertTo(bg, MatType.CV_8UC3);
        }
        using (var ruido = new Mat(altura, largura, MatType.CV_8UC3))
        {
            new RNG((ulong)semente).Fill(ruido, DistributionType.Normal, Scalar.All(0), Scalar.All(12));
            Cv2.Add(bg, ruido, bg);
        }
        return bg;
    }

    /// Fotografa `pagina` num quadro `fw`×`fh`: ocupa `ocupacao` da altura, girada `graus`, keystone `keystone`
    /// (topo mais estreito), sombra de 35 % de cima para baixo, desfoque 3×3. Devolve a foto e os cantos verdadeiros.
    public static (Mat Foto, Point2f[] Cantos) Fotografar(Mat pagina, int fw, int fh, double graus = 8, double keystone = 0.07,
        double ocupacao = 0.80, bool sombra = true)
    {
        var foto = Fundo(fw, fh);
        double aspecto = (double)pagina.Height / pagina.Width;
        double ph = fh * ocupacao, pw = ph / aspecto;
        if (pw > fw * ocupacao) { pw = fw * ocupacao; ph = pw * aspecto; } // folha deitada num quadro estreito
        double cx = fw / 2.0, cy = fh / 2.0, ang = graus * Math.PI / 180, k = keystone;
        var rect = new[] { (-pw / 2 * (1 - k), -ph / 2), (pw / 2 * (1 - k), -ph / 2), (pw / 2, ph / 2), (-pw / 2, ph / 2) };
        var verdade = rect.Select(r => new Point2f(
            (float)(cx + r.Item1 * Math.Cos(ang) - r.Item2 * Math.Sin(ang)),
            (float)(cy + r.Item1 * Math.Sin(ang) + r.Item2 * Math.Cos(ang)))).ToArray();
        var src = new[] { new Point2f(0, 0), new Point2f(pagina.Width - 1, 0), new Point2f(pagina.Width - 1, pagina.Height - 1), new Point2f(0, pagina.Height - 1) };
        using (var H = Cv2.GetPerspectiveTransform(src, verdade))
        using (var warped = new Mat())
        using (var ones = new Mat(pagina.Size(), MatType.CV_8UC1, Scalar.All(255)))
        using (var mask = new Mat())
        {
            Cv2.WarpPerspective(pagina, warped, H, new Size(fw, fh), InterpolationFlags.Linear);
            Cv2.WarpPerspective(ones, mask, H, new Size(fw, fh), InterpolationFlags.Nearest);
            warped.CopyTo(foto, mask);
        }
        if (sombra) Sombrear(foto, 0.35);
        Cv2.GaussianBlur(foto, foto, new Size(3, 3), 0);
        return (foto, verdade);
    }

    /// Escurece de cima (0 %) para baixo (`forca`).
    public static void Sombrear(Mat foto, double forca)
    {
        using var shade = new Mat(foto.Rows, foto.Cols, MatType.CV_32FC1);
        int linhas = foto.Rows;
        for (int y = 0; y < linhas; y++)
        {
            using var linha = shade.Row(y);
            linha.SetTo(Scalar.All(1.0 - forca * y / linhas));
        }
        using var f = new Mat(); foto.ConvertTo(f, MatType.CV_32FC3);
        using var s3 = new Mat(); Cv2.Merge([shade, shade, shade], s3);
        Cv2.Multiply(f, s3, f);
        f.ConvertTo(foto, MatType.CV_8UC3);
    }

    /// Foto BGR -> página da câmera como o Task 2 entrega: BGRA32 compacto, DPI 0.
    public static PaginaCapturada ComoCaptura(Mat fotoBgr)
    {
        using var bgra = new Mat();
        Cv2.CvtColor(fotoBgr, bgra, ColorConversionCodes.BGR2BGRA);
        var bytes = new byte[bgra.Rows * bgra.Cols * 4];
        using (var cont = bgra.IsContinuous() ? bgra.Clone() : bgra.Clone())
            Marshal.Copy(cont.Data, bytes, 0, bytes.Length);
        return new PaginaCapturada(bytes, FormatoDaImagem.Bgra32, 0, 0, bgra.Cols, bgra.Rows, TipoDeFonte.Camera);
    }

    public static double ErroMaximo(IReadOnlyList<PontoDaFolha> achados, Point2f[] verdade) =>
        achados.Zip(verdade, (a, b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y))).Max();
}
