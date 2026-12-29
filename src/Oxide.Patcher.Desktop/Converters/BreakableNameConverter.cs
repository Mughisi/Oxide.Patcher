using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// A dotted type name that may wrap behind its dots, so that a narrow column does not break it inside a word.
/// </summary>
[ValueConversion(typeof(string), typeof(string))]
internal sealed class BreakableNameConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        // A zero width space: a place where the line may break, with nothing to see.
        (value as string)?.Replace(".", ".\u200B", StringComparison.Ordinal);

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
