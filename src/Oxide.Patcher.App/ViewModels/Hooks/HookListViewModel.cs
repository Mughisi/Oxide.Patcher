using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The hook list of an open project: one <see cref="HookListItemViewModel"/> per hook of <see cref="ProjectSession.Listing"/> (disabled hooks included), in its order,
/// filtered into <see cref="Items"/> by layer file, search text, kind and failure. A chain (the hooks of one method under one category) stays whole while any of its hooks
/// matches, so that it nests the same with and without a filter; the hooks that do not match are marked <see cref="HookListItemViewModel.IsFilteredOut"/>.
/// <para>
/// It follows the project, keeping the row (and the selection) of a hook that is still there. The list is flat: the view groups it, and <see cref="Groups"/> keeps which
/// groups are collapsed.
/// </para>
/// <para>
/// Not thread-safe: use it from the UI thread. Call <see cref="Dispose"/> when the editor closes.
/// </para>
/// </summary>
public sealed partial class HookListViewModel : ObservableObject, IDisposable
{
    private const string _allLayerFiles = "All layer files";

    private readonly ProjectSession _session;

    // Every hook of the resolved project in order, with or without the filter.
    private List<HookListItemViewModel> _rows = [];

    // The first row of each id (ids are unique in a resolved project; a project that breaks that still works, the duplicates just have no lookup).
    private Dictionary<HookId, HookListItemViewModel> _byId = [];

    private ResolvedProject? _resolved;
    private string _search = string.Empty;
    private bool _disposed;
    private LayerChoice[] _layerChoices = [];
    private LayerChoice _selectedLayer = new(null, _allLayerFiles);

    // The file of the selected choice (ProjectSession.LayerKeys), which may move to another position; null for every file.
    private object? _selectedFile;

    /// <summary>
    /// Creates the list of the project of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    public HookListViewModel(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        _session = session;
        UpdateLayerChoices();
        Rebuild(session.Listing);
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// The rows that match the filter and the rest of their chains, in project order. The collection is created once and updated in place, so a binding to it keeps working.
    /// </summary>
    public ObservableCollection<HookListItemViewModel> Items { get; } = [];

    /// <summary>
    /// Which groups of the view are collapsed; the same object for the life of the list.
    /// </summary>
    public HookGroupState Groups { get; } = new();

    /// <summary>
    /// What the layer filter offers: every layer file, then each file by its name (<see cref="ProjectSession.LayerFileNames"/>), in the order they are applied.
    /// </summary>
    public IReadOnlyList<LayerChoice> LayerChoices => _layerChoices;

    /// <summary>
    /// Shows only the hooks a layer file has, also those a later file overrides; the choice follows its file when the list is reordered. Null is ignored: a view hands that back while it takes new choices.
    /// </summary>
    public LayerChoice SelectedLayer
    {
        get => _selectedLayer;
        set
        {
            if (value is not null && SetProperty(ref _selectedLayer, value))
            {
                _selectedFile = value.LayerIndex is { } index && index < _session.LayerKeys.Length ? _session.LayerKeys[index] : null;
                SyncItems();
            }
        }
    }

    /// <summary>
    /// Whether there is anything to filter by layer file: the project has more than one.
    /// </summary>
    public bool ShowsLayerFilter => _layerChoices.Length > 2;

    /// <summary>
    /// The selected row; a row that disappears from the project is deselected, a row that is only filtered out stays selected.
    /// </summary>
    [ObservableProperty]
    public partial HookListItemViewModel? SelectedItem { get; set; }

    /// <summary>
    /// Shows the hooks whose hook name, name, type or method text contains this text (case-insensitive, surrounding spaces ignored); null or empty shows everything.
    /// </summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>
    /// Shows only hooks of one kind.
    /// </summary>
    [ObservableProperty]
    public partial HookKindFilter KindFilter { get; set; }

    /// <summary>
    /// Shows only the hooks that failed in the last patch run (see <see cref="SetFailedHooks"/>).
    /// </summary>
    [ObservableProperty]
    public partial bool FailedOnly { get; set; }

