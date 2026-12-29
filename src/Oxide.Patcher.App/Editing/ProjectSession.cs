using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// An open project: the current <see cref="Oxide.Patcher.Models.Project"/>, its undo/redo history and the operations that write it to disk. Contents are edited with
/// <see cref="Apply(string, Func{Project, Project})"/> and the list of layer files with <see cref="ApplyLayers"/>.
/// <para>
/// Not thread-safe: call it from the UI thread, on which <see cref="Changed"/> is raised.
/// </para>
/// <para>
/// It never writes v2 into a legacy <c>.opj</c> opened on its own, never deletes a layer file, and overwrites a layer file it did not load or read only when told to.
/// </para>
/// </summary>
public sealed class ProjectSession
{
    /// <summary>
    /// How many edits can be undone; the oldest is dropped when more are applied.
    /// </summary>
    public const int MaxUndoDepth = 100;

    private const string _projectExtension = ProjectFile.Extension;

    private static readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer _pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly List<HistoryEntry> _undo = [];
    private readonly List<HistoryEntry> _redo = [];

    // By full path. What each layer file this session loaded or read holds that is not in memory, and which of them it has written since (they hold it no more).
    private readonly Dictionary<string, ImmutableArray<Diagnostic>> _unread = new(_pathComparer);
    private readonly HashSet<string> _rewritten = new(_pathComparer);

    // Every file that has been a layer file of this session, in the list or taken out of it: an export never replaces one.
    private readonly HashSet<string> _ownFiles = new(_pathComparer);

    // The layers that ReadLayerFileAsync returned, and where each was read from.
    private readonly ConditionalWeakTable<Layer, FileRead> _reads = [];
    private ProjectDocument _document;
    private Project _current;
    private Project _saved;

    // The file of each layer of _current and of _saved, by position. The history shares these objects, so that a path a save gives or rewrites is right in every state.
    private ImmutableArray<LayerFile> _files;
    private ImmutableArray<LayerFile> _savedFiles;
    private bool _entriesWritten;
    private ResolvedProject? _resolved;
    private ResolvedProject? _listing;
    private Dictionary<HookId, HookDefinition>? _firstHooks;
    private bool? _dirty;
    private ImmutableArray<string>? _layerFileNames;
    private HashSet<HookId>? _unsaved;
    private string _filePath;
    private bool _openedAsLayerOnly;

    // The full path of a .opj that was opened on its own: whatever else happens, v2 is never written there.
    private readonly string? _protectedOpjPath;

    private ProjectSession(ProjectDocument document, Project project, string filePath, bool openedAsLayerOnly)
    {
        _document = document;
        _current = project;
        _saved = project;
        _filePath = filePath;
        _openedAsLayerOnly = openedAsLayerOnly;
        _protectedOpjPath = openedAsLayerOnly ? filePath : null;
        LoadDiagnostics = document.Diagnostics.IsDefault ? [] : document.Diagnostics;
        _files = FilesAsLoaded(document, project.Layers);
        _savedFiles = _files;
    }

    /// <summary>
    /// Test seam: invoked right after Core has written the files of a save, before the session commits.
    /// </summary>
    internal Action? AfterCoreSaveForTests { get; set; }

    /// <summary>
    /// Raised after every change of the session, on the thread that made it.
    /// </summary>
    public event EventHandler<SessionChange>? Changed;

    /// <summary>
    /// The full path of the file the project was opened from or last saved to: a <c>.opproj</c>, or the <c>.opj</c> for a session that is still
    /// <see cref="OpenedAsLayerOnly"/> (which <see cref="SaveAsync(CancellationToken)"/> never writes).
    /// </summary>
    public string? FilePath => _filePath;

    /// <summary>
    /// The project name, or the file name when the project has none.
    /// </summary>
    public string DisplayName => string.IsNullOrWhiteSpace(_current.Name) ? Path.GetFileNameWithoutExtension(_filePath) : _current.Name;

    /// <summary>
    /// The context fingerprints waiting to be written: a save gives each hook that has none the one held for its place (<see cref="HookContexts.Apply(Project)"/>).
    /// Recording one changes nothing of the project: it does not make the session dirty.
    /// </summary>
    public HookContexts Contexts { get; } = new();

    /// <summary>
    /// The current project.
    /// </summary>
    public Project Project => _current;

    /// <summary>
    /// The current project with its layers merged; computed on first use after each change and cached until the next one.
    /// </summary>
    public ResolvedProject Resolved => _resolved ??= new LayerMerger().Merge(_current);

    /// <summary>
    /// The current project merged like <see cref="Resolved"/> but with the disabled hooks kept, for the hook list; cached until the next change.
    /// <b>For listing only: never patch or export this.</b>
    /// </summary>
    public ResolvedProject Listing => _listing ??= new LayerMerger().MergeIncludingDisabled(_current);

    /// <summary>
    /// The first hook of the clone chain of every hook that builds on another, by the id of the clone (<see cref="CloneCategories.FirstHooks"/> of <see cref="Listing"/>).
    /// </summary>
    internal IReadOnlyDictionary<HookId, HookDefinition> FirstHooks => _firstHooks ??= CloneCategories.FirstHooks(Listing);

    /// <summary>
    /// How many clones were given the category of their first hook as the project was opened; zero when they all had it. It was done as one edit: the session is dirty and the edit can be
    /// undone.
    /// </summary>
    public int CloneCategoriesAligned { get; private set; }

    /// <summary>
    /// What the loader reported when the project was opened (warnings such as a missing game folder, and problems with single layers).
    /// </summary>
    public ImmutableArray<Diagnostic> LoadDiagnostics { get; }

    /// <summary>
    /// What a save would take out of the files because the loader skipped it: entries of the project file and of the layer files that are written. It follows the list of layer
    /// files, and what a save has written is no longer listed.
    /// </summary>
    public ImmutableArray<Diagnostic> LostBySaving
    {
        get
        {
            var skipped = _entriesWritten ? [] : _document.SkippedEntries;
            var full = FullPaths();
            var inLayers = Enumerable.Range(0, _current.Layers.Length)
                .Where(i => (_files[i].Path is null || !_current.Layers[i].ReadOnly) && !_rewritten.Contains(full[i]))
                .SelectMany(i => _unread.GetValueOrDefault(full[i], []));

            return [.. skipped.Concat(inLayers.Except(skipped))];
        }
    }

