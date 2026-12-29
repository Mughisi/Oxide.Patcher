using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Turns a true into a false and the other way round: for a control that is enabled while something is not read-only.
/// </summary>
[ValueConversion(typeof(bool), typeof(bool))]
internal sealed class InvertBoolConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}
