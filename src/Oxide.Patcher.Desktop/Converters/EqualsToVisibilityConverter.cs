using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Visible when the value is the converter parameter, collapsed otherwise. Used instead of a style with a data trigger, which would replace the theme's style of the control.
/// </summary>
[ValueConversion(typeof(object), typeof(System.Windows.Visibility))]
internal sealed class EqualsToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
