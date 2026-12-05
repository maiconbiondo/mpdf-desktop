using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using mPdf.App.Icons;
using Xunit;

namespace mPdf.App.Tests;

/// Digitalizar (Tarefa 5, correção B): toda `FontFamily` do tema resolve na face EMBARCADA pretendida — nunca no
/// fallback do sistema (Arial), que desenha os ícones Phosphor como caixa vazia ("tofu").
///
/// Achado: `#Phosphor-Bold` sobre a PASTA de fontes não resolvia, no app real e no host de testes igualmente (sonda
/// num .exe WPF próprio com Application e o tema mesclado como no App.xaml: TryGetGlyphTypeface = false, família
/// "Arial"). O Win32 family name do arquivo é "Phosphor-Bold" (subfamília "Regular"), mas o WPF/DirectWrite tira o
/// "Bold" do nome e agrupa o arquivo sob a família "Phosphor" como peso Bold — não existe família "Phosphor-Bold".
/// Efeito: o tique de todo checkbox `mPdf.Check` marcado saía como caixa vazia.
public class FontesDoTemaTests
{
    private static void RunSta(Action scenario)
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try { scenario(); }
            catch (Exception ex) { threadEx = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "thread STA não terminou em 20 s");
        if (threadEx is not null) ExceptionDispatchInfo.Capture(threadEx).Throw();
    }

    /// Tema carregado como no App.xaml (tokens + mPdfTheme por pack URI).
    private static ResourceDictionary Tema()
    {
        _ = Application.Current; // o construtor estático de Application registra pack:// (o host de testes não tem App)
        var rd = new ResourceDictionary();
        rd.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/Tokens.Escuro.xaml") });
        rd.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/mPdf.App;component/Themes/mPdfTheme.xaml") });
        return rd;
    }

    // Chave -> arquivo embarcado que a face Normal tem de usar.
    private static readonly Dictionary<string, string> Pretendidas = new()
    {
        ["Fonte.Inter"] = "inter-400.ttf",
        ["Fonte.Phosphor"] = "phosphor.ttf",
        ["Fonte.PhosphorFill"] = "phosphor-fill.ttf",
        ["Fonte.PhosphorBold"] = "phosphor-bold.ttf",
    };

    [Fact]
    public void TodaFamiliaDoTema_ResolveNaFaceEmbarcadaPretendida()
    {
        RunSta(() =>
        {
            var tema = Tema();
            var familias = tema.MergedDictionaries
                .SelectMany(d => d.Keys.Cast<object>().Select(k => (Chave: k, Valor: d[k])))
                .Where(e => e.Valor is FontFamily)
                .ToList();
            // controle de cobertura: a varredura enxerga TODAS as famílias do tema, e nenhuma ficou sem oráculo
            Assert.Equal(Pretendidas.Keys.OrderBy(k => k), familias.Select(f => (string)f.Chave).OrderBy(k => k));

            var falhas = new List<string>();
            foreach (var (chave, valor) in familias)
            {
                var ff = (FontFamily)valor!;
                var tf = new Typeface(ff, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                if (!tf.TryGetGlyphTypeface(out var g))
                {
                    falhas.Add($"{chave}: não resolve (cai em '{string.Join("|", ff.FamilyNames.Values)}')");
                    continue;
                }
                string arquivo = g.FontUri.Segments.Last().ToLowerInvariant();
                if (!g.FontUri.AbsoluteUri.Contains("/mPdf.App;component/Assets/Fonts/", StringComparison.OrdinalIgnoreCase)
                    || arquivo != Pretendidas[(string)chave])
                    falhas.Add($"{chave}: resolve em {g.FontUri} (esperado {Pretendidas[(string)chave]})");
            }
            Assert.True(falhas.Count == 0, string.Join("; ", falhas));
        });
    }

    [Fact]
    public void TiqueDoCheckbox_TemGlifoNaFonteBold()
    {
        // O tique do `mPdf.Check` (Fonte.PhosphorBold + "check"): o glifo existe na face que resolve.
        RunSta(() =>
        {
            var ff = (FontFamily)Tema()["Fonte.PhosphorBold"];
            Assert.True(new Typeface(ff, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var g));
            Assert.True(g.CharacterToGlyphMap.ContainsKey(Ph.Glyph("check")[0]));
        });
    }
}
