using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// True is collapsed and false is visible: for what is hidden while something else is going on.
/// </summary>
[ValueConversion(typeof(bool), typeof(System.Windows.Visibility))]
internal sealed class BoolToCollapsedConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
