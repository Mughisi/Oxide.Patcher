using System.Globalization;
using System.Windows.Data;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The editor view-model of a tab's content, or null when the content is something else (a tab that has no editor): for the marker of a tab that has unapplied edits.
/// </summary>
[ValueConversion(typeof(object), typeof(HookEditorViewModel))]
internal sealed class HookEditorOnlyConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value as HookEditorViewModel;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
