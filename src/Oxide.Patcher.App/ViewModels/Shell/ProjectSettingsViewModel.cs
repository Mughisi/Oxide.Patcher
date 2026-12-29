using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// The settings of the project: its name, the game folder (<see cref="Project.TargetDirectory"/>), where Oxide.Core is (<see cref="Project.OxideCorePath"/>) and whether a
/// patch is verified (<see cref="Project.VerifyWhenPatching"/>).
/// <para>
/// The properties hold what was typed. <see cref="Commit"/> applies the pending fields as one edit, and nothing is applied while one of them is invalid. A field that was
/// not edited keeps its stored value as it is.
/// </para>
/// <para>
/// The Oxide.Core path is relative to the game folder, and null for <c>Oxide.Core.dll</c> directly in it. The file has to be inside the game folder.
/// </para>
/// <para>
/// The disk is asked only on commit, on <see cref="Refresh"/> and through the pickers; a network or device game folder is never probed.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread. Call <see cref="Dispose"/> when the editor closes.
/// </remarks>
public sealed partial class ProjectSettingsViewModel : ObservableObject, IDisposable
{
    private const string _oxideCoreFile = "Oxide.Core.dll";
    private const string _outsideMessage = "Oxide.Core.dll must be inside the game folder (copy it there).";

    private readonly ProjectSession _session;
    private readonly Func<string, Func<Project, Project>, bool> _applyEdit;
    private readonly IFilePickerService _pickers;
    private readonly IFileSystemProbe _probe;

    // The name, game folder and Oxide.Core path as the project had them when the fields were last loaded or committed.
    private Project _loaded;
    private string _name = string.Empty;
    private string _gameFolder = string.Empty;
    private string _oxideCorePath = string.Empty;
    private bool _verifyWhenPatching;
    private bool _loading;
    private bool _committing;
    private bool _browsing;
    private bool _disposed;

    /// <summary>
    /// Creates the settings of the project of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit to the project and returns whether it changed anything: the shell's <see cref="EditorViewModel.ApplyEdit"/>.</param>
    /// <param name="pickers">Asks for the folder and the file of the pickers.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ProjectSettingsViewModel(ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IFilePickerService pickers)
        : this(session, applyEdit, pickers, null)
    {
    }

    /// <summary>
    /// Creates the settings with their own way to ask the disk (a test counts the questions).
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit to the project and returns whether it changed anything.</param>
    /// <param name="pickers">Asks for the folder and the file of the pickers.</param>
    /// <param name="probe">Answers whether a file or folder exists; null asks the disk.</param>
    internal ProjectSettingsViewModel(ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IFilePickerService pickers, IFileSystemProbe? probe)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(applyEdit);
        ArgumentNullException.ThrowIfNull(pickers);

        _session = session;
        _applyEdit = applyEdit;
        _pickers = pickers;
        _probe = probe ?? DiskFileSystemProbe.Instance;
        _loaded = session.Project;
        _verifyWhenPatching = _loaded.VerifyWhenPatching;
        Load(_loaded);
        _session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// The layer files of the project, as the editor gives them to its settings; null when nothing edits them here.
    /// </summary>
    public LayerListViewModel? Layers { get; init; }

    /// <summary>
    /// The project name; editable; must not be empty.
    /// </summary>
    public string Name
    {
        get => _name;
        set => SetField(ref _name, value ?? string.Empty);
    }

    /// <summary>
    /// The folder of the game's assemblies (<see cref="Project.TargetDirectory"/>); editable; empty means not set.
    /// </summary>
    public string GameFolder
    {
        get => _gameFolder;
        set => SetField(ref _gameFolder, value ?? string.Empty);
    }

    /// <summary>
    /// Where Oxide.Core is (<see cref="Project.OxideCorePath"/>), relative to the game folder (an absolute path inside it is stored relative); editable; empty means the
    /// default <c>Oxide.Core.dll</c> in the game folder.
    /// </summary>
    public string OxideCorePath
    {
        get => _oxideCorePath;
        set => SetField(ref _oxideCorePath, value ?? string.Empty);
    }

    /// <summary>
    /// The name to show as a placeholder (not as text) while <see cref="OxideCorePath"/> is empty: the file the engine reads then.
    /// </summary>
#pragma warning disable CA1822 // An instance property on purpose: a view binds to it like to the other properties.
    public string OxideCorePlaceholder => _oxideCoreFile;
#pragma warning restore CA1822

