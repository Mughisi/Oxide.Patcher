using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// True when the number is 0: for a progress bar that has no step count yet (it is then indeterminate). Done with a converter, not a style, so that the bar keeps the theme's own style.
/// </summary>
[ValueConversion(typeof(int), typeof(bool))]
internal sealed class IsZeroConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is 0;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
