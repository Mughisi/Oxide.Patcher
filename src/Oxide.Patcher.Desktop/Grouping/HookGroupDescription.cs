using System.ComponentModel;
using System.Globalization;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Grouping;

/// <summary>
/// Groups the rows of the hook list by file (the assembly) or, below that, by category, with <see cref="HookGroupName"/> as the name of each group.
/// </summary>
internal sealed class HookGroupDescription : GroupDescription
{
    private readonly HookGroupState _state;
    private readonly bool _byCategory;

    /// <summary>
    /// Creates the description of one level.
    /// </summary>
    /// <param name="state">The collapse state the group names carry.</param>
    /// <param name="byCategory">True for the categories, false for the files.</param>
    public HookGroupDescription(HookGroupState state, bool byCategory)
    {
        _state = state;
        _byCategory = byCategory;
        CustomSort = HookGroupComparer.Instance;
    }

    /// <inheritdoc />
    public override object GroupNameFromItem(object item, int level, CultureInfo culture)
    {
        var row = (HookListItemViewModel)item;

        return _byCategory
            ? new HookGroupName(row.CategoryKey, row.CategoryGroup, _state.GetEntry(row.CategoryKey))
            : new HookGroupName(row.FileKey, row.AssemblyName, _state.GetEntry(row.FileKey));
    }
}
