using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The day of a date picker from the <c>yyyy-MM-dd</c> text the hook editor keeps, and back. A text that is no date leaves the picker as it is (what the user typed stays in its box, and the
/// editor's own error says what is wrong); a picker without a day gives an empty text, which the editor reports.
/// </summary>
[ValueConversion(typeof(string), typeof(DateTime?))]
internal sealed class IsoDateConverter : IValueConverter
{
    private const string _format = "yyyy-MM-dd";

    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text && DateTime.TryParseExact(text.Trim(), _format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : Binding.DoNothing;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTime date ? date.ToString(_format, CultureInfo.InvariantCulture) : string.Empty;
}