    /// <summary>
    /// How many hooks match the filter; the rows of <see cref="Items"/> shown only for their chain are not counted.
    /// </summary>
    [ObservableProperty]
    public partial int VisibleCount { get; private set; }

    /// <summary>
    /// How many hooks the list has: the hooks of the project, disabled ones included.
    /// </summary>
    [ObservableProperty]
    public partial int TotalCount { get; private set; }

    /// <summary>
    /// Marks the hooks that failed in the last patch run; every other row is marked as not failed. Rows are filtered again when <see cref="FailedOnly"/> is on.
    /// </summary>
    /// <param name="failed">The ids of the failed hooks.</param>
    /// <exception cref="ArgumentNullException"><paramref name="failed"/> is null.</exception>
    public void SetFailedHooks(IReadOnlySet<HookId> failed)
    {
        ArgumentNullException.ThrowIfNull(failed);

        foreach (var row in _rows)
        {
            row.Failed = failed.Contains(row.Id);
        }

        if (FailedOnly)
        {
            SyncItems();
        }
    }

    /// <summary>
    /// The row of a hook, whether or not the filter shows it.
    /// </summary>
    /// <param name="id">The hook.</param>
    /// <returns>The row, or null when the project has no such hook.</returns>
    public HookListItemViewModel? Find(HookId id) => _byId.GetValueOrDefault(id);

