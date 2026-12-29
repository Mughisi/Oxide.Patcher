using System.Globalization;
using System.Windows.Data;
using Oxide.Patcher.App.Models.Hooks;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The words of the kind filter of the hook list: <see cref="HookKindFilter.InitializeOxide"/> reads as two words.
/// </summary>
[ValueConversion(typeof(HookKindFilter), typeof(string))]
internal sealed class HookKindFilterLabelConverter : IValueConverter
{
    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        HookKindFilter.All => "All kinds",
        HookKindFilter.Simple => "Simple",
        HookKindFilter.Modify => "Modify",
        HookKindFilter.InitializeOxide => "Initialize Oxide",
        _ => string.Empty,
    };

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
