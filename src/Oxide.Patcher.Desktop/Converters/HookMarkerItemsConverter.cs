using System.Collections.Immutable;
using System.Globalization;
using System.Windows.Data;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Desktop.Controls;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The hooks that have a line in the decompiled code as the marks of the code view: the name of the hook, whether it is flagged (the mark then has the colour of
/// errors) or switched off, and the remark about its place when there is one.
/// </summary>
internal sealed class HookMarkerItemsConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is ImmutableArray<HookMarker> { IsDefault: false } markers
            ? markers.Select(static marker => new HookMarkerItem(marker.Line, TextOf(marker), marker.IsFlagged)).ToArray()
            : Array.Empty<HookMarkerItem>();

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private static string TextOf(HookMarker marker)
    {
        var name = marker.IsFlagged ? $"{marker.HookName} (flagged: not patched)" : marker.IsDisabled ? $"{marker.HookName} (switched off)" : marker.HookName;

        return marker.Placement.Reason is { } reason ? $"{name}: {reason}" : name;
    }
}
