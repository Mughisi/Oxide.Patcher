using System.Windows.Data;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Grouping;

/// <summary>
/// Orders the groups of one level by title, ignoring case, with the group of the hooks that have no category last. The sort of the rows alone does not place a group that appears after
/// the first sort (a category a hook was just moved to), so the group descriptions carry this comparer as well.
/// </summary>
internal sealed class HookGroupComparer : System.Collections.IComparer
{
    /// <summary>
    /// The one instance.
    /// </summary>
    public static readonly HookGroupComparer Instance = new();

    /// <inheritdoc />
    public int Compare(object? x, object? y)
    {
        var a = ((HookGroupName)((CollectionViewGroup)x!).Name).Title;
        var b = ((HookGroupName)((CollectionViewGroup)y!).Name).Title;
        var result = IsNone(a).CompareTo(IsNone(b));

        return result != 0 ? result : StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    private static bool IsNone(string title) => string.Equals(title, HookListItemViewModel.NoCategory, StringComparison.Ordinal);
}
