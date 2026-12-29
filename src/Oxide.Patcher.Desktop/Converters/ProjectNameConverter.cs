using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The project name for the chip of the editor's top bar, from the shell's <c>Title</c> (the name, followed by a star while there are unsaved changes) and <c>IsDirty</c>: the name without the star.
/// The session has no change notification for its name, the title has, so the chip follows the title.
/// </summary>
internal sealed class ProjectNameConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var title = values.Length > 0 ? values[0] as string ?? string.Empty : string.Empty;
        var dirty = values.Length > 1 && values[1] is true;

        return dirty && title.EndsWith('*') ? title[..^1] : title;
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
