using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// The editor window of one open project: the title (with a star when there are unsaved changes), the hook list, the open tabs, undo and redo, and the commands that save,
/// export and close. Every change of the project goes through <see cref="ApplyEdit"/>.
/// <para>
/// While Save, Save As, Export or Close is running (<see cref="IsBusy"/>), the other commands are disabled and <see cref="ApplyEdit"/> refuses.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread, where the commands resume after each await. Call <see cref="Dispose"/> when the window is closed.
/// </remarks>
public sealed partial class EditorViewModel : ObservableObject, IDisposable
{
    private readonly IDialogService _dialogs;
    private readonly ProjectSaveFlow _saveFlow;
    private readonly IWindowService _windows;
    private readonly IGameAssemblyService _assemblies;
    private readonly IGameCodeService? _code;
    private readonly IMethodPreviewService? _previews;
    private readonly IFilePickerService _filePicker;
    private readonly IDocsRunner _docsRunner;
    private readonly TimeProvider _clock;
    private bool _disposed;

    // True from the decision to close until the window has been closed: a patch that is writing is waited for, and no run may start meanwhile.
    private bool _closing;

    /// <summary>
    /// Creates the view-model of the editor of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="dialogs">Asks the questions of the editor.</param>
    /// <param name="filePicker">Asks for the files to save and export to.</param>
    /// <param name="windows">Closes the editor window.</param>
    /// <param name="assemblies">Finds the original methods of the game for the original IL beside the hook tabs.</param>
    /// <param name="runner">Runs the patch engine for <see cref="PatchRun"/>.</param>
    /// <param name="timeProvider">The clock of the hook editors (the default removal date of a new deprecation notice); null uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="clipboard">Where the patch log is copied to; null is a clipboard that cannot copy.</param>
    /// <param name="docsRunner">Writes the docs file for <see cref="GenerateDocsCommand"/>; null uses a <see cref="DocsRunner"/> that logs nothing.</param>
    /// <param name="recent">The recent projects list, which a file written by Save As is added to; null keeps no list.</param>
    /// <param name="code">
    /// The decompiled code of the game, shown beside the hook tabs and in the method tabs, and told when the game files change; null when nothing decompiles (the
    /// hook tabs then show the original IL only, and no method tab opens).
    /// </param>
    /// <param name="previews">Shows a method with the earlier hooks applied beside a hook editor and in the tab of a method; null shows the game's own only.</param>
    /// <param name="checks">Checks the project against the game files for <see cref="Review"/>; null checks nothing, and a check the user asks for fails.</param>
    /// <param name="refresher">Prepares the new game files for <see cref="Review"/>; null uses an <see cref="OriginalsRefresher"/>.</param>
    /// <param name="reviewCode">The old and new code of the hooks of <see cref="Review"/>; null shows none.</param>
    /// <param name="logger">Where a failed check of <see cref="Review"/> is logged; null logs nothing.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public EditorViewModel(
        ProjectSession session,
        IDialogService dialogs,
        IFilePickerService filePicker,
        IWindowService windows,
        IGameAssemblyService assemblies,
        IPatchRunner runner,
        TimeProvider? timeProvider = null,
        IClipboardService? clipboard = null,
        IDocsRunner? docsRunner = null,
        IRecentProjectsStore? recent = null,
        IGameCodeService? code = null,
        IMethodPreviewService? previews = null,
        IUpdateCheckService? checks = null,
        IOriginalsRefresher? refresher = null,
        IReviewCodeService? reviewCode = null,
        ILogger<EditorViewModel>? logger = null)
        : this(DiskFileSystemProbe.Instance, session, dialogs, filePicker, windows, assemblies, runner, timeProvider, clipboard, docsRunner, recent, code, previews,
            checks, refresher, reviewCode, logger)
    {
    }

    /// <summary>
    /// Creates the view-model with its own way of asking the disk whether a file exists (tests).
    /// </summary>
    internal EditorViewModel(
        IFileSystemProbe probe,
        ProjectSession session,
        IDialogService dialogs,
        IFilePickerService filePicker,
        IWindowService windows,
        IGameAssemblyService assemblies,
        IPatchRunner runner,
        TimeProvider? timeProvider = null,
        IClipboardService? clipboard = null,
        IDocsRunner? docsRunner = null,
        IRecentProjectsStore? recent = null,
        IGameCodeService? code = null,
        IMethodPreviewService? previews = null,
        IUpdateCheckService? checks = null,
        IOriginalsRefresher? refresher = null,
        IReviewCodeService? reviewCode = null,
        ILogger<EditorViewModel>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(filePicker);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(runner);

        Session = session;
        _dialogs = dialogs;
        _saveFlow = new ProjectSaveFlow(session, dialogs, filePicker, recent, timeProvider);
        _windows = windows;
        _assemblies = assemblies;
        _code = code;
        _previews = previews;
        _filePicker = filePicker;
        _docsRunner = docsRunner ?? new DocsRunner(NullLogger<PatchEngine>.Instance);
        _clock = timeProvider ?? TimeProvider.System;

        // The list subscribes to the session first, so by the time this view-model reacts to a change the rows are up to date (tabs look their hooks up there).
        HookList = new HookListViewModel(session);
        session.Changed += OnSessionChanged;
        HookList.PropertyChanged += OnHookListPropertyChanged;

        // The settings edit through ApplyEdit like the hook editors do; a failed hook of the patch run opens its tab.
        Settings = new ProjectSettingsViewModel(session, ApplyEdit, filePicker)
        {
            Layers = new LayerListViewModel(session, ApplyLayerEdit, dialogs, filePicker) { Announce = Announce, BeforeChange = CommitBeforeLayerChange },
        };
        PatchRun = new PatchRunViewModel(session, runner, dialogs, assemblies, null, probe, clipboard, _clock, code) { BeforeRun = CommitBeforeRun };
        PatchRun.GoToHookRequested += OnGoToHookRequested;
        PatchRun.PropertyChanged += OnPatchRunPropertyChanged;
        FailedHookMarker.Attach(PatchRun, HookList, Tabs);
        CodeBrowser = CreateCodeBrowser();
        Notice = AlignedNotice(session.CloneCategoriesAligned);
        Review = CreateReview(checks, refresher, reviewCode, logger);
        if (checks is not null)
        {
            PatchRun.CheckBeforeRun = Review.EnsureCheckedAsync;
            PatchRun.UnverifiedHooksQuestion = Review.UnverifiedHooksQuestion;
        }

        // Last: the check can end at once, and its result edits the project.
        StartupCheck = checks is not null && PatchRun.DisabledReason is null ? RunStartupCheckAsync(probe) : Task.CompletedTask;
    }

    /// <summary>
    /// The open project.
    /// </summary>
    public ProjectSession Session { get; }

    /// <summary>
    /// The hook list.
    /// </summary>
    public HookListViewModel HookList { get; }

    /// <summary>
    /// The patch run: runs the engine over the project and shows the hooks it could not apply.
    /// </summary>
    public PatchRunViewModel PatchRun { get; }

    /// <summary>
    /// The project settings: name, game folder and Oxide.Core path.
    /// </summary>
    public ProjectSettingsViewModel Settings { get; }

    /// <summary>
    /// The browser over the code of the game; null when the editor has nothing that decompiles. Nothing is read until its load command runs.
    /// </summary>
    public CodeBrowserViewModel? CodeBrowser { get; }

    /// <summary>
    /// The open tabs, in the order they were opened.
    /// </summary>
    public ObservableCollection<EditorTab> Tabs { get; } = [];

    /// <summary>
    /// The tab that is in front; null when no tab is open.
    /// </summary>
    [ObservableProperty]
    public partial EditorTab? SelectedTab { get; set; }

    /// <summary>
    /// True while Save, Save As, Export or Close is running.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveAsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportLegacyCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(UndoCommand))]
    [NotifyCanExecuteChangedFor(nameof(RedoCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateDocsCommand))]
    public partial bool IsBusy { get; private set; }

    /// <summary>
    /// What went wrong in the last command or edit, in one line; null when it went well.
    /// </summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    /// <summary>
    /// Something the user should know about the last command although it went well, in one line; null when there is nothing.
    /// </summary>
    [ObservableProperty]
    public partial string? Notice { get; private set; }

    /// <summary>
    /// The window title: the project name, followed by a star when there are unsaved changes.
    /// </summary>
    public string Title => Session.IsDirty ? Session.DisplayName + "*" : Session.DisplayName;

    /// <summary>
    /// Whether the project has unsaved changes.
    /// </summary>
    public bool IsDirty => Session.IsDirty;

    /// <summary>
    /// The file the project was opened from or last saved to.
    /// </summary>
    public string? FilePath => Session.FilePath;

    /// <summary>
    /// How many hooks the hook list has: the hooks of the project, disabled ones included.
    /// </summary>
    public int HookCount => HookList.TotalCount;

    /// <summary>
    /// The one way to change the project from the editor: runs <paramref name="edit"/> on the current project and records the result for undo. Returns false, changing nothing,
    /// while a save runs, when the edit changes nothing, or when it throws an <see cref="InvalidOperationException"/>, whose message <see cref="Error"/> shows.
    /// </summary>
    /// <param name="description">What the edit does, for undo.</param>
    /// <param name="edit">Maps the current project to the edited one, normally with a <see cref="HookEdits"/> function.</param>
    /// <returns>True when the project was changed.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="edit"/> returned null.</exception>
    public bool ApplyEdit(string description, Func<Project, Project> edit)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(edit);

        if (IsBusy)
        {
            Error = _busyMessage;

            return false;
        }

        ClearMessages();
        Project next;
        try
        {
            next = edit(Session.Project);
        }
        catch (InvalidOperationException ex)
        {
            Error = OneLine(ex.Message);

            return false;
        }

        if (next is null)
        {
            throw new InvalidOperationException($"The edit '{description}' returned no project.");
        }

        if (ReferenceEquals(next, Session.Project) || next.Equals(Session.Project))
        {
            return false;
        }

        Session.Apply(description, _ => next);

        return true;
    }

    /// <summary>
    /// The one way to change the list of layer files from the editor (<see cref="ProjectSession.ApplyLayers"/>), with the refusals of <see cref="ApplyEdit"/>: false, changing
    /// nothing, while a save runs, when the edit changes nothing, or when the session refuses the new list (<see cref="Error"/> says why). What is typed and not applied is
    /// committed first (<see cref="CommitPendingEdits"/>). <see cref="Notice"/> says how many clone categories the new list made differ and were matched again.
    /// </summary>
    /// <param name="description">What the edit does, for undo.</param>
    /// <param name="edit">Maps the current list to the edited one.</param>
    /// <returns>True when the list was changed.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public bool ApplyLayerEdit(string description, Func<LayerStack, LayerStack> edit)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(edit);

        if (IsBusy)
        {
            Error = _busyMessage;

            return false;
        }

        ClearMessages();
        _ = CommitPendingEdits();
        try
        {
            var before = Session.Layers;
            var after = edit(before);
            if (before.Equals(after))
            {
                return false;
            }

            if (AlignedNotice(Session.ApplyLayers(description, _ => after)) is { } aligned)
            {
                Announce(aligned);
            }

            return true;
        }
        catch (InvalidOperationException ex)
        {
            Error = OneLine(ex.Message);

            return false;
        }
    }

    // What is typed goes into the project before the list of layer files changes. The titles of the tabs that still hold text and would get another editor, or none,
    // because their hook would come from another file or be gone.
    private List<string> CommitBeforeLayerChange(Func<LayerStack, LayerStack> edit)
    {
        if (IsBusy)
        {
            return [];
        }

        _ = CommitPendingEdits();
        var now = Session.Project;
        var next = now with { Layers = edit(Session.Layers).Layers };

        return
        [
            .. Tabs
                .Where(tab => tab.Content is HookEditorViewModel { HoldsText: true } editor
                    && !ReferenceEquals(HookEdits.Find(now, editor.Id)?.Layer, HookEdits.Find(next, editor.Id)?.Layer))
                .Select(static tab => tab.Title),
        ];
    }

    /// <summary>
    /// Stops following the session and the list, cancels a patch run, a docs run and a check of <see cref="Review"/> in progress, disposes the settings and the editors of the open tabs (the tabs stay in <see cref="Tabs"/>). Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Session.Changed -= OnSessionChanged;
        HookList.PropertyChanged -= OnHookListPropertyChanged;
        PatchRun.GoToHookRequested -= OnGoToHookRequested;
        PatchRun.PropertyChanged -= OnPatchRunPropertyChanged;
        _freed?.TrySetResult();
        _docsRun?.Cancel();
        PatchRun.Dispose();
        Review.PropertyChanged -= OnReviewPropertyChanged;
        Review.Dispose();
        CodeBrowser?.Dispose();
        Settings.Dispose();
        HookList.Dispose();
        foreach (var tab in Tabs)
        {
            DisposeContent(tab);
        }
    }

    /// <summary>
    /// Reads again from disk what the settings and the patch run depend on (the game folder and the Oxide.Core file), and starts <see cref="GameFilesCheck"/> without waiting for it.
    /// The editor window calls it when it is activated, as files may have changed meanwhile.
    /// </summary>
    public void Refresh()
    {
        if (!_disposed)
        {
            Settings.Refresh();
            PatchRun.Refresh();
            CheckGameFiles();
        }
    }

    // Opening the project may have changed it (ProjectSession.OpenAsync): the user is told what, and can undo it.
    private static string? AlignedNotice(int clones) => clones switch
    {
        0 => null,
        1 => "1 clone category now matches its first hook",
        _ => string.Create(CultureInfo.InvariantCulture, $"{clones} clone categories now match their first hook"),
    };

    // What a change of the layer files says of itself goes in front of what ApplyLayerEdit already said about it.
    private void Announce(string text) => Notice = Notice is null ? text : $"{text} · {Notice}";

    private bool CanRun() => !IsBusy;

    private bool CanUndoNow() => !IsBusy && Session.CanUndo;

    private bool CanRedoNow() => !IsBusy && Session.CanRedo;

    /// <summary>
    /// Brings the tab of a hook to the front, opening it first when it is not open. A hook the project does not have is ignored.
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand]
    private void OpenHook(HookId id)
    {
        if (HookList.Find(id) is not { } row)
        {
            return;
        }

        // The user asked to see this hook: open the groups that hold its row (a no-op when it is selected already, which does not raise anything).
        HookList.Reveal(row);
        var tabId = TabId.ForHook(id);
        var tab = Tabs.FirstOrDefault(existing => existing.Id == tabId);
        if (tab is null)
        {
            tab = new EditorTab(tabId, row.HookName, CreateEditor(id, row.Kind));
            Tabs.Add(tab);
            SelectedTab = tab;
            StartOriginalCode(tab.Content);

            return;
        }

        SelectedTab = tab;
    }

    /// <summary>
    /// Creates the editor of a hook: the kind of the hook decides which one. The editor edits through <see cref="ApplyEdit"/>. It gets a pane of the method's
    /// decompiled code and original IL (not started yet: <see cref="StartOriginalCode"/> does that when its tab is shown).
    /// </summary>
    private HookEditorViewModel CreateEditor(HookId id, HookKind kind)
    {
        HookEditorViewModel editor = kind switch
        {
            HookKind.Simple => new SimpleHookEditorViewModel(id, Session, ApplyEdit, _dialogs, _clock) { OriginalCode = CreateCodePane(id), OriginalIl = CreateLoneIlViewer(id), Announce = Announce },
            HookKind.Modify => new ModifyHookEditorViewModel(id, Session, ApplyEdit, _dialogs) { OriginalCode = CreateCodePane(id), OriginalIl = CreateLoneIlViewer(id), Announce = Announce },
            HookKind.CSharp => new CSharpHookViewModel(id, Session, ApplyEdit, _dialogs) { OriginalCode = CreateCodePane(id), OriginalIl = CreateLoneIlViewer(id), Announce = Announce },
            _ => new InitOxideHookViewModel(id, Session, ApplyEdit, _dialogs) { OriginalCode = CreateCodePane(id), Announce = Announce },
        };

        editor.Chain = CreateChain(id);

        // An editor made after a run shows what the run said, like the row of the list.
        editor.HasFailed = HookList.Find(id) is { Failed: true };

        return editor;
    }

    private MethodCodeViewModel? CreateCodePane(HookId id)
    {
        if (_code is null)
        {
            return null;
        }

        var pane = MethodCodeViewModel.ForHook(id, Session, _code, _assemblies, _previews);
        pane.HaveGameFilesChangedAsync = HaveGameFilesChangedAsync;
        pane.GoToHookRequested += OnGoToHookRequested;

        return pane;
    }

    // Without anything that decompiles there is no code pane, and a Simple or Modify hook gets the IL viewer on its own.
    private MethodListingViewModel? CreateLoneIlViewer(HookId id) => _code is null ? new MethodListingViewModel(id, Session, _assemblies) : null;

    /// <summary>
    /// Starts the code pane (or the lone IL viewer) of a tab's editor: the first load happens when the tab opens, not when the editor is made.
    /// </summary>
    private static void StartOriginalCode(object? content)
    {
        if (content is not HookEditorViewModel editor)
        {
            return;
        }

        if (editor.OriginalCode is { } pane)
        {
            // It loads its IL viewer too.
            pane.LoadCommand.Execute(null);
        }
        else
        {
            editor.OriginalIl?.LoadCommand.Execute(null);
        }
    }

    private void DisposeContent(EditorTab tab)
    {
        var pane = tab.Content switch
        {
            MethodCodeViewModel method => method,
            HookEditorViewModel editor => editor.OriginalCode,
            _ => null,
        };
        if (pane is not null)
        {
            pane.HaveGameFilesChangedAsync = null;
            pane.HookRequested -= OnHookRequested;
            pane.GoToHookRequested -= OnGoToHookRequested;
        }

        // The settings and the review are the shell's own: they follow the project whether their tab is open or not.
        if (!ReferenceEquals(tab.Content, Settings) && !ReferenceEquals(tab.Content, Review))
        {
            (tab.Content as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Closes a tab and brings its neighbour to the front. A hook editor's pending text is committed first; when a value cannot be applied the user is asked whether to discard it,
    /// and declining keeps the tab.
    /// </summary>
    /// <param name="tab">The tab to close; null, or a tab that is not open, is ignored.</param>
    /// <returns>A task that completes when the tab is closed or the user kept it.</returns>
    [RelayCommand]
    private async Task CloseTabAsync(EditorTab? tab)
    {
        if (tab is not null && Tabs.Contains(tab))
        {
            _ = await TryCloseTabAsync(tab);
        }
    }

    /// <summary>
    /// Closes every tab but one, which comes to the front. Each is closed as <see cref="CloseTabCommand"/> closes it, in the order of the tabs; the first one that is
    /// kept (the user declined to discard its pending value, or it cannot be applied because a save runs) ends it, and the tabs after it stay.
    /// </summary>
    /// <param name="tab">The tab to keep; null, or a tab that is not open, is ignored.</param>
    /// <returns>A task that completes when the tabs are closed or one of them was kept.</returns>
    [RelayCommand]
    private async Task CloseOtherTabsAsync(EditorTab? tab)
    {
        if (tab is null || !Tabs.Contains(tab))
        {
            return;
        }

        SelectedTab = tab;
        foreach (var id in Tabs.Select(static existing => existing.Id).Where(id => id != tab.Id).ToArray())
        {
            if (_disposed || (Tabs.FirstOrDefault(existing => existing.Id == id) is { } other && !await TryCloseTabAsync(other)))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Closes an open tab by the rules of <see cref="CloseTabCommand"/>; false when it was kept.
    /// </summary>
    private async Task<bool> TryCloseTabAsync(EditorTab tab)
    {
        if (tab.Content is HookEditorViewModel editor)
        {
            // While a save runs the typed text can be neither applied nor judged, so the tab stays.
            if (IsBusy && editor.HasPendingEdits)
            {
                Error = _busyMessage;

                return false;
            }

            _ = editor.Commit();
            if (editor.HasPendingEdits
                && !await _dialogs.ConfirmAsync("Close hook editor", $"'{tab.Title}' holds a value that can't be applied yet. Discard it and close the tab?", "Discard", "Keep editing"))
            {
                return false;
            }
        }
        else if (ReferenceEquals(tab.Content, Settings) && !await LeaveSettingsAsync())
        {
            return false;
        }

        // The commit can have replaced the tab (a renamed hook gets a new EditorTab around the same editor), and the question took time: look the tab up again.
        var open = Tabs.FirstOrDefault(existing => existing.Id == tab.Id);
        if (open is null)
        {
            return true;
        }

        RemoveTabAt(Tabs.IndexOf(open));
        if (HookList.SelectedItem is { } selected && selected.Id == tab.HookId)
        {
            HookList.SelectedItem = null;
        }

        return true;
    }

    /// <summary>
    /// Applies what is typed in the settings before their tab closes, or asks before discarding what cannot be applied; false keeps the tab.
    /// </summary>
    private async Task<bool> LeaveSettingsAsync()
    {
        if (IsBusy && Settings.HasPendingEdits)
        {
            Error = _busyMessage;

            return false;
        }

        _ = Settings.Commit();
        if (!Settings.HasPendingEdits)
        {
            return true;
        }

        if (!await _dialogs.ConfirmAsync("Close project settings", "Project settings holds a value that can't be applied yet. Discard it and close the tab?", "Discard", "Keep editing"))
        {
            return false;
        }

        Settings.CommitWhatIsValid();
        Settings.Discard();

        return true;
    }

    // Called before a patch run: commits what is typed so that the run matches what the user sees, and refuses the run while a save runs. An accepted run drops the messages
    // of the command before it.
    private bool CommitBeforeRun()
    {
        if (_closing)
        {
            return false;
        }

        if (IsGeneratingDocs)
        {
            Error = _docsRunningMessage;

            return false;
        }

        if (Review.IsPreparing)
        {
            Error = _preparingRunMessage;

            return false;
        }

        // Before the commit, so that what the commit has to say stays. Not when it is going to refuse (a save runs and text is waiting for it).
        if (!IsBusy || !AnythingPending())
        {
            ClearMessages();
        }

        if (CommitPendingEdits() != PendingEditsOutcome.Busy)
        {
            return true;
        }

        Error = _busyRunMessage;

        return false;
    }

    private void RemoveTabAt(int index)
    {
        var wasSelected = ReferenceEquals(Tabs[index], SelectedTab);
        var removed = Tabs[index];
        Tabs.RemoveAt(index);
        DisposeContent(removed);
        if (wasSelected)
        {
            SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        }
    }

    /// <summary>
    /// Closes the tabs whose hook is gone (a delete, or an undo, can remove a hook), renames the tabs whose hook has a new name and gives a new editor to a tab whose hook
    /// changed kind (a conversion, or its undo) or now comes from another layer (the version on top was deleted, or its undo). A tab that changes is replaced by a new <see cref="EditorTab"/> at the same index, and stays selected
    /// when it was; the editor it leaves is disposed. A tab whose content is not a hook editor keeps it. Method and type tabs are not touched: they are not about
    /// a hook.
    /// </summary>
    private void SyncTabs()
    {
        for (var i = Tabs.Count - 1; i >= 0; i--)
        {
            var tab = Tabs[i];

            if (tab.HookId is not { } id)
            {
                continue;
            }

            // The project is the source of truth for whether the hook exists, its kind and its name (the topmost occurrence, like the editors and the edits).
            if (HookEdits.Find(Session.Project, id) is not { Hook: { } hook, Layer: { } layer })
            {
                RemoveTabAt(i);
                continue;
            }

            var content = tab.Content is HookEditorViewModel editor && !editor.IsEditorOf(hook, layer) ? CreateEditor(id, HookEdits.KindOf(hook)) : tab.Content;
            if (string.Equals(tab.Title, hook.HookName, StringComparison.Ordinal) && ReferenceEquals(content, tab.Content))
            {
                continue;
            }

            var replacement = tab with { Title = hook.HookName, Content = content };
            var wasSelected = ReferenceEquals(tab, SelectedTab);
            Tabs[i] = replacement;
            if (wasSelected)
            {
                SelectedTab = replacement;
            }

            if (!ReferenceEquals(content, tab.Content))
            {
                DisposeContent(tab);
                StartOriginalCode(content);
            }
        }
    }

    private void OnHookListPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HookListViewModel.SelectedItem) && HookList.SelectedItem is { } selected)
        {
            OpenHook(selected.Id);
        }
        else if (e.PropertyName == nameof(HookListViewModel.TotalCount))
        {
            OnPropertyChanged(nameof(HookCount));
            OnPropertyChanged(nameof(ProjectCounts));
        }
    }

    private void OnGoToHookRequested(object? sender, HookId id) => OpenHook(id);

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(FilePath));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        SyncTabs();
        RaiseProjectSummary();
    }

    /// <summary>
    /// Takes back the last edit.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUndoNow))]
    private void Undo()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();
        Session.Undo();
    }

    /// <summary>
    /// Applies the last undone edit again.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRedoNow))]
    private void Redo()
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();
        Session.Redo();
    }

    /// <summary>
    /// Saves the project where it is. A project that was opened from a bare legacy <c>.opj</c> asks for a new file first, like Save As. Pending text goes in; a value that cannot be applied refuses it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task SaveAsync() => RunAsync(async settled => await GuardedAsync(settled, "Save project", () => _saveFlow.SaveAsync(CancellationToken.None)));

    /// <summary>
    /// Asks for a new <c>.opproj</c> and saves the project there. Pending text goes in; a value that cannot be applied refuses it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task SaveAsAsync() => RunAsync(async settled => await GuardedAsync(settled, "Save project as", () => _saveFlow.SaveAsAsync(CancellationToken.None)));

    /// <summary>
    /// Asks for a legacy <c>.opj</c> and writes the project there; the project itself is not saved or changed (pending text is committed to it first). A value that cannot be applied refuses it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task ExportLegacyAsync() => RunAsync(async settled => await GuardedAsync(settled, "Export as legacy .opj", () => _saveFlow.ExportLegacyAsync(CancellationToken.None)));

    /// <summary>
    /// Closes the editor window, asking first when there are unsaved changes or a value that cannot be applied; after Save it closes only once the save completed.
    /// A patch writing into the game folder is cancelled and waited for first, as a write that dies with the process leaves the folder half patched. A preparation
    /// of new game files is waited for before anything is asked.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private async Task CloseAsync()
    {
        if (!await WaitForPreparationAsync())
        {
            return;
        }

        await RunAsync(async settled =>
        {
            if (settled && !Session.IsDirty)
            {
                if (await ConfirmCancellingRunAsync())
                {
                    await CloseWindowAsync();
                }

                return;
            }

            switch (await _dialogs.AskToSaveAsync(Session.DisplayName))
            {
                case SaveChoice.Discard:
                    await CloseWindowAsync();
                    break;
                case SaveChoice.Save:
                    if (await GuardedAsync(settled, "Save project", () => _saveFlow.SaveAsync(CancellationToken.None)))
                    {
                        await CloseWindowAsync();
                    }

                    break;
                default:
                    break;
            }
        });
    }

    /// <summary>
    /// Closing cancels what is running, and a clean project has no other question on the way out: so this one is asked, with no as the default.
    /// </summary>
    private async ValueTask<bool> ConfirmCancellingRunAsync()
    {
        var running = PatchRun.HasInPlaceRun ? "A patch is running."
            : PatchRun.IsRunning ? (PatchRun.IsVerifyRun ? "A verify run is going." : "A patch is running.")
            : IsGeneratingDocs ? _docsRunningMessage
            : null;

        return running is null
            || await _dialogs.ConfirmAsync("Close project", running + " Closing the project cancels it.", "Close project", "Keep open", ConfirmDefault.Cancel);
    }

    /// <summary>
    /// Closes the window once nothing of this editor is writing into the game folder any more; a write that could not be undone is told before the window goes.
    /// </summary>
    private async Task CloseWindowAsync()
    {
        _closing = true;
        try
        {
            if (await PatchRun.StopWritingAsync() is { } problem)
            {
                await _dialogs.ShowErrorAsync("Patch the game", problem);
            }

            _windows.CloseEditor(Session);
        }
        finally
        {
            _closing = false;
        }
    }

    /// <summary>
    /// Runs one command: does nothing when another is running, clears the messages first, commits what is pending (before <see cref="IsBusy"/> is set: the shell refuses edits while it is) and
    /// hands the body whether nothing is left pending, sets <see cref="IsBusy"/> for the duration and treats cancellation as no error. Any other exception reaches the caller.
    /// </summary>
    private async Task RunAsync(Func<bool, Task> body)
    {
        if (IsBusy)
        {
            return;
        }

        ClearMessages();
        var settled = CommitPendingEdits() == PendingEditsOutcome.Committed;
        IsBusy = true;
        try
        {
            await body(settled);
        }
        catch (OperationCanceledException)
        {
            // Nothing cancels these commands today; if something does, it is not a problem to show.
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Runs a step of the save flow, or, when a value cannot be applied (<paramref name="settled"/> is false), tells the user and does nothing. True when the flow completed.
    /// </summary>
    private async Task<bool> GuardedAsync(bool settled, string title, Func<Task<SaveOutcome>> step)
    {
        if (settled)
        {
            return await ShowAsync(step());
        }

        await RefusePendingAsync(title);

        return false;
    }

    /// <summary>
    /// Waits for a run of the save flow and shows what it came to: its error and notice replace the messages. True when the flow completed.
    /// </summary>
    private async Task<bool> ShowAsync(Task<SaveOutcome> run)
    {
        var outcome = await run;
        Error = outcome.Error;

        // What committing the typed text said (a moved hook) stays behind what the run says.
        Notice = Notice is null ? outcome.Notice : outcome.Notice is null ? Notice : $"{outcome.Notice} · {Notice}";

        return outcome.Completed;
    }

    private void ClearMessages()
    {
        Error = null;
        Notice = null;
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
