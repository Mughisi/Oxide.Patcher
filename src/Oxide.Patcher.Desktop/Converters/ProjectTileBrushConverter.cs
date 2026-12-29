using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Picks the colour of a card's tile from its name: the same name always gets the same colour. These are data colours that do not change with the theme.
/// </summary>
[ValueConversion(typeof(string), typeof(Brush))]
internal sealed class ProjectTileBrushConverter : IValueConverter
{
    private static readonly Brush[] _palette = [.. new[] { "#E0795A", "#5FB37E", "#E0B84F", "#6A9BE0", "#C4A7FF", "#5FD1C2" }.Select(static hex => Freeze(hex))];

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var name = (value as string) ?? string.Empty;
        var sum = 0;
        foreach (var letter in name)
        {
            sum += letter;
        }

        return _palette[sum % _palette.Length];
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();

        return brush;
    }
}
