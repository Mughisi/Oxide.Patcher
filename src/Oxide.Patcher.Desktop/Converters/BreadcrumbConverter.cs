using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The parts of the breadcrumb as one line: assembly, type and method with a chevron between them.
/// </summary>
[ValueConversion(typeof(IReadOnlyList<string>), typeof(string))]
internal sealed class BreadcrumbConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IReadOnlyList<string> parts ? string.Join(" › ", parts) : string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
