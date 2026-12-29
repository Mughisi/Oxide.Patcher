using System.Globalization;
using System.Windows.Data;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The automation name of the header of a group of the hook list, from its title, the number of hooks in it and whether it is expanded:
/// <c>Assembly-CSharp.dll, 120 hooks, expanded</c>.
/// </summary>
internal sealed class GroupHeaderNameConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var title = values.Length > 0 ? values[0] as string ?? string.Empty : string.Empty;
        var count = values.Length > 1 && values[1] is int number ? number : 0;
        var expanded = values.Length > 2 && values[2] is true;

        return string.Create(CultureInfo.InvariantCulture, $"{title}, {count} {(count == 1 ? "hook" : "hooks")}, {(expanded ? "expanded" : "collapsed")}");
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