    /// <summary>
    /// Stops following the session. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _session.Changed -= OnSessionChanged;
        }
    }

    /// <summary>
    /// Expands the file group and the category group of a hook, so that its row is visible (the user asked to see that hook). A layer filter that hides it is reset.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <exception cref="ArgumentNullException"><paramref name="row"/> is null.</exception>
    public void Reveal(HookListItemViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        // A row that is on screen, matching or shown for its chain, leaves the filter as it is.
        if (_selectedLayer.LayerIndex is not null && !Items.Contains(row))
        {
            SelectedLayer = _layerChoices[0];
        }

        Groups.Reveal(row.FileKey, row.CategoryKey);
    }

    /// <summary>
    /// Collapses every file group (the groups of files the filter hides included); the categories keep their state.
    /// </summary>
    [RelayCommand]
    private void CollapseAll() => Groups.CollapseAll(_rows.Select(static row => row.FileKey).Distinct(StringComparer.Ordinal));

    /// <summary>
    /// Expands every group, the categories too.
    /// </summary>
    [RelayCommand]
    private void ExpandAll() => Groups.ExpandAll();

    partial void OnSelectedItemChanged(HookListItemViewModel? value)
    {
        if (value is not null)
        {
            Reveal(value);
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        _search = value?.Trim() ?? string.Empty;
        Groups.ForceExpanded = _search.Length > 0;
        SyncItems();
    }

    partial void OnKindFilterChanged(HookKindFilter value) => SyncItems();

    partial void OnFailedOnlyChanged(bool value) => SyncItems();

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        UpdateLayerChoices();
        var resolved = _session.Listing;
        if (ReferenceEquals(resolved, _resolved))
        {
            // Saved (or anything else that leaves the project as it is): the rows are saved now, and the layer files may have their names.
            ShowState();

            return;
        }

        var hooks = Flatten(resolved);
        if (!SameHooksInSameOrder(hooks))
        {
            Rebuild(resolved);

            return;
        }

        _resolved = resolved;
        var changed = false;
        for (var i = 0; i < hooks.Count; i++)
        {
            if (!hooks[i].Equals(_rows[i].Source))
            {
                _rows[i].Refresh(hooks[i]);
                changed = true;
            }
        }

        // A clone is under the category of its first hook, which may be the one that changed.
        changed |= ShowCategories();
        ShowState();
        if (changed)
        {
            LinkChains();
        }

        // An edit of a version that does not apply changes no row, but what a layer file has.
        if (changed || _selectedLayer.LayerIndex is not null)
        {
            SyncItems();
        }
    }

    private bool SameHooksInSameOrder(List<ResolvedHook> hooks)
    {
        if (hooks.Count != _rows.Count)
        {
            return false;
        }

        for (var i = 0; i < hooks.Count; i++)
        {
            if (hooks[i].Hook.Id != _rows[i].Id)
            {
                return false;
            }
        }

        return true;
    }

    private void Rebuild(ResolvedProject resolved)
    {
        _resolved = resolved;
        var pool = new Dictionary<HookId, HookListItemViewModel>();
        foreach (var row in _rows)
        {
            pool.TryAdd(row.Id, row);
        }

        var hooks = Flatten(resolved);
        var rows = new List<HookListItemViewModel>(hooks.Count);
        var byId = new Dictionary<HookId, HookListItemViewModel>(hooks.Count);
        foreach (var hook in hooks)
        {
            HookListItemViewModel row;
            if (pool.Remove(hook.Hook.Id, out var existing))
            {
                if (!hook.Equals(existing.Source))
                {
                    existing.Refresh(hook);
                }

                row = existing;
            }
            else
            {
                row = HookListItemViewModel.From(hook);
            }

            rows.Add(row);
            byId.TryAdd(row.Id, row);
        }

        _rows = rows;
        _byId = byId;
        TotalCount = rows.Count;
        var present = new HashSet<HookListItemViewModel>(rows);
        if (SelectedItem is { } selected && !present.Contains(selected))
        {
            SelectedItem = null;
        }

        // SyncItems needs Items to be a subsequence of the rows: drop the rows that are gone, and start over in the rare case that survivors changed their order.
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Items[i]))
            {
                Items.RemoveAt(i);
            }
        }

        var survivors = new HashSet<HookListItemViewModel>(Items);
        if (!rows.Where(survivors.Contains).SequenceEqual(Items))
        {
            Items.Clear();
        }

        _ = ShowCategories();
        ShowState();
        LinkChains();
        SyncItems();
    }

    private void UpdateLayerChoices()
    {
        LayerChoice[] choices = [new(null, _allLayerFiles), .. _session.LayerFileNames.Select(static (name, index) => new LayerChoice(index, name))];
        var previous = _selectedLayer.LayerIndex;
        var at = _selectedFile is null ? -1 : _session.LayerKeys.IndexOf(_selectedFile);
        int? chosen = at < 0 ? null : at;
        if (chosen == previous && choices.SequenceEqual(_layerChoices))
        {
            return;
        }

        // The first choice is every file, the files follow it in their order.
        _layerChoices = choices;
        _selectedLayer = choices[at + 1];
        OnPropertyChanged(nameof(LayerChoices));
        OnPropertyChanged(nameof(ShowsLayerFilter));
        OnPropertyChanged(nameof(SelectedLayer));

        // The chosen file is gone: everything shows again. A file that moved is filtered for once the rows are up to date.
        if (chosen is null && previous is not null)
        {
            _selectedFile = null;
            SyncItems();
        }
    }

    private void ShowState()
    {
        var files = _session.LayerFileNames;
        foreach (var row in _rows)
        {
            var layer = row.Source?.LayerIndex ?? -1;
            row.ShowState(layer >= 0 && layer < files.Length ? files[layer] : string.Empty, _session.IsSaved(row.Id));
        }
    }

    // Every row under the category of the first hook of its chain (its own when it is no clone); true when a row moved to another.
    private bool ShowCategories()
    {
        var first = _session.FirstHooks;
        var changed = false;
        foreach (var row in _rows)
        {
            if (row.Source is { } source)
            {
                changed |= row.ShowCategory(first.TryGetValue(row.Id, out var head) ? head.Category : source.Hook.Category);
            }
        }

        return changed;
    }

    // The hooks of one method, in the order of the list, which is the order they are applied in.
    private void LinkChains()
    {
        var chain = 0;
        foreach (var hooks in _rows.Where(static row => row.Source is not null).GroupBy(static row => MethodHooks.MethodOf(row.Source!.Hook)))
        {
            var rows = hooks.ToList();

            // One text for the whole method: a method may have many hooks.
            var toolTip = rows.Count > 1
                ? string.Create(CultureInfo.InvariantCulture, $"{rows.Count} hooks on this method, applied in this order: {string.Join(", ", rows.Select(static row => row.Name))}")
                : null;
            for (var position = 0; position < rows.Count; position++)
            {
                rows[position].Link(chain, position, rows.Count, toolTip);
            }

            chain++;
        }
    }

    // Which shown row hangs under which: a later hook of a method goes under the first one shown in its file and category.
    private static void Place(List<HookListItemViewModel> shown)
    {
        var heads = new Dictionary<(int Chain, string Category), HookListItemViewModel>();
        var counted = new HashSet<int>();
        foreach (var row in shown)
        {
            var key = (row.Chain, row.CategoryKey);
            if (!heads.TryGetValue(key, out var head))
            {
                heads.Add(key, head = row);
            }

            row.Place(head, counted.Add(row.Chain) && row.ChainCount > 1);
        }
    }

    // The hooks a layer file has, whether or not its version of them is the one that applies.
    private HashSet<HookId> IdsOf(int layer) =>
        [.. _session.Project.Layers[layer].Manifests.SelectMany(static manifest => manifest.Hooks).Select(ProjectSession.IdOf)];

    // The merge may know a hook of the file under another id (matched by name), which the two positions of the row tell.
    private static bool IsIn(HookListItemViewModel row, int layer, HashSet<HookId> ids) =>
        ids.Contains(row.Id) || (row.Source is { } source && (source.LayerIndex == layer || source.OverriddenLayerIndex == layer));

    private static List<ResolvedHook> Flatten(ResolvedProject resolved)
    {
        var hooks = new List<ResolvedHook>();
        foreach (var manifest in resolved.Manifests)
        {
            hooks.AddRange(manifest.Hooks);
        }

        return hooks;
    }

    /// <summary>
    /// Makes <see cref="Items"/> the rows that match and the rest of their chains, in project order, with one collection change per row that has to appear or disappear
    /// (nothing when nothing does). <see cref="Items"/> is always a subsequence of the rows, so one walk is enough.
    /// </summary>
    private void SyncItems()
    {
        var layer = _selectedLayer.LayerIndex;
        var ids = layer is { } index ? IdsOf(index) : null;
        var matched = _rows.Where(row => (ids is null || IsIn(row, layer!.Value, ids)) && Matches(row)).ToHashSet();
        var chains = matched.Select(static row => (row.Chain, row.CategoryKey)).ToHashSet();
        var shown = _rows.Where(row => chains.Contains((row.Chain, row.CategoryKey))).ToList();
        foreach (var row in _rows)
        {
            row.IsFilteredOut = !matched.Contains(row);
        }

        Groups.SetCounts(Count(matched));

        // Before the rows go in, so that they are sorted once.
        Place(shown);

        var next = 0;
        var position = 0;
        foreach (var row in _rows)
        {
            var show = next < shown.Count && ReferenceEquals(shown[next], row);
            if (show)
            {
                next++;
            }

            if (position < Items.Count && ReferenceEquals(Items[position], row))
            {
                if (show)
                {
                    position++;
                }
                else
                {
                    Items.RemoveAt(position);
                }
            }
            else if (show)
            {
                Items.Insert(position, row);
                position++;
            }
        }

        VisibleCount = matched.Count;
    }

    // How many of the rows each file group and each category group has.
    private static Dictionary<string, int> Count(HashSet<HookListItemViewModel> rows)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            counts[row.FileKey] = counts.GetValueOrDefault(row.FileKey) + 1;
            counts[row.CategoryKey] = counts.GetValueOrDefault(row.CategoryKey) + 1;
        }

        return counts;
    }

    private bool Matches(HookListItemViewModel row)
    {
        var kindMatches = KindFilter switch
        {
            HookKindFilter.All => true,
            HookKindFilter.Simple => row.Kind == HookKind.Simple,
            HookKindFilter.Modify => row.Kind == HookKind.Modify,
            HookKindFilter.InitializeOxide => row.Kind == HookKind.InitializeOxide,
            HookKindFilter.CSharp => row.Kind == HookKind.CSharp,
            _ => false,
        };
        if (!kindMatches || (FailedOnly && !row.Failed))
        {
            return false;
        }

        return _search.Length == 0
            || row.HookName.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Name.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.TypeName.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.MethodText.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }
}
