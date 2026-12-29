using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The words of an enum value for a choice box: the name split at its capitals (<c>ExitWhenValidType</c> reads as "Exit when valid type"). A value that the engine has retired says so.
/// </summary>
[ValueConversion(typeof(Enum), typeof(string))]
internal sealed class EnumLabelConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Enum choice)
        {
            return string.Empty;
        }

        var name = choice.ToString();
        var words = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
            {
                _ = words.Append(' ');
                _ = words.Append(char.ToLower(name[i], CultureInfo.InvariantCulture));
            }
            else
            {
                _ = words.Append(name[i]);
            }
        }

        // The legacy name of a behaviour the patch engine no longer runs.
        return choice is Oxide.Patcher.Models.ReturnBehavior.ModifyRefArg ? words.ToString() + " (retired)" : words.ToString();
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
