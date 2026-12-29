using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The line that joins a later hook of a method to the first one, from the row, its list and whatever says that the rows around it may have changed (the values after the first two are
/// only watched). Both reach up out of the row: under the first hook to the bottom of its badge, under another later one to where that row's line turns off, so several share one line.
/// </summary>
internal sealed class ElbowLineConverter : IMultiValueConverter
{
    private static readonly Geometry _underHead = Line("-4");
    private static readonly Geometry _underLater = Line("-15.5");

    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        // The row above is the one before this one in the view: the list filters and sorts, and a later hook follows the hooks of its method.
        var index = values is [HookListItemViewModel row, ItemsControl list, ..] ? list.Items.IndexOf(row) : -1;

        return index > 0 && ((ItemsControl)values[1]!).Items[index - 1] is HookListItemViewModel { IsNested: true } ? _underLater : _underHead;
    }

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private static Geometry Line(string top)
    {
        var line = Geometry.Parse("M0.5," + top + " L0.5,8.5 Q0.5,12.5 4.5,12.5 L8.5,12.5");
        line.Freeze();

        return line;
    }
}
