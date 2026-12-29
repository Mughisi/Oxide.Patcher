using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.App.ViewModels.Launcher;

/// <summary>
/// The launcher: the list of recent projects (newest first, filtered by <see cref="SearchText"/>) and the commands that open a project in an
/// editor window. At most one command runs at a time (<see cref="IsBusy"/>); one started meanwhile does nothing.
/// </summary>
/// <remarks>
/// Not thread-safe: every member is used from the UI thread. The commands do not use <c>ConfigureAwait(false)</c>: after each await they
/// touch properties and the collection and must resume on the caller's context.
/// </remarks>
public sealed partial class LauncherViewModel : ObservableObject
{
    private static readonly IReadOnlyList<FileTypeFilter> _projectFilters = [new("Oxide Patcher projects", "*.opproj;*.opj")];

    private readonly IRecentProjectsStore _recent;
    private readonly IFilePickerService _filePicker;
    private readonly IDialogService _dialogs;
    private readonly IWindowService _windows;
    private readonly TimeProvider _time;

    // Every recent project, newest first, as the store returned it; Projects is this list filtered.
    private List<ProjectCardViewModel> _all = [];

    /// <summary>
    /// Creates the view-model; call <see cref="LoadCommand"/> to fill the list.
    /// </summary>
    /// <param name="recent">The recent projects list.</param>
    /// <param name="filePicker">Asks for a project file.</param>
    /// <param name="dialogs">Asks the questions of the launcher.</param>
    /// <param name="windows">Opens the editor window.</param>
    /// <param name="timeProvider">The clock for the time a project is opened and for the cards' relative times.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public LauncherViewModel(
        IRecentProjectsStore recent,
        IFilePickerService filePicker,
        IDialogService dialogs,
        IWindowService windows,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(recent);
        ArgumentNullException.ThrowIfNull(filePicker);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _recent = recent;
        _filePicker = filePicker;
        _dialogs = dialogs;
        _windows = windows;
        _time = timeProvider;
    }

    /// <summary>
    /// The cards that match <see cref="SearchText"/>, newest first. The collection is created once and updated in place (cleared and refilled),
    /// so a binding to it keeps working.
    /// </summary>
    public ObservableCollection<ProjectCardViewModel> Projects { get; } = [];

    /// <summary>
    /// Filters <see cref="Projects"/> by a case-insensitive substring of a project's name or path; empty shows everything.
    /// </summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>
    /// True while a command is running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenFileCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>
    /// What went wrong in the last command, in one line; null when it went well.
    /// </summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private bool CanRun() => !IsBusy;

    // The command methods take no CancellationToken: the Toolkit would cancel the running command when it is started again, but here a second start must do nothing.

    /// <summary>
    /// Reads the recent projects list.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task LoadAsync() =>
        RunAsync(async () =>
        {
            var projects = await _recent.LoadAsync(CancellationToken.None);
            _all = [.. projects.Select(project => new ProjectCardViewModel(project, _time))];
            ApplyFilter();
        });

    /// <summary>
    /// Asks for a project file and opens it in an editor window.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task OpenFileAsync() =>
        RunAsync(async () =>
        {
            var path = await _filePicker.PickOpenFileAsync("Open project", _projectFilters);
            if (path is not null)
            {
                _ = await OpenPathAsync(path);
            }
        });

    /// <summary>
    /// Opens a card's project in an editor window. When the file no longer exists, offers to take the card off the list (no error).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task OpenAsync(ProjectCardViewModel card) =>
        RunAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(card);

            // A network or device path counts as present and is not probed: File.Exists on a dead share blocks the UI thread. The open then fails into its normal error handling.
            if (ProjectCardViewModel.IsNetworkOrDevicePath(card.Path) || File.Exists(card.Path))
            {
                _ = await OpenPathAsync(card.Path);
            }
            else if (await _dialogs.ConfirmAsync("Project not found", $"{card.Name} no longer exists. Remove it from the list?", "Remove", "Keep"))
            {
                await RemoveCardAsync(card);
            }
        });

    /// <summary>
    /// Takes a card's project off the recent list. The file is not touched.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task RemoveAsync(ProjectCardViewModel card) =>
        RunAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(card);

            await RemoveCardAsync(card);
        });

    /// <summary>
    /// Runs one command: does nothing when another is running, clears the error first, sets <see cref="IsBusy"/> for the duration and treats
    /// cancellation as no error. Any other exception reaches the caller.
    /// </summary>
    private async Task RunAsync(Func<Task> body)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        Error = null;
        try
        {
            await body();
        }
        catch (OperationCanceledException)
        {
            // The user (or the window closing) cancelled: not a problem to show.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Opens the project file at <paramref name="path"/> in an editor window, the same way a card or the Open command does (and adds it to the recent list). Used by the application when it
    /// is started with a project path. When it cannot open the file, <see cref="Error"/> says why; this does not throw for that.
    /// </summary>
    /// <param name="path">A <c>.opproj</c> or <c>.opj</c> file.</param>
    /// <returns>True when an editor window was opened; false when the file could not be opened or another command was running (then nothing was done).</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or white space.</exception>
    public async Task<bool> OpenProjectAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var opened = false;
        await RunAsync(async () => opened = await OpenPathAsync(path));

        return opened;
    }

    private async Task<bool> OpenPathAsync(string path)
    {
        ProjectSession session;
        try
        {
            session = await ProjectSession.OpenAsync(path, CancellationToken.None);
        }
        catch (ProjectOpenException ex)
        {
            Error = Describe(ex);

            return false;
        }

        var entry = RecentProject.Of(session, session.FilePath ?? Path.GetFullPath(path), _time.GetUtcNow());
        try
        {
            await _recent.AddAsync(entry, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The project opened; only the list could not be updated (a locked recent.json). The message shows if the launcher stays open.
            Error = RecentListError(ex);
        }

        await ListLoadProblemsAsync(session);
        _windows.OpenEditor(session);

        return true;
    }

    /// <summary>
    /// Lists what the loader skipped or could not read, before the editor shows the project without it.
    /// </summary>
    private async ValueTask ListLoadProblemsAsync(ProjectSession session)
    {
        var problems = session.LoadDiagnostics.Where(LoadProblems.MeansSomethingIsMissing).Select(LoadProblems.Describe).ToList();
        if (problems.Count == 0)
        {
            return;
        }

        var message = session.LostBySaving.IsEmpty
            ? "Part of the project could not be loaded."
            : "Part of the project could not be loaded. Saving asks first before it writes the files without it.";
        await _dialogs.ShowDetailsAsync("Project opened with problems", message, problems);
    }

    private async Task RemoveCardAsync(ProjectCardViewModel card)
    {
        try
        {
            await _recent.RemoveAsync(card.Path, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = RecentListError(ex);

            return;
        }

        _all.Remove(card);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var search = SearchText.Trim();
        Projects.Clear();
        foreach (var card in _all)
        {
            if (search.Length == 0
                || card.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || card.Path.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                Projects.Add(card);
            }
        }
    }

    private static string RecentListError(Exception ex) => "Could not update the recent projects list: " + OneLine(ex.Message);

    private static string Describe(ProjectOpenException ex)
    {
        var message = OneLine(ex.Message);
        var first = ex.Diagnostics.IsDefaultOrEmpty ? null : ex.Diagnostics.FirstOrDefault(static d => d.Severity == Severity.Error);

        return first is null || message.Contains(first.Message, StringComparison.Ordinal) ? message : $"{message} {OneLine(first.Message)}";
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
