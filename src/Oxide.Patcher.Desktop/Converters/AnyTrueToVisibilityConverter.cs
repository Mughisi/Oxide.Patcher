using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Visible when any of the values is true: for an indication that several things turn on.
/// </summary>
internal sealed class AnyTrueToVisibilityConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Any(static value => value is true) ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
