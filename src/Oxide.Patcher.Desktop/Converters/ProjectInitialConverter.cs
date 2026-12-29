using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Turns a project name into the letter of its tile on a card: its first character in upper case, or <c>?</c> for an empty name.
/// </summary>
[ValueConversion(typeof(string), typeof(string))]
internal sealed class ProjectInitialConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var name = (value as string)?.Trim();

        return string.IsNullOrEmpty(name) ? "?" : StringInfo.GetNextTextElement(name).ToUpper(culture);
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
