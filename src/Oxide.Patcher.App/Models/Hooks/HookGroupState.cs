using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// Which groups of the hook list are collapsed. The groups are file (the assembly) &gt; category, known by <see cref="FileKey"/> and <see cref="CategoryKey"/>.
/// <para>
/// The state outlives refreshes of the list and is not saved between runs. While <see cref="ForceExpanded"/> is on (a search) every group counts as expanded.
/// Not thread-safe: use it from the UI thread.
/// </para>
/// </summary>
public sealed class HookGroupState
{
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HookGroupEntry> _entries = new(StringComparer.Ordinal);
    private Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private bool _forceExpanded;

    /// <summary>
    /// When true every group is shown expanded (the kept state is not touched and comes back when this is false again).
    /// </summary>
    public bool ForceExpanded
    {
        get => _forceExpanded;
        set
        {
            if (_forceExpanded != value)
            {
                _forceExpanded = value;
                RefreshEntries();
            }
        }
    }

    /// <summary>
    /// The key of a file group.
    /// </summary>
    /// <param name="assemblyName">The assembly the hooks target.</param>
    /// <returns>The key path.</returns>
    public static string FileKey(string assemblyName) => assemblyName;

    /// <summary>
    /// The key of a category group inside a file.
    /// </summary>
    /// <param name="assemblyName">The assembly the hooks target.</param>
    /// <param name="category">The category as the list shows it (see <see cref="HookListItemViewModel.CategoryGroup"/>).</param>
    /// <returns>The key path.</returns>
    public static string CategoryKey(string assemblyName, string category) => assemblyName + "|" + category;

    /// <summary>
    /// Whether a group is collapsed right now; always false while <see cref="ForceExpanded"/> is on.
    /// </summary>
    /// <param name="key">The key path of the group.</param>
    /// <returns>True when the group is shown collapsed.</returns>
    public bool IsCollapsed(string key) => !_forceExpanded && _collapsed.Contains(key);

    /// <summary>
    /// Collapses a group that is expanded and expands one that is collapsed. Does nothing while <see cref="ForceExpanded"/> is on (every group is open then).
    /// </summary>
    /// <param name="key">The key path of the group.</param>
    public void Toggle(string key)
    {
        if (!_forceExpanded)
        {
            Set(key, !_collapsed.Contains(key));
        }
    }

    /// <summary>
    /// Expands the given groups (the groups that contain a hook the user asked to see).
    /// </summary>
    /// <param name="keys">The key paths.</param>
    public void Reveal(params string[] keys)
    {
        foreach (var key in keys)
        {
            Set(key, false);
        }
    }

    /// <summary>
    /// Collapses the given file groups, and leaves every other key as it is.
    /// </summary>
    /// <param name="fileKeys">The key paths of the files.</param>
    public void CollapseAll(IEnumerable<string> fileKeys)
    {
        ArgumentNullException.ThrowIfNull(fileKeys);

        foreach (var key in fileKeys)
        {
            Set(key, true);
        }
    }

    /// <summary>
    /// Expands every group, the categories too.
    /// </summary>
    public void ExpandAll()
    {
        _collapsed.Clear();
        RefreshEntries();
    }

    /// <summary>
    /// The observable view of one group's state, for a header to bind to; the same instance for the same key.
    /// </summary>
    /// <param name="key">The key path of the group.</param>
    /// <returns>The entry.</returns>
    public HookGroupEntry GetEntry(string key)
    {
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new HookGroupEntry(this, key);
            _entries[key] = entry;
        }

        return entry;
    }

    /// <summary>
    /// Takes how many hooks of each group match the filter of the list; a group that is not named has none.
    /// </summary>
    internal void SetCounts(Dictionary<string, int> counts)
    {
        var previous = _counts;
        _counts = counts;
        foreach (var (key, entry) in _entries)
        {
            if (previous.GetValueOrDefault(key) != counts.GetValueOrDefault(key))
            {
                entry.RefreshCount();
            }
        }
    }

    /// <summary>
    /// How many hooks of a group match the filter of the list.
    /// </summary>
    internal int CountOf(string key) => _counts.GetValueOrDefault(key);

    private void Set(string key, bool collapsed)
    {
        var changed = collapsed ? _collapsed.Add(key) : _collapsed.Remove(key);
        if (changed && _entries.TryGetValue(key, out var entry))
        {
            entry.Refresh();
        }
    }

    private void RefreshEntries()
    {
        foreach (var entry in _entries.Values)
        {
            entry.Refresh();
        }
    }

    /// <summary>
    /// Sets the kept state of a key from an entry (the user clicked its header).
    /// </summary>
    internal void SetFromEntry(string key, bool collapsed)
    {
        if (!_forceExpanded)
        {
            Set(key, collapsed);
        }
    }
}