    /// <summary>
    /// Whether a patch is checked with ILVerify (<see cref="Project.VerifyWhenPatching"/>). A check box has nothing to type, so setting it applies the edit at once (one undo step, on its own: the
    /// text that is pending stays pending). When the edit is refused, the value stays what the project has.
    /// </summary>
    public bool VerifyWhenPatching
    {
        get => _verifyWhenPatching;
        set
        {
            if (_disposed || value == _verifyWhenPatching)
            {
                return;
            }

            _committing = true;
            try
            {
                if (_applyEdit("Edit project settings", project => project with { VerifyWhenPatching = value }))
                {
                    _verifyWhenPatching = value;
                }
            }
            finally
            {
                _committing = false;
            }

            // Also after a refusal: the check box has changed already and has to read the value again.
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// What is wrong with the pending name; null when it is fine.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    public partial string? NameError { get; private set; }

    /// <summary>
    /// What is wrong with the pending game folder (<c>Folder does not exist.</c>, found on commit or refresh); null when it is fine, unchanged, empty or a network path, and after the text was edited again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    public partial string? GameFolderError { get; private set; }

    /// <summary>
    /// What is wrong with the pending Oxide.Core path: it is outside the game folder (found as it is typed), or <c>Oxide.Core.dll was not found there.</c> (found on commit or refresh); null when it is fine,
    /// unchanged, empty or in a network game folder, and after the text was edited again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    public partial string? OxideCorePathError { get; private set; }

    /// <summary>
    /// True while a field differs from the project in a way a commit would store, or holds a value that cannot be applied (<see cref="HasErrors"/>): what the user typed is not in the project (yet).
    /// Like <see cref="HookEditorViewModel.HasPendingEdits"/> it is updated whenever a field is set, after a commit, a refresh and a reload. Text that is only another spelling of the stored value
    /// (surrounding blanks, an explicit <c>Oxide.Core.dll</c> for the default) is not pending.
    /// </summary>
    [ObservableProperty]
    public partial bool HasPendingEdits { get; private set; }

    /// <summary>
    /// Whether any pending field is invalid.
    /// </summary>
    public bool HasErrors => NameError is not null || GameFolderError is not null || OxideCorePathError is not null;

    /// <summary>
    /// Checks the pending fields against the disk and applies every one that differs from the project as one edit (<c>Edit project settings</c>, one undo step); the fields that do not differ keep
    /// their stored value. Nothing is applied, and false is returned, when a pending field is invalid (the errors say which), when nothing is pending, when the view-model is disposed, or when the
    /// shell refused the edit.
    /// </summary>
    /// <returns>True when the project was changed.</returns>
    public bool Commit()
    {
        if (_disposed || _committing)
        {
            return false;
        }

        Revalidate(probe: true);
        if (HasErrors)
        {
            return false;
        }

        var name = Pending(_name, _loaded.Name);
        var folder = Pending(_gameFolder, _loaded.TargetDirectory);
        var core = CoreChanged() ? NormalizeCore(_oxideCorePath.Trim(), _session.ResolveFolder(folder)).Stored : _loaded.OxideCorePath;
        if (string.Equals(name, _loaded.Name, StringComparison.Ordinal)
            && string.Equals(folder, _loaded.TargetDirectory, StringComparison.Ordinal)
            && string.Equals(core, _loaded.OxideCorePath, StringComparison.Ordinal))
        {
            return false;
        }

        bool applied;
        _committing = true;
        try
        {
            applied = _applyEdit("Edit project settings", project => project with { Name = name, TargetDirectory = folder, OxideCorePath = core });
        }
        finally
        {
            _committing = false;
        }

        if (!applied)
        {
            return false;
        }

        // The edit is the project now: take its values (the Oxide.Core text shows the stored path) without discarding anything else.
        _loaded = _session.Project;
        Load(_loaded);

        return true;
    }

    /// <summary>
    /// Checks the current text against the disk again (the folder and the Oxide.Core file exist) and publishes the errors; changes nothing else, neither the project nor the text. The view calls it
    /// when its window is activated, so that a file the user copied into the game folder meanwhile is noticed.
    /// </summary>
    public void Refresh()
    {
        if (!_disposed)
        {
            Revalidate(probe: true);
        }
    }

    /// <summary>
    /// Puts back the text of every field that cannot be applied and commits the rest (one edit), for a tab that closes: a value that is wrong does not take the right ones with it.
    /// </summary>
    internal void CommitWhatIsValid()
    {
        Revalidate(probe: true);

        // Where Oxide.Core is depends on the folder, so putting one field back can make another wrong: until nothing is.
        while (HasErrors)
        {
            if (NameError is not null)
            {
                Name = _loaded.Name;
            }
            else if (GameFolderError is not null)
            {
                GameFolder = _loaded.TargetDirectory;
            }
            else
            {
                OxideCorePath = _loaded.OxideCorePath ?? string.Empty;
            }

            Revalidate(probe: true);
        }

        _ = Commit();
    }

    /// <summary>
    /// Drops the pending text: the fields show what the project has again.
    /// </summary>
    internal void Discard()
    {
        _loaded = _session.Project;
        Load(_loaded);
    }

    /// <summary>
    /// Stops following the session. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        Layers?.Dispose();
    }

    private bool CanBrowse() => !_browsing && !_disposed;

    // The picker commands guard against a second start with a flag that is checked and set before the first await, like the conversion of the hook editors.

    /// <summary>
    /// Asks for the game folder, then sets it and commits (one undo step). A cancelled picker changes nothing.
    /// </summary>
    /// <returns>A task that completes when the picker is closed and the change, if any, is applied.</returns>
    [RelayCommand(CanExecute = nameof(CanBrowse), AllowConcurrentExecutions = true)]
    private async Task BrowseGameFolderAsync()
    {
        if (!CanBrowse())
        {
            return;
        }

        SetBrowsing(true);
        try
        {
            if (await _pickers.PickFolderAsync("Select the game folder") is { } folder && !_disposed)
            {
                GameFolder = folder;
                Commit();
            }
        }
        finally
        {
            SetBrowsing(false);
        }
    }

    /// <summary>
    /// Asks for <c>Oxide.Core.dll</c>, then sets it and commits (one undo step). A cancelled picker changes nothing.
    /// </summary>
    /// <returns>A task that completes when the picker is closed and the change, if any, is applied.</returns>
    [RelayCommand(CanExecute = nameof(CanBrowse), AllowConcurrentExecutions = true)]
    private async Task BrowseOxideCoreAsync()
    {
        if (!CanBrowse())
        {
            return;
        }

        SetBrowsing(true);
        try
        {
            var filters = new[] { new FileTypeFilter("Oxide.Core", _oxideCoreFile), new FileTypeFilter("Assemblies", "*.dll") };
            if (await _pickers.PickOpenFileAsync("Select Oxide.Core.dll", filters) is { } file && !_disposed)
            {
                OxideCorePath = file;
                Commit();
            }
        }
        finally
        {
            SetBrowsing(false);
        }
    }

    private void SetBrowsing(bool value)
    {
        _browsing = value;
        BrowseGameFolderCommand.NotifyCanExecuteChanged();
        BrowseOxideCoreCommand.NotifyCanExecuteChanged();
    }

    private bool SetField(ref string field, string value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
        {
            return false;
        }

        if (!_loading)
        {
            Revalidate(probe: false);
        }

        return true;
    }

    /// <summary>
    /// Checks the pending fields that differ from the project and publishes the errors. Without <paramref name="probe"/> only the checks that need no disk access are made (the existence errors are
    /// cleared); with it the folder and the Oxide.Core file are looked for.
    /// </summary>
    /// <param name="probe">Whether to ask the disk.</param>
    private void Revalidate(bool probe)
    {
        var name = Pending(_name, _loaded.Name);
        NameError = !string.Equals(name, _loaded.Name, StringComparison.Ordinal) && name.Length == 0 ? "The project name must not be empty." : null;

        var folder = Pending(_gameFolder, _loaded.TargetDirectory);
        var folderChanged = !string.Equals(folder, _loaded.TargetDirectory, StringComparison.Ordinal);

        // A relative folder is one next to the project file, as when the project is loaded and patched.
        var fullFolder = _session.ResolveFolder(folder);
        GameFolderError = probe && folderChanged && folder.Length > 0 && !FolderExists(fullFolder) ? "Folder does not exist." : null;

        OxideCorePathError = CoreChanged() ? CheckCore(_oxideCorePath.Trim(), fullFolder, probe) : null;

        HasPendingEdits = HasErrors || DiffersFromProject(name, folder);
    }

    /// <summary>
    /// Whether a commit of the pending fields would store something different from the project (the fields are valid or not: the caller adds the errors).
    /// </summary>
    private bool DiffersFromProject(string name, string folder)
    {
        if (!string.Equals(name, _loaded.Name, StringComparison.Ordinal) || !string.Equals(folder, _loaded.TargetDirectory, StringComparison.Ordinal))
        {
            return true;
        }

        return CoreChanged() && !string.Equals(NormalizeCore(_oxideCorePath.Trim(), _session.ResolveFolder(folder)).Stored, _loaded.OxideCorePath, StringComparison.Ordinal);
    }

    /// <summary>
    /// The value a text field contributes: the loaded value itself when the text is unchanged (byte for byte, not trimmed), otherwise the trimmed text.
    /// </summary>
    private static string Pending(string text, string loaded) => string.Equals(text, loaded, StringComparison.Ordinal) ? loaded : text.Trim();

    /// <summary>
    /// Whether the Oxide.Core text differs from the loaded value (no text is null).
    /// </summary>
    private bool CoreChanged() => !string.Equals(_oxideCorePath, _loaded.OxideCorePath ?? string.Empty, StringComparison.Ordinal);

    private bool FolderExists(string folder) => ProjectCardViewModel.IsNetworkOrDevicePath(folder) || _probe.DirectoryExists(folder);

    /// <summary>
    /// What is wrong with the pending Oxide.Core text, or null: it is outside the game folder, or (when asked to <paramref name="probe"/>) the file it names is not there (not probed in a network or device game folder).
    /// </summary>
    private string? CheckCore(string text, string folder, bool probe)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var (stored, outside) = NormalizeCore(text, folder);
        if (outside)
        {
            return _outsideMessage;
        }

        if (!probe || folder.Length == 0 || ProjectCardViewModel.IsNetworkOrDevicePath(folder))
        {
            return null;
        }

        return _probe.FileExists(Path.Combine(folder, stored ?? _oxideCoreFile)) ? null : "Oxide.Core.dll was not found there.";
    }

