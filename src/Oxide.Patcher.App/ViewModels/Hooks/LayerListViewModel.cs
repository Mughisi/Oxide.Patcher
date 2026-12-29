using System.Collections.Immutable;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Layers;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The layer files of the project in the order they are applied, and what can be done with the list: move a file earlier or later, take one out of the project (the file stays
/// on disk), add an existing file and create a new one. Every change is one undoable edit and writes nothing; the next save writes the project.
/// </summary>
/// <remarks>
/// Not thread-safe: every member is used from the UI thread. The commands do not use <c>ConfigureAwait(false)</c>: after each await they use the session and must resume on the
/// caller's context. Call <see cref="Dispose"/> when the editor closes.
/// </remarks>
public sealed partial class LayerListViewModel : ObservableObject, IDisposable
{
    private const string _addTitle = "Add layer file";
    private const string _createTitle = "New layer file";
    private const string _removeTitle = "Remove layer file";
    private const string _moveTitle = "Move layer file";

    private static readonly IReadOnlyList<FileTypeFilter> _filters = [new("Oxide Patcher layer files", "*.opj")];

    private readonly ProjectSession _session;
    private readonly Func<string, Func<LayerStack, LayerStack>, bool> _applyEdit;
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _pickers;
    private bool _picking;
    private bool _disposed;

    /// <summary>
    /// Creates the list of the project of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit of the list and returns whether it changed anything: the shell's <see cref="EditorViewModel.ApplyLayerEdit"/>.</param>
    /// <param name="dialogs">Asks the questions and tells why a file cannot be used.</param>
    /// <param name="pickers">Asks for the files to add and to create.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public LayerListViewModel(ProjectSession session, Func<string, Func<LayerStack, LayerStack>, bool> applyEdit, IDialogService dialogs, IFilePickerService pickers)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(applyEdit);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(pickers);

        _session = session;
        _applyEdit = applyEdit;
        _dialogs = dialogs;
        _pickers = pickers;
        Rows = ReadRows();
        LockedReason = session.LayersLockedReason;
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// Says what a change of the list did, in one line (the shell shows it as its notice); null says nothing.
    /// </summary>
    public Action<string>? Announce { get; init; }

    /// <summary>
    /// Applies what is typed in the open editors, before a file is moved or removed, and returns the titles of the hook tabs whose text that change would still lose:
    /// those with a value that cannot be applied, whose hook would then come from another file or be gone. Null does neither.
    /// </summary>
    public Func<Func<LayerStack, LayerStack>, IReadOnlyList<string>>? BeforeChange { get; init; }

    /// <summary>
    /// The layer files, the one applied first on top.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<LayerRow> Rows { get; private set; }

    /// <summary>
    /// Why the list cannot change, in words for the user (<see cref="ProjectSession.LayersLockedReason"/>); null when it can.
    /// </summary>
    [ObservableProperty]
    public partial string? LockedReason { get; private set; }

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

    private bool CanChange() => !_disposed && LockedReason is null;

    // A row of an earlier state of the list is not acted on.
    private bool CanMoveUp(LayerRow? row) => CanChange() && row is { Number: > 1 } && Rows.Contains(row);

    private bool CanMoveDown(LayerRow? row) => CanChange() && row is not null && row.Number < Rows.Length && Rows.Contains(row);

    private bool CanRemove(LayerRow? row) => CanChange() && row is not null && Rows.Length > 1 && Rows.Contains(row);

    private bool CanPick() => CanChange() && !_picking;

    /// <summary>
    /// Applies the file of <paramref name="row"/> before the one above it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private async Task MoveUpAsync(LayerRow? row)
    {
        if (row is not null && CanMoveUp(row))
        {
            await MoveAsync(row, -1, "before");
        }
    }

    /// <summary>
    /// Applies the file of <paramref name="row"/> after the one below it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private async Task MoveDownAsync(LayerRow? row)
    {
        if (row is not null && CanMoveDown(row))
        {
            await MoveAsync(row, 1, "after");
        }
    }

    // It asks only when a tab would lose what is typed in it. What it says afterwards names the hooks whose index now counts another body.
    private async Task MoveAsync(LayerRow row, int by, string where)
    {
        var from = row.Number - 1;
        var other = Rows[from + by].FileName;
        LayerStack Edit(LayerStack stack) => stack.Move(from, from + by);

        // Taken before the typed text is applied, so that a hook it moves is in what is said.
        var before = _session.Resolved;
        var lost = LostText(Edit);
        if (lost.Count > 0 && !await _dialogs.ConfirmDetailsAsync(_moveTitle, $"Move {row.FileName} {where} {other}?", lost, "Move", "Cancel"))
        {
            return;
        }

        // The question took time: the list may have changed.
        if (CanChange() && Rows.Contains(row) && _applyEdit(_moveTitle, Edit))
        {
            var warning = IndexShifts.Warning(before, _session.Resolved);
            Announce?.Invoke($"{row.FileName} is now applied {where} {other}{(warning is null ? string.Empty : " · " + warning)}");
        }
    }

    private List<string> LostText(Func<LayerStack, LayerStack> edit) =>
        [.. (BeforeChange?.Invoke(edit) ?? []).Select(static title => $"The open tab of '{title}' holds a value that can't be applied yet. It will be lost.")];

    /// <summary>
    /// Takes the file of <paramref name="row"/> out of the project; the file stays on disk. It asks first when that loses something (hooks of other files build on hooks only
    /// this file has, it has changes that no save has written, or an open tab of one of its hooks holds a value that cannot be applied) or shifts what the index of a later hook counts.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync(LayerRow? row)
    {
        if (row is null || !CanRemove(row))
        {
            return;
        }

        var index = row.Number - 1;

        // First the typed text: applied, it is one of the changes the file would lose.
        var lost = LostText(stack => stack.Remove(index));
        var losses = WhatRemovingLoses(index);
        losses.AddRange(lost);
        var onDisk = File.Exists(row.Path);
        var stays = onDisk ? " The file itself stays on disk." : string.Empty;
        if (losses.Count > 0 && !await _dialogs.ConfirmDetailsAsync(_removeTitle, $"Remove {row.FileName} from the project?{stays}", losses, "Remove", "Cancel"))
        {
            return;
        }

        // The question took time: the list may have changed.
        if (CanRemove(row) && _applyEdit(_removeTitle, stack => stack.Remove(index)))
        {
            Announce?.Invoke($"{row.FileName} was removed from the project.{(onDisk ? " The file stays on disk." : string.Empty)}");
        }
    }

    /// <summary>
    /// Asks for a layer file and adds it at the end of the list; it asks before a file joins that a save would change in a way the user may not expect.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPick), AllowConcurrentExecutions = true)]
    private Task AddAsync() => PickAsync(async () =>
    {
        if (await _pickers.PickOpenFileAsync(_addTitle, _filters) is not { } path || _disposed)
        {
            return;
        }

        var name = Path.GetFileName(path);
        var check = await _session.ReadLayerFileAsync(path, CancellationToken.None);
        if (check.Layer is not { } layer)
        {
            await _dialogs.ShowErrorAsync(_addTitle, check.Problem ?? $"{name} does not exist. Use {_createTitle} to create it.");

            return;
        }

        if (check.IsOldFormat
            && !await _dialogs.ConfirmAsync(
                _addTitle,
                $"{name} is in the old format. Saving the project rewrites it in the new format, which the old patcher cannot read; the previous file is kept once as .bak. Add it?",
                "Add",
                "Cancel",
                ConfirmDefault.Cancel))
        {
            return;
        }

        if (!check.Skipped.IsEmpty
            && !await _dialogs.ConfirmDetailsAsync(
                _addTitle,
                $"Part of {name} could not be read, and saving the project takes it out of the file. Add it anyway?",
                check.Skipped,
                "Add",
                "Cancel"))
        {
            return;
        }

        _ = _applyEdit(_addTitle, stack => stack.Add(layer, check.StoredPath));
    });

    /// <summary>
    /// Asks for the name of a new layer file and adds it, empty, at the end of the list; the next save writes it. A file that exists is not taken.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPick), AllowConcurrentExecutions = true)]
    private Task CreateAsync() => PickAsync(async () =>
    {
        if (await _pickers.PickSaveFileAsync(_createTitle, "custom.opj", _filters) is not { } picked || _disposed)
        {
            return;
        }

        var path = Path.HasExtension(picked) ? picked : picked + ".opj";
        var check = await _session.ReadLayerFileAsync(path, CancellationToken.None);
        if (check.Layer is not null || check.Problem is not null)
        {
            await _dialogs.ShowErrorAsync(_createTitle, check.Problem ?? $"{Path.GetFileName(path)} already exists. Use {_addTitle} to use it.");

            return;
        }

        var layer = new Oxide.Patcher.Models.Layer(Path.GetFileNameWithoutExtension(path), Oxide.Patcher.Models.LayerRole.Custom, false, null, []);
        if (_applyEdit(_createTitle, stack => stack.Add(layer, check.StoredPath)))
        {
            Announce?.Invoke($"{Path.GetFileName(path)} is written when the project is saved");
        }
    });

    // One picker (and its questions) at a time.
    private async Task PickAsync(Func<Task> pick)
    {
        if (!CanPick())
        {
            return;
        }

        SetPicking(true);
        try
        {
            await pick();
        }
        finally
        {
            SetPicking(false);
        }
    }

    private void SetPicking(bool value)
    {
        _picking = value;
        AddCommand.NotifyCanExecuteChanged();
        CreateCommand.NotifyCanExecuteChanged();
    }

    // What the project no longer has once the layer at the position is out of it, and which hooks then count another body, one line each.
    private List<string> WhatRemovingLoses(int index)
    {
        var layers = _session.Project.Layers;
        var name = Rows[index].FileName;
        var without = new LayerMerger().MergeIncludingDisabled(_session.Project with { Layers = layers.RemoveAt(index) });
        var losses = new List<string>();
        foreach (var manifest in without.Manifests)
        {
            var now = manifest.Hooks.Select(static resolved => resolved.Hook.Name).ToHashSet(StringComparer.Ordinal);
            var before = _session.Listing.Manifests
                .Where(had => string.Equals(had.AssemblyName, manifest.AssemblyName, StringComparison.OrdinalIgnoreCase))
                .SelectMany(static had => had.Hooks)
                .Select(static resolved => resolved.Hook.Name)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var clone in manifest.Hooks)
            {
                if (clone.Hook.BaseHookName is { } baseName && !now.Contains(baseName) && before.Contains(baseName))
                {
                    // The merge without the layer counts the layers above it one lower.
                    var file = Rows[clone.LayerIndex < index ? clone.LayerIndex : clone.LayerIndex + 1].FileName;
                    losses.Add($"{clone.Hook.Name} in {file} builds on {baseName}, which only {name} has. It is then applied on its own.");
                }
            }
        }

        if (_session.HasUnsavedChanges(index))
        {
            var file = File.Exists(Rows[index].Path) ? ": the file stays as it was last saved" : string.Empty;
            losses.Add($"{name} has changes that are not saved. They will be lost{file}.");
        }

        if (IndexShifts.Warning(_session.Resolved, new LayerMerger().Merge(_session.Project with { Layers = layers.RemoveAt(index) })) is { } warning)
        {
            losses.Add(warning);
        }

        return losses;
    }

    private ImmutableArray<LayerRow> ReadRows()
    {
        var names = _session.LayerFileNames;
        var paths = _session.Layers.Paths;
        var hooks = _session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).ToList();
        var rows = ImmutableArray.CreateBuilder<LayerRow>(names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var ids = _session.Project.Layers[i].Manifests.SelectMany(static manifest => manifest.Hooks).Select(ProjectSession.IdOf).ToHashSet();
            var overriding = hooks.Count(hook => hook.LayerIndex == i && hook.OverriddenLayerIndex is not null);

            // A later version of a hook of this file: it has its id, or it was matched to it by name and says which layer it overrides.
            var overridden = hooks.Count(hook => hook.LayerIndex > i && (ids.Contains(hook.Hook.Id) || hook.OverriddenLayerIndex == i));
            var summary = string.Create(CultureInfo.InvariantCulture, $"{ids.Count} {(ids.Count == 1 ? "hook" : "hooks")}");
            if (overriding > 0)
            {
                summary += string.Create(CultureInfo.InvariantCulture, $", {overriding} overriding an earlier file");
            }

            if (overridden > 0)
            {
                summary += string.Create(CultureInfo.InvariantCulture, $", {overridden} overridden by a later file");
            }

            rows.Add(new LayerRow(i + 1, names[i], summary, paths[i] is { } path ? _session.ResolveFolder(path) : string.Empty));
        }

        return rows.MoveToImmutable();
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        LockedReason = _session.LayersLockedReason;

        // Unchanged rows stay, so that a save does not rebuild the card under the keyboard focus.
        var rows = ReadRows();
        if (!rows.SequenceEqual(Rows))
        {
            Rows = rows;
        }

        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        AddCommand.NotifyCanExecuteChanged();
        CreateCommand.NotifyCanExecuteChanged();
    }
}
