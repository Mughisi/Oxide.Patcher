using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Visible when the first text says something and the second one does not say the same: for a remark that may be on the screen already.
/// </summary>
internal sealed class NewTextToVisibilityConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [string { Length: > 0 } text, var shown] && !Equals(text, shown) ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
