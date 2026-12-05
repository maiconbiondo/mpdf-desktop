using System.Globalization;
using System.Windows;
using System.Windows.Data;
using mPdf.App.Services.Digitalizacao;

namespace mPdf.App.Views;

/// Digitalizar (Tarefa 4): `Visible` quando o valor (enum) tem o nome do parâmetro — aceita vários nomes separados
/// por vírgula ("Camera,Pagina"). Usado para mostrar só o painel do estado atual do diálogo.
public sealed class EstadoParaVisibilidade : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string atual = value?.ToString() ?? "";
        var nomes = (parameter as string ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return nomes.Contains(atual, StringComparer.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// `Collapsed` para null/texto vazio/false; `Visible` para o resto.
public sealed class TemValorParaVisibilidade : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        null => Visibility.Collapsed,
        string s when s.Length == 0 => Visibility.Collapsed,
        bool b => b ? Visibility.Visible : Visibility.Collapsed,
        _ => Visibility.Visible,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// Grupo da lista de aparelhos: `TipoDeFonte` -> "Câmeras" / "Scanners".
public sealed class TipoDeFonteParaGrupo : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is TipoDeFonte.Scanner ? "Scanners" : "Câmeras";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// Ícone Phosphor do aparelho: câmera ou scanner.
public sealed class TipoDeFonteParaIcone : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Icons.Ph.Glyph(value is TipoDeFonte.Scanner ? "printer" : "camera");

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// `!bool` (desabilita as opções durante uma operação).
public sealed class NegarBool : IValueConverter
{
    public static NegarBool Instancia { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// `true` quando o valor é nulo (parâmetro "nao" inverte: true quando NÃO é nulo).
public sealed class NuloParaBool : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        parameter as string == "nao" ? value is not null : value is null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