    /// <summary>
    /// What is in the files of the project but not in memory, for an export to say: the findings of the load that are not about a layer file, and those of the layer files that are
    /// in the list now.
    /// </summary>
    internal ImmutableArray<Diagnostic> MissingFromProject
    {
        get
        {
            var ofProject = LoadDiagnostics.Where(d => LoadProblems.MeansSomethingIsMissing(d) && (d.Source is null || !_unread.ContainsKey(d.Source)));
            var ofLayers = FullPaths().SelectMany(full => _unread.GetValueOrDefault(full, []));

            return [.. ofProject.Concat(ofLayers.Distinct())];
        }
    }

    /// <summary>
    /// Whether the current project, or the list of its layer files, differs (by value) from the last saved or loaded one; undoing back to it, or editing back to an equal value, makes it false.
    /// </summary>
    public bool IsDirty => _dirty ??= !HaveSamePaths(_files, _savedFiles) || (!ReferenceEquals(_current, _saved) && !_current.Equals(_saved));

    /// <summary>
    /// The file name of each layer file, parallel to <see cref="Oxide.Patcher.Models.Project.Layers"/>: the name of the file it was loaded from or saved to, and for a layer that has none yet the name a save
    /// would give it next to the project file. Files of one name in different folders have as much of their folder in front as tells them apart (<c>a/custom.opj</c>, <c>b/custom.opj</c>).
    /// </summary>
    public ImmutableArray<string> LayerFileNames => _layerFileNames ??= NameLayerFiles();

    /// <summary>
    /// Whether the hook <paramref name="id"/> is as it is in the saved project: every layer file has the same versions of it, or none, in both. A hook neither project has is saved.
    /// </summary>
    /// <param name="id">The hook.</param>
    /// <returns>False while the hook has a change that no save has written.</returns>
    public bool IsSaved(HookId id) => !(_unsaved ??= FindUnsavedHooks()).Contains(id);

    /// <summary>
    /// Whether the hook <paramref name="id"/> was added and not saved yet: neither the saved project nor any layer file in the list has it.
    /// </summary>
    /// <param name="id">The hook.</param>
    /// <returns>False for a hook that a file has, changed or not.</returns>
    internal bool IsNew(HookId id) => !_saved.Layers.Concat(_files.Select(static file => file.OnDisk).OfType<Layer>()).Any(layer => Holds(layer, id));

    private static bool Holds(Layer layer, HookId id) => layer.Manifests.Any(manifest => manifest.Hooks.Any(hook => IdOf(hook) == id));

    /// <summary>
    /// Whether the layer at <paramref name="index"/> holds something its file does not: what was changed since the file was loaded, read or saved, hooks that were deleted
    /// included, and everything of a layer whose file is not made yet. Taking such a layer out of the list leaves those changes unwritten.
    /// </summary>
    /// <param name="index">The position in <see cref="Oxide.Patcher.Models.Project.Layers"/>.</param>
    /// <returns>False when the file has all of it.</returns>
    internal bool HasUnsavedChanges(int index)
    {
        var layer = _current.Layers[index];

        return _files[index].OnDisk is { } held
            ? !held.Equals(layer)
            : layer.Manifests.Any(static manifest => manifest.Hooks.Length > 0 || manifest.Modifiers.Length > 0 || manifest.Fields.Length > 0);
    }

    /// <summary>
    /// The layers of the current project with the path of each, in the order they apply.
    /// </summary>
    public LayerStack Layers => new(_current.Layers, [.. _files.Select(static file => file.Path)]);

    /// <summary>
    /// One object for the file of each layer, parallel to <see cref="Oxide.Patcher.Models.Project.Layers"/>: it goes with its file when the list is reordered, undone or redone, so that a choice
    /// of a file can follow it.
    /// </summary>
    internal ImmutableArray<object> LayerKeys => ImmutableArray<object>.CastUp(_files);

    /// <summary>
    /// Why the list of layer files cannot change, in words for the user; null when it can. It cannot while the project is a legacy <c>.opj</c> that was opened on its own, or has a
    /// layer entry whose file could not be loaded (that entry keeps its place in the project file).
    /// </summary>
    public string? LayersLockedReason
    {
        get
        {
            if (_openedAsLayerOnly)
            {
                return "Save the project first, then add layer files.";
            }

            var unresolved = _document.UnresolvedEntries.IsDefault ? [] : _document.UnresolvedEntries;
            if (unresolved.IsEmpty)
            {
                return null;
            }

            var names = string.Join(", ", unresolved.Select(static entry => Path.GetFileName(entry.Path)));

            return $"{names} could not be read. Fix the {(unresolved.Length == 1 ? "file" : "files")} and open the project again to change the order.";
        }
    }

    /// <summary>
    /// Whether there is an edit to undo.
    /// </summary>
    public bool CanUndo => _undo.Count > 0;

    /// <summary>
    /// Whether there is an undone edit to redo.
    /// </summary>
    public bool CanRedo => _redo.Count > 0;

    /// <summary>
    /// True when a bare <c>.opj</c> was opened (not a <c>.opproj</c>): <see cref="SaveAsync(CancellationToken)"/> is refused, the caller uses
    /// <see cref="SaveAsAsync(string, bool, CancellationToken)"/>, after which this is false. <see cref="ExportLegacyAsync"/> still works.
    /// </summary>
    public bool OpenedAsLayerOnly => _openedAsLayerOnly;

