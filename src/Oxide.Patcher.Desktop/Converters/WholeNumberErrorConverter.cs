using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The help text of a box for a whole number: the message while the box holds a value it cannot read (<c>Validation.HasError</c>), nothing otherwise.
/// </summary>
[ValueConversion(typeof(bool), typeof(string))]
internal sealed class WholeNumberErrorConverter : IValueConverter
{
    /// <summary>
    /// The message.
    /// </summary>
    public const string Message = "Enter a whole number";

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? Message : string.Empty;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