    /// <summary>
    /// The path to store for the pending Oxide.Core text, in the Core meaning (relative to the game folder; null for the default file or no text). Outside is true for an absolute
    /// path that is not inside the game folder, or when there is no game folder to be inside of.
    /// </summary>
    private static (string? Stored, bool Outside) NormalizeCore(string text, string folder)
    {
        if (text.Length == 0)
        {
            return (null, false);
        }

        if (!Path.IsPathRooted(text))
        {
            return (IsDefaultName(text) ? null : text, false);
        }

        if (folder.Length == 0)
        {
            return (null, true);
        }

        try
        {
            var root = Path.GetFullPath(folder);
            var full = Path.GetFullPath(text);
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(prefix, comparison))
            {
                return (null, true);
            }

            var relative = Path.GetRelativePath(root, full);

            return (IsDefaultName(relative) ? null : relative, false);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A path that cannot be made a full path cannot be shown to be inside the game folder.
            return (null, true);
        }
    }

    private static bool IsDefaultName(string path) => string.Equals(path, _oxideCoreFile, StringComparison.OrdinalIgnoreCase);

    private void Load(Project project)
    {
        _loading = true;
        try
        {
            Name = project.Name;
            GameFolder = project.TargetDirectory;
            OxideCorePath = project.OxideCorePath ?? string.Empty;
        }
        finally
        {
            _loading = false;
        }

        Revalidate(probe: false);
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (_disposed || _committing)
        {
            return;
        }

        var project = _session.Project;
        SetProperty(ref _verifyWhenPatching, project.VerifyWhenPatching, nameof(VerifyWhenPatching));
        if (!string.Equals(project.Name, _loaded.Name, StringComparison.Ordinal)
            || !string.Equals(project.TargetDirectory, _loaded.TargetDirectory, StringComparison.Ordinal)
            || !string.Equals(project.OxideCorePath, _loaded.OxideCorePath, StringComparison.Ordinal))
        {
            _loaded = project;
            Load(project);
        }
    }
}
