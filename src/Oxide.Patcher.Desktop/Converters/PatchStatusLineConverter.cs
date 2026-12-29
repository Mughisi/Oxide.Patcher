using System.Globalization;
using System.Windows.Data;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The status bar's line about the last run, from its write mode, state, whether it wrote, how many patched assemblies, and how many the patch it took over from had written (in that order).
/// </summary>
internal sealed class PatchStatusLineConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [PatchWriteMode mode, PatchRunState state, bool wrote, int files, int earlier] ? PatchRunTexts.StatusLine(mode, state, wrote, files, earlier) : string.Empty;

    /// <inheritdoc />
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
