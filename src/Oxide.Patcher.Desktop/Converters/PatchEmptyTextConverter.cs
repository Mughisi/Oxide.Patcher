using System.Globalization;
using System.Windows;
using System.Windows.Data;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.Desktop.Commands;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// What a tab of the drawer says while it has nothing to show, from the run's state; the parameter is the <see cref="PatchDrawerTab"/>.
/// </summary>
[ValueConversion(typeof(PatchRunState), typeof(string))]
internal sealed class PatchEmptyTextConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is PatchRunState state && parameter is PatchDrawerTab tab ? PatchRunTexts.Empty(state, tab) : DependencyProperty.UnsetValue;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
