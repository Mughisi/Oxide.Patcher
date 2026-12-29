using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Grouping;

/// <summary>
/// Orders the rows file by file, category by category (the hooks without one last in their file), then method by method: the hooks of one method stay together in the order they are
/// applied, placed by the unique name of the first of them (<see cref="HookListItemViewModel.SortName"/>), ignoring case. As the sort of the view it
/// also orders the groups, which come in the order their first row has.
/// </summary>
internal sealed class HookRowComparer : System.Collections.IComparer
{
    /// <summary>
    /// The one instance.
    /// </summary>
    public static readonly HookRowComparer Instance = new();

    /// <inheritdoc />
    public int Compare(object? x, object? y)
    {
        var a = (HookListItemViewModel)x!;
        var b = (HookListItemViewModel)y!;
        var result = StringComparer.OrdinalIgnoreCase.Compare(a.AssemblyName, b.AssemblyName);
        if (result == 0)
        {
            result = IsNone(a).CompareTo(IsNone(b));
        }

        if (result == 0)
        {
            result = StringComparer.OrdinalIgnoreCase.Compare(a.CategoryGroup, b.CategoryGroup);
        }

        if (result == 0)
        {
            result = StringComparer.OrdinalIgnoreCase.Compare(a.SortName, b.SortName);
        }

        // Names that differ only in case belong to two methods.
        if (result == 0)
        {
            result = StringComparer.Ordinal.Compare(a.SortName, b.SortName);
        }

        return result != 0 ? result : a.ChainPosition.CompareTo(b.ChainPosition);
    }

    private static bool IsNone(HookListItemViewModel row) => string.Equals(row.CategoryGroup, HookListItemViewModel.NoCategory, StringComparison.Ordinal);
}
