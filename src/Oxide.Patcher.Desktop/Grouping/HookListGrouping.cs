using System.ComponentModel;
using System.Windows.Data;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Grouping;

/// <summary>
/// Sets a view of the hook list up as the tree file &gt; category &gt; hook.
/// </summary>
internal static class HookListGrouping
{
    /// <summary>
    /// Groups and sorts <paramref name="view"/> (the flat list stays as it is: this is all a property of the view). The shaping is live: a hook whose file, category or name
    /// changes moves to its place, a category that is new appears and one that is empty goes, without the list being rebuilt.
    /// </summary>
    /// <param name="view">The view of <see cref="HookListViewModel.Items"/>.</param>
    /// <param name="state">The collapse state the group names carry.</param>
    public static void Configure(ICollectionView view, HookGroupState state)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(state);

        using (view.DeferRefresh())
        {
            view.GroupDescriptions.Clear();
            view.GroupDescriptions.Add(new HookGroupDescription(state, byCategory: false));
            view.GroupDescriptions.Add(new HookGroupDescription(state, byCategory: true));
            if (view is ListCollectionView list)
            {
                list.CustomSort = HookRowComparer.Instance;
                if (list.CanChangeLiveSorting)
                {
                    list.LiveSortingProperties.Clear();
                    foreach (var property in new[] { nameof(HookListItemViewModel.AssemblyName), nameof(HookListItemViewModel.CategoryGroup), nameof(HookListItemViewModel.SortName), nameof(HookListItemViewModel.ChainPosition) })
                    {
                        list.LiveSortingProperties.Add(property);
                    }

                    list.IsLiveSorting = true;
                }

                if (list.CanChangeLiveGrouping)
                {
                    list.LiveGroupingProperties.Clear();
                    list.LiveGroupingProperties.Add(nameof(HookListItemViewModel.AssemblyName));
                    list.LiveGroupingProperties.Add(nameof(HookListItemViewModel.CategoryGroup));
                    list.IsLiveGrouping = true;
                }
            }
        }
    }
}