    /// <summary>
    /// Opens a project file or a legacy <c>.opj</c>. Nothing is written. Clones whose category differs from that of their first hook are given it at once, as one edit that is not saved
    /// (<see cref="CloneCategoriesAligned"/>).
    /// </summary>
    /// <param name="path">A <c>.opproj</c> file, or a <c>.opj</c> layer file to open on its own.</param>
    /// <param name="ct">Cancels the load.</param>
    /// <returns>The session: clean and with an empty history, or with the one edit that aligned the clone categories.</returns>
    /// <exception cref="ProjectOpenException">The file is missing, unreadable or not a project; its diagnostics say why.</exception>
    public static async ValueTask<ProjectSession> OpenAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var document = await ProjectFile.LoadDocumentAsync(path, ct).ConfigureAwait(false);
        if (document.Project is not { } project)
        {
            throw new ProjectOpenException(path, document.Diagnostics);
        }

        var full = document.SourcePath ?? Path.GetFullPath(path);
        var layerOnly = !string.Equals(Path.GetExtension(full), _projectExtension, StringComparison.OrdinalIgnoreCase);
        var session = new ProjectSession(document, project, full, layerOnly);
        session.AlignCloneCategories();

        return session;
    }

    /// <summary>
    /// Applies an edit and records it for undo. The edit is a pure function of the current project; when it throws, the session is unchanged.
    /// </summary>
    /// <param name="description">What the edit does, for the undo menu and <see cref="SessionChange.Description"/>.</param>
    /// <param name="edit">Maps the current project to the edited one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="description"/> or <paramref name="edit"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="edit"/> returned null, or a project equal (by value) to the current one: a no-op edit is refused, not recorded, and raises no event.
    /// A caller that cannot tell beforehand whether the edit changes anything catches this. Also when the edit moved or dropped a layer (<see cref="ApplyLayers"/> does that).
    /// </exception>
    public void Apply(string description, Func<Project, Project> edit)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(edit);

        var before = _current;
        var after = edit(before) ?? throw new InvalidOperationException($"The edit '{description}' returned no project.");
        if (ReferenceEquals(before, after) || before.Equals(after))
        {
            throw new InvalidOperationException($"The edit '{description}' did not change the project; no-op edits are not recorded.");
        }

        Record(description, after, FilesAfterEdit(description, before.Layers, after.Layers));
    }

    /// <summary>
    /// Applies an edit of the list of layer files as one undo step, aligning clone categories (<see cref="CloneCategories.Align"/>) with it. Nothing is written until the next
    /// save, and a file taken out of the list stays on disk.
    /// </summary>
    /// <param name="description">What the edit does, for the undo menu and <see cref="SessionChange.Description"/>.</param>
    /// <param name="edit">Maps the current list to the edited one, with <see cref="LayerStack.Add"/>, <see cref="LayerStack.Move"/> and <see cref="LayerStack.Remove"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="description"/> or <paramref name="edit"/> is null.</exception>
    /// <exception cref="InvalidOperationException">
    /// The list cannot change (<see cref="LayersLockedReason"/>), the edit changed nothing, or its result cannot be saved: no layer at all, two layers with one file, or a file that is
    /// not an <c>.opj</c>, is on the network or is the legacy <c>.opj</c> that was opened. The session is unchanged.
    /// </exception>
    /// <returns>How many clones were given another category; zero when they all had that of their first hook.</returns>
    public int ApplyLayers(string description, Func<LayerStack, LayerStack> edit)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(edit);

        if (LayersLockedReason is { } reason)
        {
            throw new InvalidOperationException(reason);
        }

        var before = Layers;
        var after = edit(before) ?? throw new InvalidOperationException($"The edit '{description}' returned no layer list.");
        if (before.Equals(after))
        {
            throw new InvalidOperationException($"The edit '{description}' did not change the layer list; no-op edits are not recorded.");
        }

        if (after.Layers.IsDefault || after.Paths.IsDefault || after.Layers.Length != after.Paths.Length)
        {
            throw new InvalidOperationException($"The edit '{description}' did not give every layer a path.");
        }

        if (after.Layers.IsEmpty)
        {
            throw new InvalidOperationException(LayerStack.LastLayer);
        }

        var directory = CurrentProjectDirectory();
        var files = ImmutableArray.CreateBuilder<LayerFile>(after.Layers.Length);
        var added = new List<(string Full, FileRead Read)>();
        for (var i = 0; i < after.Layers.Length; i++)
        {
            var layer = after.Layers[i];
            var path = after.Paths[i];

            // The same layer with the same path is the same file; anything else is a file this list did not have.
            var had = Enumerable.Range(0, before.Layers.Length)
                .FirstOrDefault(j => ReferenceEquals(before.Layers[j], layer) && string.Equals(before.Paths[j], path, StringComparison.Ordinal), -1);
            if (had >= 0)
            {
                files.Add(_files[had]);
                continue;
            }

            var file = new LayerFile(path);
            if (path is not null)
            {
                var full = CheckNewPath(directory, path);
                if (_reads.TryGetValue(layer, out var read) && string.Equals(read.Full, full, _pathComparison))
                {
                    file.Known = true;
                    file.OnDisk = layer;
                    added.Add((full, read));
                }
            }

            files.Add(file);
        }

        var (next, aligned) = CloneCategories.Align(_current with { Layers = after.Layers });
        var nextFiles = files.ToImmutable();
        var targets = LayerFiles(_document, nextFiles, after.Layers, directory);
        if (targets.Select(static target => target.Full).Distinct(_pathComparer).Count() != targets.Count)
        {
            throw new InvalidOperationException("Two layers cannot use one file.");
        }

        // Nothing has changed until here.
        foreach (var (full, read) in added)
        {
            _unread[full] = read.Unread;
            _ = _rewritten.Remove(full);
            _ = _ownFiles.Add(full);
        }

        Record(description, next, nextFiles);

        return aligned;
    }

    /// <summary>
    /// Reads a file that is to be added to the list, or says why it cannot be. Nothing changes: the caller adds what was read with <see cref="ApplyLayers"/> and
    /// <see cref="LayerStack.Add"/>, which is also what tells a save that this file may be rewritten. A network or device path is not opened at all.
    /// </summary>
    /// <param name="path">The <c>.opj</c> file; it need not exist (see <see cref="LayerFileCheck"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The layer and the path to store, or the problem.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    public async ValueTask<LayerFileCheck> ReadLayerFileAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        static LayerFileCheck Refused(string problem) => new(null, null, false, problem);

        if (LayersLockedReason is { } reason)
        {
            return Refused(reason);
        }

        var directory = CurrentProjectDirectory();
        if (IsNetworkOrDevicePath(path) || !TryResolve(directory, path, out var full) || IsNetworkOrDevicePath(full))
        {
            return Refused($"'{path}' is a network or device path, or no path at all; a layer file is a file on a drive of this computer.");
        }

        var name = Path.GetFileName(full);
        if (!IsLayerPath(full))
        {
            return Refused($"{name} is not a layer file: a layer file ends in .opj.");
        }

        if (IsOpenedOpj(full))
        {
            return Refused($"{name} is the legacy .opj this project was opened from; it is not used as a layer file.");
        }

        if (FullPaths().Contains(full, _pathComparer))
        {
            return Refused($"{name} is in the list already.");
        }

        var stored = StoredPath(directory, full);
        if (!File.Exists(full))
        {
            return Directory.Exists(full) ? Refused($"{name} is a folder.") : new LayerFileCheck(null, stored, false, null);
        }

        // No ConfigureAwait(false): the session is touched again below, on the thread that called.
        var result = await new OpjLayerStore(full).LoadAsync(ct);
        var unread = result.Diagnostics.Where(LoadProblems.MeansSomethingIsMissing).ToImmutableArray();
        if (result.Layer is not { } layer)
        {
            var why = result.Diagnostics.FirstOrDefault(static d => d.Severity == Severity.Error)?.Message ?? "it holds no layer.";

            return Refused($"{name} could not be read: {why.ReplaceLineEndings(" ")}");
        }

        _reads.AddOrUpdate(layer, new FileRead(full, unread));

        return new LayerFileCheck(layer, stored, result.IsLegacyFormat, null) { Skipped = [.. unread.Select(LoadProblems.Describe)] };
    }

    /// <summary>
    /// Goes back to the project as it was before the last edit.
    /// </summary>
    /// <returns>False when there is nothing to undo.</returns>
    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }

        var entry = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(entry);
        SetCurrent(entry.Before, entry.FilesBefore);
        Raise(entry.Description, SessionChangeKind.Undo);

        return true;
    }

    /// <summary>
    /// Applies the last undone edit again.
    /// </summary>
    /// <returns>False when there is nothing to redo.</returns>
    public bool Redo()
    {
        if (_redo.Count == 0)
        {
            return false;
        }

        var entry = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(entry);
        SetCurrent(entry.After, entry.FilesAfter);
        Raise(entry.Description, SessionChangeKind.Redo);

        return true;
    }

    /// <summary>
    /// Saves the project to <see cref="FilePath"/> and every editable layer to the file it was loaded from. The state at the time of the call is what is
    /// written and what counts as saved, so an edit made while the save runs keeps the session dirty. Raises <see cref="Changed"/> with <see cref="SessionChangeKind.Saved"/>.
    /// <para>
    /// The <see cref="Contexts"/> held at the time of the call are written with it. <see cref="Project"/> and the states of the undo history get them too: no undo step is added,
    /// and undoing and redoing still compare with what was written.
    /// </para>
    /// </summary>
    /// <param name="ct">Cancels the save before it starts to write (a save part-way is not rolled back, see Core's <c>ProjectFile.SaveAsync</c>).</param>
    /// <exception cref="InvalidOperationException">The session was opened from a bare <c>.opj</c> (use <see cref="SaveAsAsync(string, bool, CancellationToken)"/>).</exception>
    /// <exception cref="LayerFileExistsException">A layer file that was added as a new one exists by now; nothing was written.</exception>
    /// <returns>A task that completes when the files are written.</returns>
    public ValueTask SaveAsync(CancellationToken ct)
    {
        if (_openedAsLayerOnly)
        {
            throw new InvalidOperationException(
                $"'{_filePath}' was opened on its own as a legacy .opj; saving would write the new format into it. Use Save As to choose a project file.");
        }

        return WriteAsync(_filePath, overwriteExistingLayerFiles: false, ct);
    }

    /// <summary>
    /// Saves the project to a new <c>.opproj</c> and makes that the session's file. A layer that has a file is written to it (<see cref="LayerFilesRewrittenBySaveAs"/>);
    /// one without is written to <c>&lt;layer name&gt;.opj</c> next to the project file.
    /// <para>
    /// An existing file this session did not load is replaced only with <paramref name="overwriteExistingLayerFiles"/>; the <c>.opj</c> opened on its own is never overwritten.
    /// </para>
    /// </summary>
    /// <param name="projectPath">The <c>.opproj</c> file to write; its folder is created when missing.</param>
    /// <param name="overwriteExistingLayerFiles">True after the user agreed to replace layer files that already exist at the target.</param>
    /// <param name="cancellationToken">Cancels the save before it starts to write.</param>
    /// <exception cref="ArgumentException"><paramref name="projectPath"/> is empty or does not end in <c>.opproj</c> (which also refuses the original <c>.opj</c>).</exception>
    /// <exception cref="LayerFileExistsException">A layer file that this session did not load already exists at the target and <paramref name="overwriteExistingLayerFiles"/> is false; nothing was written.</exception>
    /// <exception cref="InvalidOperationException">A layer would be written over the <c>.opj</c> that was opened on its own.</exception>
    /// <returns>A task that completes when the files are written.</returns>
    public ValueTask SaveAsAsync(string projectPath, bool overwriteExistingLayerFiles = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        if (!string.Equals(Path.GetExtension(projectPath), _projectExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{projectPath}' is not a project file: a project is saved as {_projectExtension}.", nameof(projectPath));
        }

        return WriteAsync(Path.GetFullPath(projectPath), overwriteExistingLayerFiles, cancellationToken);
    }

    /// <summary>
    /// Whether <paramref name="opjPath"/> exists, so the caller can ask before <see cref="ExportLegacyAsync"/> replaces it; the <c>.bak</c> it keeps holds one generation only.
    /// </summary>
    /// <param name="opjPath">The path that would be exported to.</param>
    /// <returns>True when a file is there.</returns>
#pragma warning disable CA1822 // An instance method on purpose: the view-model asks the session it exports, and a test double of the session can answer without disk.
    public bool ExportTargetExists(string opjPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(opjPath);

        return File.Exists(Path.GetFullPath(opjPath));
    }
#pragma warning restore CA1822

    /// <summary>
    /// Exports the merged project as one legacy v1 <c>.opj</c>. The session's own state is unchanged (not saved, not dirty because of it). An existing file is replaced and its
    /// previous content kept in <c>path + ".bak"</c>, which holds one generation only (see <see cref="ExportTargetExists(string)"/>).
    /// </summary>
    /// <param name="opjPath">The <c>.opj</c> file to write; its folder is created when missing.</param>
    /// <param name="ct">Cancels the export before the file is replaced.</param>
    /// <exception cref="ArgumentException"><paramref name="opjPath"/> is empty, does not end in <c>.opj</c>, or is a network or device path.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="opjPath"/> is one of the layer files the project loaded, read, wrote or lists, also one that was taken out of the list (nothing is written); the <c>.opj</c> that was opened on its own may be exported over.</exception>
    /// <returns>A warning (<see cref="DiagnosticCodes.LegacyExportHookSkipped"/>) for each hook that v1 cannot express and that was left out, and an information (<see cref="DiagnosticCodes.LegacyExportCloneUnlinked"/>) for each clone written without its link; empty when everything was written as it is.</returns>
    public ValueTask<ImmutableArray<Diagnostic>> ExportLegacyAsync(string opjPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(opjPath);

        // Never replace a layer file of this project with a merged v1, which would destroy it. The .opj that was opened on its own may be exported over.
        var target = Path.GetFullPath(opjPath);
        var protectedOriginal = _protectedOpjPath is not null && string.Equals(target, _protectedOpjPath, _pathComparison);
        if (!protectedOriginal && (_ownFiles.Contains(target) || ListedFiles().Contains(target, _pathComparer)))
        {
            throw new InvalidOperationException(
                $"'{target}' is a layer file of this project; exporting over it would replace the project's own data with a legacy copy. Export to another file.");
        }

        return ProjectFile.ExportLegacyAsync(opjPath, Resolved, ct);
    }

    /// <summary>
    /// The layer files that <see cref="SaveAsAsync(string, bool, CancellationToken)"/> to <paramref name="projectPath"/> may rewrite although the open project uses them too:
    /// saving to another folder writes each editable layer back to its own file. No file is read or written here.
    /// </summary>
    /// <param name="projectPath">The <c>.opproj</c> file that would be saved to.</param>
    /// <returns>The full paths of the shared, editable layer files; empty when there are none.</returns>
    /// <exception cref="ArgumentException"><paramref name="projectPath"/> is empty.</exception>
    public IReadOnlyList<string> LayerFilesRewrittenBySaveAs(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var directory = CurrentProjectDirectory();
        if (string.Equals(targetDirectory, directory, _pathComparison))
        {
            return [];
        }

        // Only what the project as it is saved uses: a file that was added since is not in it.
        var used = new HashSet<string>(_pathComparer);
        foreach (var file in _savedFiles)
        {
            if (file.Path is { } path)
            {
                AddFullPath(used, directory, path);
            }
        }

        var result = new List<string>();
        for (var i = 0; i < _files.Length; i++)
        {
            if (_files[i].Path is { } layerPath && !_current.Layers[i].ReadOnly && TryResolve(directory, layerPath, out var full) && used.Contains(full))
            {
                result.Add(full);
            }
        }

        return result;
    }

    /// <summary>
    /// The full path of a folder of the project: a relative one is resolved against the folder of the project file, as loading the project does (not against the current directory of the process).
    /// White space around it is dropped; empty text stays empty, and text that is no path is returned as it is.
    /// </summary>
    /// <param name="folder">The folder as the project or the user names it.</param>
    /// <returns>The full path.</returns>
    internal string ResolveFolder(string folder)
    {
        var text = folder.Trim();
        if (text.Length == 0)
        {
            return text;
        }

        try
        {
            return Path.GetFullPath(Path.IsPathRooted(text) ? text : Path.Combine(CurrentProjectDirectory(), text));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return text;
        }
    }

    private void AlignCloneCategories()
    {
        var (aligned, count) = CloneCategories.Align(_current);
        if (count > 0)
        {
            Apply("Match clone categories", _ => aligned);
            CloneCategoriesAligned = count;
        }
    }

    private string CurrentProjectDirectory() => Path.GetDirectoryName(Path.GetFullPath(_document.SourcePath ?? _filePath))!;

    /// <summary>
    /// The full paths of the layer files in the list that have a path.
    /// </summary>
    private IEnumerable<string> ListedFiles()
    {
        var directory = CurrentProjectDirectory();
        foreach (var file in _files)
        {
            if (file.Path is { } layerPath && TryResolve(directory, layerPath, out var full))
            {
                yield return full;
            }
        }
    }

    // The full path of the file of each layer: the one it has, or the one a save would give it. A layer of a bare .opj that was opened is in that .opj.
    private string[] FullPaths()
    {
        var directory = CurrentProjectDirectory();
        var source = Path.GetFullPath(_document.SourcePath ?? _filePath);

        return [.. _files.Select(file => file.Path is { } path && TryResolve(directory, path, out var full) ? full : source)];
    }

    // The files of the layers as the project was loaded, and what each holds that was not read.
    private ImmutableArray<LayerFile> FilesAsLoaded(ProjectDocument document, ImmutableArray<Layer> layers)
    {
        var paths = document.LayerPaths.IsDefault ? [] : document.LayerPaths;
        var source = Path.GetFullPath(document.SourcePath ?? _filePath);
        var directory = Path.GetDirectoryName(source)!;
        var missing = LoadDiagnostics.Where(LoadProblems.MeansSomethingIsMissing).ToList();
        var files = ImmutableArray.CreateBuilder<LayerFile>(layers.Length);
        for (var i = 0; i < layers.Length; i++)
        {
            var path = i < paths.Length ? paths[i] : null;
            // A layer without a path too: the .opj that was opened holds it.
            files.Add(new LayerFile(path) { Known = path is not null, OnDisk = layers[i] });

            // A layer without a path is the .opj that was opened on its own: a Save As writes all of it.
            var full = source;
            if (path is not null)
            {
                if (!TryResolve(directory, path, out full))
                {
                    continue;
                }

                _ = _ownFiles.Add(full);
            }

            _unread[full] = [.. missing.Where(d => string.Equals(d.Source, full, _pathComparison))];
        }

        return files.ToImmutable();
    }

    // An edit of what the layers hold: each keeps its file, and one added at the end has none yet.
    private ImmutableArray<LayerFile> FilesAfterEdit(string description, ImmutableArray<Layer> before, ImmutableArray<Layer> after)
    {
        var moved = after.Length < before.Length
            || Enumerable.Range(0, after.Length).Any(i => Enumerable.Range(0, before.Length).Any(j => i != j && ReferenceEquals(after[i], before[j])));
        if (moved)
        {
            throw new InvalidOperationException($"The edit '{description}' moved or removed a layer; the list of layer files is edited with {nameof(ApplyLayers)}.");
        }

        return after.Length == before.Length ? _files : [.. _files, .. after.Skip(before.Length).Select(static _ => new LayerFile(null))];
    }

    // The full path of a path that is new to the list; refuses one that could not or must not be written.
    private string CheckNewPath(string directory, string path)
    {
        if (IsNetworkOrDevicePath(path) || !TryResolve(directory, path, out var full) || IsNetworkOrDevicePath(full))
        {
            throw new InvalidOperationException($"'{path}' is a network or device path, or no path at all; a layer file is a file on a drive of this computer.");
        }

        if (!IsLayerPath(path))
        {
            throw new InvalidOperationException($"'{path}' is not a layer file: a layer file ends in .opj.");
        }

        return IsOpenedOpj(full)
            ? throw new InvalidOperationException($"'{full}' is the legacy .opj this project was opened from; it is not used as a layer file.")
            : full;
    }

    private void Record(string description, Project after, ImmutableArray<LayerFile> files)
    {
        _undo.Add(new HistoryEntry(description, _current, _files, after, files));
        if (_undo.Count > MaxUndoDepth)
        {
            _undo.RemoveAt(0);
        }

        _redo.Clear();
        SetCurrent(after, files);
        Raise(description, SessionChangeKind.Edit);
    }

    // Gives every state of the session what a save has written of the contexts, so that a state differs from the saved one only by what was edited. A state gets them in the
    // layers whose file was written; the other files do not have them. Hooks, layers and projects that states share stay shared.
    private void KeepContexts(HookContexts contexts, Dictionary<HookDefinition, HookDefinition> filled, Project before, Project snapshot, ImmutableArray<LayerFile> files)
    {
        var written = new HashSet<LayerFile>();
        var layers = new Dictionary<Layer, Layer>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < files.Length; i++)
        {
            layers[before.Layers[i]] = snapshot.Layers[i];
            if (!snapshot.Layers[i].ReadOnly)
            {
                _ = written.Add(files[i]);
            }
        }

        var states = new Dictionary<Project, Project>(ReferenceEqualityComparer.Instance) { [before] = snapshot };

        Project Keep(Project state, ImmutableArray<LayerFile> of)
        {
            if (states.TryGetValue(state, out var kept))
            {
                return kept;
            }

            ImmutableArray<Layer>.Builder? result = null;
            for (var i = 0; i < state.Layers.Length; i++)
            {
                if (!written.Contains(of[i]))
                {
                    continue;
                }

                var held = state.Layers[i];
                if (!layers.TryGetValue(held, out var layer))
                {
                    layers[held] = layer = contexts.Apply(held, filled);
                }

                if (!ReferenceEquals(layer, held))
                {
                    result ??= state.Layers.ToBuilder();
                    result[i] = layer;
                }
            }

            return states[state] = result is null ? state : state with { Layers = result.DrainToImmutable() };
        }

        HistoryEntry KeepEntry(HistoryEntry entry) => entry with { Before = Keep(entry.Before, entry.FilesBefore), After = Keep(entry.After, entry.FilesAfter) };

        for (var i = 0; i < _undo.Count; i++)
        {
            _undo[i] = KeepEntry(_undo[i]);
        }

        for (var i = 0; i < _redo.Count; i++)
        {
            _redo[i] = KeepEntry(_redo[i]);
        }

        var current = Keep(_current, _files);
        if (!ReferenceEquals(current, _current))
        {
            SetCurrent(current, _files);
        }
    }

    private bool IsOpenedOpj(string full) => _protectedOpjPath is not null && string.Equals(full, _protectedOpjPath, _pathComparison);

    private static bool IsLayerPath(string path) => path.EndsWith(".opj", StringComparison.OrdinalIgnoreCase);

    private static bool IsNetworkOrDevicePath(string path)
    {
        var normalised = path.Replace('/', '\\');

        return normalised.StartsWith(@"\\", StringComparison.Ordinal) || normalised.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    // Relative to the project file on the same drive, with forward slashes as Core writes a path it rebases; a full path otherwise.
    private static string StoredPath(string directory, string full)
    {
        var relative = Path.GetRelativePath(directory, full);

        return Path.IsPathRooted(relative) ? full : relative.Replace('\\', '/');
    }

    // A path relative to the project file, written for a project file in another folder. The same rule as Core's save uses; the tests pin the two together.
    private static string Rebase(string from, string to, string path) =>
        Path.IsPathRooted(path) || !TryResolve(from, path, out var full) ? path : StoredPath(to, full);

    // Every file object of the current, the saved and the history states: after a save into another folder all of them name the same files from there.
    private void RebasePaths(string from, string to)
    {
        var files = _undo.Concat(_redo).SelectMany(static entry => entry.FilesBefore.Concat(entry.FilesAfter)).Concat(_files).Concat(_savedFiles).Distinct();
        foreach (var file in files)
        {
            if (file.Path is { } path)
            {
                file.Path = Rebase(from, to, path);
            }
        }
    }

    private async ValueTask WriteAsync(string projectPath, bool overwriteExistingLayerFiles, CancellationToken ct)
    {
        // Everything that reads session state happens before the first await: the snapshot is what gets written and what counts as saved.
        var before = _current;
        var contexts = Contexts.Copy();
        var filled = new Dictionary<HookDefinition, HookDefinition>(ReferenceEqualityComparer.Instance);
        var snapshot = contexts.Apply(before, filled);
        var files = _files;
        var document = _document with { Project = snapshot, LayerPaths = [.. files.Select(static file => file.Path)] };
        var oldDirectory = CurrentProjectDirectory();
        var newDirectory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var targets = LayerFiles(document, files, snapshot.Layers, newDirectory);
        var source = Path.GetFullPath(_document.SourcePath ?? _filePath);

        var (conflicts, protectedHit) = FindConflicts(targets, files, snapshot.Layers);
        if (protectedHit is not null)
        {
            throw new InvalidOperationException(
                $"Saving would write a layer over '{protectedHit}', the legacy .opj that was opened. Choose another folder or rename the layer.");
        }

        if (conflicts.Count > 0 && !overwriteExistingLayerFiles)
        {
            throw new LayerFileExistsException(conflicts);
        }

        // No ConfigureAwait(false) in this method: what follows changes the session and raises Changed, which must happen on the calling (UI) thread.
        await ProjectFile.SaveAsync(projectPath, document, ct);
        AfterCoreSaveForTests?.Invoke();

        // What the loader skipped is no longer in the files that were written: there is nothing left to ask about.
        _entriesWritten = true;
        for (var i = 0; i < files.Length; i++)
        {
            // The layer of a .opj that was opened on its own goes to a new file: what was not read of the .opj is not in that one either.
            if (files[i].Path is null && _unread.TryGetValue(source, out var unread))
            {
                _unread[targets[i].Full] = unread;
            }

            if (files[i].Path is null || !snapshot.Layers[i].ReadOnly)
            {
                _ = _rewritten.Add(targets[i].Full);
                _ = _ownFiles.Add(targets[i].Full);
                files[i].Known = true;
                files[i].OnDisk = snapshot.Layers[i];
            }
        }

        // The files are written, so the new state is recorded first and the read-back below ignores the caller's token: a session left half-committed would trip over its own
        // file on a retry. Every relative path is rewritten for the new folder at once.
        var moved = !string.Equals(projectPath, _filePath, _pathComparison);
        var unresolved = document.UnresolvedEntries.IsDefault ? [] : document.UnresolvedEntries;
        if (!string.Equals(oldDirectory, newDirectory, _pathComparison))
        {
            RebasePaths(oldDirectory, newDirectory);
            unresolved = [.. unresolved.Select(entry => entry with { Path = Rebase(oldDirectory, newDirectory, entry.Path) })];
        }

        _document = document with { Project = null, LayerPaths = [], UnresolvedEntries = unresolved, SourcePath = Path.GetFullPath(projectPath) };
        _filePath = projectPath;
        _openedAsLayerOnly = false;
        KeepContexts(contexts, filled, before, snapshot, files);
        _saved = snapshot;
        _savedFiles = files;
        _dirty = null;
        _unsaved = null;

        string? problem = null;
        if (moved || files.Any(static file => file.Path is null))
        {
            // Layers got paths (or were rebased for another folder): read them back from what was really written.
            var written = await ProjectFile.LoadDocumentAsync(projectPath, CancellationToken.None);
            if (written.Project is null || written.LayerPaths.IsDefault || written.LayerPaths.Length != snapshot.Layers.Length)
            {
                problem = $"'{projectPath}' was written, but its layer files could not be found by reading it back; reopen the project before saving again.";
            }
            else
            {
                for (var i = 0; i < files.Length; i++)
                {
                    files[i].Path ??= written.LayerPaths[i];
                }

                _document = _document with { UnresolvedEntries = written.UnresolvedEntries };
            }
        }

        // The layers have the paths they were written to now.
        _layerFileNames = null;
        _dirty = null;
        _unsaved = null;
        Raise("Save", SessionChangeKind.Saved);
        if (problem is not null)
        {
            throw new InvalidOperationException(problem);
        }
    }

    /// <summary>
    /// The files that a save must not write without being told to: those that already exist and that this session did not load, read or write (a new layer file of the list, or the
    /// one Core would name after a layer without a path, <c>&lt;layer name&gt;.opj</c> next to the project file). Also the protected original <c>.opj</c> when one of them is it.
    /// </summary>
    private (List<string> Existing, string? Protected) FindConflicts(List<(string Full, bool Planned)> targets, ImmutableArray<LayerFile> files, ImmutableArray<Layer> layers)
    {
        var existing = new List<string>();
        string? protectedHit = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var (full, planned) = targets[i];
            if (!planned && layers[i].ReadOnly)
            {
                continue;
            }

            if (IsOpenedOpj(full))
            {
                protectedHit = full;
            }
            else if ((planned || !files[i].Known) && File.Exists(full))
            {
                existing.Add(full);
            }
        }

        return (existing, protectedHit);
    }

    /// <summary>
    /// The full path of the file of each layer: the one it has, or, <c>Planned</c>, the one a save of the project into <paramref name="directory"/> would give it.
    /// The naming must match Core's, which it does not expose.
    /// </summary>
    private static List<(string Full, bool Planned)> LayerFiles(ProjectDocument document, ImmutableArray<LayerFile> paths, ImmutableArray<Layer> layers, string directory)
    {
        var sourceDirectory = document.SourcePath is null ? directory : Path.GetDirectoryName(Path.GetFullPath(document.SourcePath))!;

        // Paths in use are reserved first. A relative path that Core rebases for another folder still points at the same file, so resolving it against the
        // folder it was loaded from gives the same full path.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in paths)
        {
            if (file.Path is { } layerPath)
            {
                AddFullPath(used, sourceDirectory, layerPath);
            }
        }

        foreach (var entry in document.UnresolvedEntries.IsDefault ? [] : document.UnresolvedEntries)
        {
            AddFullPath(used, sourceDirectory, entry.Path);
        }

        var files = new List<(string Full, bool Planned)>(layers.Length);
        for (var i = 0; i < layers.Length; i++)
        {
            if (paths[i].Path is { } layerPath)
            {
                files.Add((TryResolve(sourceDirectory, layerPath, out var resolved) ? resolved : layerPath, false));
            }
            else
            {
                files.Add((Path.GetFullPath(Path.Combine(directory, UniqueFileName(layers[i].Name, directory, used))), true));
            }
        }

        return files;
    }

    // The file names of the layers, with as many folders in front of the ones that share a name as it takes to tell them apart.
    private ImmutableArray<string> NameLayerFiles()
    {
        var files = LayerFiles(_document, _files, _current.Layers, Path.GetDirectoryName(Path.GetFullPath(_filePath))!);
        var parts = files.Select(static file => file.Full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)).ToList();
        var depths = Enumerable.Repeat(1, parts.Count).ToArray();
        string NameOf(int i) => string.Join('/', parts[i][^depths[i]..]);

        var deeper = true;
        while (deeper)
        {
            deeper = false;
            var same = Enumerable.Range(0, parts.Count).GroupBy(NameOf, StringComparer.OrdinalIgnoreCase).Where(static group => group.Count() > 1).SelectMany(static group => group).ToList();
            foreach (var i in same.Where(i => depths[i] < parts[i].Length))
            {
                depths[i]++;
                deeper = true;
            }
        }

        return [.. Enumerable.Range(0, parts.Count).Select(NameOf)];
    }

    // Compares the layers file by file: a layer that is the same object holds the same hooks. A file that is in only one of the lists has all of its hooks unsaved.
    private HashSet<HookId> FindUnsavedHooks()
    {
        var saved = new Dictionary<object, Layer>();
        for (var i = 0; i < _saved.Layers.Length; i++)
        {
            saved[KeyOf(_savedFiles[i])] = _saved.Layers[i];
        }

        var pairs = new List<(Layer? Saved, Layer? Current)>();
        for (var i = 0; i < _current.Layers.Length; i++)
        {
            pairs.Add((saved.Remove(KeyOf(_files[i]), out var had) ? had : null, _current.Layers[i]));
        }

        pairs.AddRange(saved.Values.Select(static layer => ((Layer?)layer, (Layer?)null)));
        var unsaved = new HashSet<HookId>();
        foreach (var (was, now) in pairs)
        {
            if (ReferenceEquals(was, now))
            {
                continue;
            }

            var before = HooksById(was);
            var after = HooksById(now);
            unsaved.UnionWith(before.Concat(after).Select(static hooks => hooks.Key).Where(id => !before[id].SequenceEqual(after[id])));
        }

        return unsaved;

        static object KeyOf(LayerFile file) => (object?)file.Path ?? file;
    }

    private static bool HaveSamePaths(ImmutableArray<LayerFile> a, ImmutableArray<LayerFile> b) =>
        a.Select(static file => file.Path).SequenceEqual(b.Select(static file => file.Path), StringComparer.Ordinal);

    private static ILookup<HookId, HookDefinition> HooksById(Layer? layer) =>
        (layer is null ? [] : layer.Manifests.SelectMany(static manifest => manifest.Hooks)).ToLookup(IdOf);

    /// <summary>
    /// The identity of a stored hook, as the merge of the layers gives it: its id, or the one computed from what it targets when it has none.
    /// </summary>
    /// <param name="hook">A hook as a layer holds it.</param>
    /// <returns>The id.</returns>
    internal static HookId IdOf(HookDefinition hook) =>
        string.IsNullOrEmpty(hook.Id.Value) ? HookId.From(hook.AssemblyName, hook.TypeName, hook.Signature, hook.Name) : hook.Id;

    private static void AddFullPath(HashSet<string> used, string directory, string path)
    {
        if (TryResolve(directory, path, out var full))
        {
            used.Add(full);
        }
    }

    private static bool TryResolve(string directory, string path, out string full)
    {
        try
        {
            var normalised = Path.DirectorySeparatorChar == '/' ? path.Replace('\\', '/') : path.Replace('/', Path.DirectorySeparatorChar);
            full = Path.GetFullPath(Path.Combine(directory, normalised));

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A path that cannot be resolved cannot collide with a file name we generate.
            full = string.Empty;

            return false;
        }
    }

    private static string UniqueFileName(string layerName, string directory, HashSet<string> used)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { ':', '/', '\\', '*', '?', '"', '<', '>', '|' };
        var builder = new StringBuilder(layerName.Length);
        foreach (var c in layerName)
        {
            builder.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
        }

        var stem = builder.ToString().TrimEnd(' ', '.').TrimStart();
        if (stem.Length == 0)
        {
            stem = "layer";
        }

        if (IsReservedDeviceName(stem))
        {
            stem = "_" + stem;
        }

        var candidate = stem + ".opj";
        for (var suffix = 2; !used.Add(Path.GetFullPath(Path.Combine(directory, candidate))); suffix++)
        {
            candidate = stem + "-" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".opj";
        }

        return candidate;
    }

    private static bool IsReservedDeviceName(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();

        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9');
    }

    private void SetCurrent(Project project, ImmutableArray<LayerFile> files)
    {
        _current = project;
        _files = files;
        _resolved = null;
        _listing = null;
        _firstHooks = null;
        _dirty = null;
        _layerFileNames = null;
        _unsaved = null;
    }

    private void Raise(string description, SessionChangeKind kind) => Changed?.Invoke(this, new SessionChange(description, kind));

    private sealed record HistoryEntry(string Description, Project Before, ImmutableArray<LayerFile> FilesBefore, Project After, ImmutableArray<LayerFile> FilesAfter);

    // One layer file of the list. It moves with its layer, and is one object in every state that has it.
    private sealed class LayerFile(string? path)
    {
        public string? Path { get; set; } = path;

        // Loaded, read or written by this session, so that writing it again is not asked about.
        public bool Known { get; set; }

        // The layer as the file holds it, as far as this session knows; null while the file is not made.
        public Layer? OnDisk { get; set; }
    }

    private sealed record FileRead(string Full, ImmutableArray<Diagnostic> Unread);
}
