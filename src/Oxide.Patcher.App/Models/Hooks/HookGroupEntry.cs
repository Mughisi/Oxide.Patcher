using CommunityToolkit.Mvvm.ComponentModel;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One group's state as an observable object: what the header of the group binds to.
/// </summary>
public sealed class HookGroupEntry : ObservableObject
{
    private readonly HookGroupState _state;

    internal HookGroupEntry(HookGroupState state, string key)
    {
        _state = state;
        Key = key;
    }

    /// <summary>
    /// The key path of the group.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// How many hooks of the group match the filter of the list; the hooks shown only for their chain are not counted.
    /// </summary>
    public int Count => _state.CountOf(Key);

    /// <summary>
    /// Whether the group is shown expanded; setting it collapses or expands the group (ignored while a search forces every group open).
    /// </summary>
    public bool IsExpanded
    {
        get => !_state.IsCollapsed(Key);
        set
        {
            if (value != IsExpanded)
            {
                _state.SetFromEntry(Key, !value);

                // A change that was ignored (a search forces every group open) puts the binding back to what is shown.
                if (value != IsExpanded)
                {
                    OnPropertyChanged();
                }
            }
        }
    }

    internal void Refresh() => OnPropertyChanged(nameof(IsExpanded));

    internal void RefreshCount() => OnPropertyChanged(nameof(Count));
}
