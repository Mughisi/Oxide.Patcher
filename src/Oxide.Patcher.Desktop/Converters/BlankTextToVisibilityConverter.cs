using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// Visible or collapsed by whether a search text says something. Without a parameter it is visible while the text is blank; with <c>text</c> while it is not; with <c>empty</c> while there is not even
/// a space in it (the hint of a box).
/// </summary>
[ValueConversion(typeof(string), typeof(Visibility))]
internal sealed class BlankTextToVisibilityConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string ?? string.Empty;
        var visible = parameter switch
        {
            "text" => !string.IsNullOrWhiteSpace(text),
            "empty" => text.Length == 0,
            _ => string.IsNullOrWhiteSpace(text),
        };

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
