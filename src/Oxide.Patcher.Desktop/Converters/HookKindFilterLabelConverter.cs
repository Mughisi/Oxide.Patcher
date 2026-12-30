using System.Globalization;
using System.Windows.Data;
using Oxide.Patcher.App.Models.Hooks;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The words of the kind filter of the hook list: <see cref="HookKindFilter.InitializeOxide"/> reads as two words, <see cref="HookKindFilter.CSharp"/> as C#.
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
        HookKindFilter.CSharp => "C#",
        _ => string.Empty,
    };

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
