namespace mPdf.App.Views;

/// Quanto do navegador de página cabe na barra superior.
public enum NivelNavegador
{
    /// Primeira, anterior, campo "de N", próxima, última.
    Completo,
    /// Anterior, campo "de N", próxima.
    SemExtremos,
    /// Só o campo "de N" (o mais importante: digitar a página e ir).
    SoCampo,
}

/// Regra pura do layout responsivo da barra superior com o navegador de página no meio. A barra é cheia:
/// na largura de projeto (1200px, janela restaurada) sobram ~35px entre os grupos esquerdo e direito.
/// Ordem de recuo: primeiro somem os botões das pontas, depois os de passo; quando nem o campo cabe o
/// rótulo do "Assinar em lote" recolhe (o ícone e o tooltip ficam). Se nem assim o campo cabe (janela
/// encaixada na metade da tela), `Cabe` = false: a janela oculta o navegador da barra por inteiro (nunca
/// recortado) e o Ctrl+G abre o campo flutuante.
public static class NavegadorPaginaLayout
{
    public static (NivelNavegador Nivel, bool RecolherRotuloLote, bool Cabe) Escolher(
        double livre, double larguraCompleto, double larguraSemExtremos, double larguraSoCampo, double larguraRotuloLote)
    {
        if (Melhor(livre, larguraCompleto, larguraSemExtremos, larguraSoCampo) is { } comRotulo)
            return (comRotulo, false, true);
        double semRotulo = livre + larguraRotuloLote;
        return Melhor(semRotulo, larguraCompleto, larguraSemExtremos, larguraSoCampo) is { } n
            ? (n, true, true)
            : (NivelNavegador.SoCampo, true, false);
    }

    private static NivelNavegador? Melhor(double livre, double completo, double semExtremos, double soCampo)
    {
        if (livre >= completo) return NivelNavegador.Completo;
        if (livre >= semExtremos) return NivelNavegador.SemExtremos;
        if (livre >= soCampo) return NivelNavegador.SoCampo;
        return null;
    }
}
