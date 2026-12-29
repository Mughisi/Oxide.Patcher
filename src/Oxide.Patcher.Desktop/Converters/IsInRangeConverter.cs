using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Whether a number (the first value) is in a range with both ends included (the second value, which may be null): for the rows of a selected statement.
/// </summary>
internal sealed class IsInRangeConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [int number, ValueTuple<int, int> range] && number >= range.Item1 && number <= range.Item2;

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
