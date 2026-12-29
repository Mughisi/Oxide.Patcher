using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.ViewModels.Patching;

/// <summary>
/// Runs the patch engine over the project in the background and shows what came of it: the hooks that were not applied, the diagnostics, the counts, the time and the log.
/// <para>
/// A run uses the project as it was when it started; while the project differs from that, the results are <see cref="PatchRunState.Stale"/>. Starting a run cancels the one
/// in progress, and a cancelled or superseded run shows no results (only what it had already written).
/// </para>
/// <para>
/// <see cref="RunCommand"/> writes the patched assemblies into the game folder, all of the run or none of it; <see cref="VerifyCommand"/> writes nothing. The user confirms
/// the first write to a game folder and the replacing of files that may be a newer game build. A run waits for an earlier one that is still writing.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: create and use it on the UI thread. Call <see cref="Dispose"/> when the editor closes; it cancels a run in progress.
/// </remarks>
public sealed partial class PatchRunViewModel : ObservableObject, IDisposable
{
    private const string _gameFolderReason = "Set the game folder in Project settings.";
    private const string _defaultOxideCore = "Oxide.Core.dll";
    private const string _oxideCoreReason = "Set the Oxide.Core.dll path in Project settings.";
    private const string _cancellingWrite = "Cancelling... (a write that has already started is finished first)";
    private const string _logNotCopied = "The log could not be copied.";
    private const string _starting = GameFolderLock.StartingStage;
    private const string _waitingForAnswer = "Waiting for your answer...";
    private const string _checkingStage = "Checking for a game update...";
    private const string _folderChanged = "The game folder of the project changed while it was being checked. Run the patch again.";
    private const string _outOfPlaceDeclined = "Nothing was written: you chose not to patch hooks at their old positions";
    private const string _waitingForWrite = "Waiting for the previous patch to finish writing...";

    // How long the lines a run reports are collected before the log shows them: the engine reports hundreds a second.
    private static readonly TimeSpan _logPause = TimeSpan.FromMilliseconds(50);

    private readonly ProjectSession _session;
    private readonly IPatchRunner _runner;
    private readonly IDialogService _dialogs;
    private readonly IGameAssemblyService _assemblies;
    private readonly IGameCodeService? _code;
    private readonly Func<Action<PatchProgress>, IProgress<PatchProgress>> _progressFactory;
    private readonly IFileSystemProbe _probe;
    private readonly IClipboardService _clipboard;
    private readonly TimeProvider _clock;

    // The game folder (full path) the user confirmed for an in-place run: asked once per folder in a row, so another folder is never written without a question that names it.
    private string? _confirmedFolder;

    // The last in-place run whose outcome is not published yet; it may still be writing. A run started meanwhile (it supersedes that run, which cannot stop once it writes) waits for it, so two
    // runs never write the game folder at the same time, and says what it wrote.
    private InPlaceWork? _lastWrite;

    // What a superseded in-place run wrote, until a run is published that can say it.
    private (string Text, int Patched)? _earlierWrite;

    // True while the editor closes and waits for the write: nothing may start.
    private bool _stopping;

    // The answer of the last look at the disk, and the project values it was made for: the reason is not worked out again on every read or every change of the project.
    private string? _disabledReason;
    private string? _seenFolder;
    private string? _seenCore;

    // The run that owns the state: set when a run starts, cleared when it ends. Anything that is not it is a superseded run.
    private Run? _active;
    private Project? _resultProject;
    private bool _disposed;

    // What the last published run came to, for the summary of the panel, and the text of its verification.
    private string _outcomes = string.Empty;
    private string _verified = string.Empty;

    /// <summary>
    /// Creates the view-model of the patch run of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project; the view-model follows its changes.</param>
    /// <param name="runner">Runs the engine.</param>
    /// <param name="dialogs">Asks for the confirmation before the first in-place run.</param>
    /// <param name="assemblies">The cache of the game's pristine assemblies; invalidated after a run that wrote files.</param>
    /// <remarks>The clipboard is not available: <see cref="CopyLogCommand"/> reports that the log could not be copied. The clock is <see cref="TimeProvider.System"/>.</remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public PatchRunViewModel(ProjectSession session, IPatchRunner runner, IDialogService dialogs, IGameAssemblyService assemblies)
        : this(session, runner, dialogs, assemblies, null, null, null, null)
    {
    }

    /// <summary>
    /// Creates the view-model of the patch run of <paramref name="session"/> and starts following it.
    /// </summary>
    /// <param name="session">The open project; the view-model follows its changes.</param>
    /// <param name="runner">Runs the engine.</param>
    /// <param name="dialogs">Asks for the confirmation before the first in-place run.</param>
    /// <param name="assemblies">The cache of the game's pristine assemblies; invalidated after a run that wrote files.</param>
    /// <param name="clipboard">Where <see cref="CopyLogCommand"/> puts the log.</param>
    /// <param name="timeProvider">The clock of the start time in the log; null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="timeProvider"/> is null.</exception>
    public PatchRunViewModel(ProjectSession session, IPatchRunner runner, IDialogService dialogs, IGameAssemblyService assemblies, IClipboardService clipboard, TimeProvider? timeProvider = null)
        : this(session, runner, dialogs, assemblies, null, null, clipboard ?? throw new ArgumentNullException(nameof(clipboard)), timeProvider)
    {
    }

    /// <summary>
    /// Creates the view-model with its own way of delivering progress (a test delivers it at once instead of through the synchronization context).
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="runner">Runs the engine.</param>
    /// <param name="dialogs">Asks for the confirmation before the first in-place run.</param>
    /// <param name="assemblies">The cache of the game's pristine assemblies; invalidated after a run that wrote files.</param>
    /// <param name="progressFactory">Makes the <see cref="IProgress{T}"/> of a run from the handler that sets the properties; null makes a <see cref="Progress{T}"/>, which posts to the context it was made on.</param>
    /// <param name="probe">Answers whether the Oxide.Core file exists; null asks the disk.</param>
    /// <param name="clipboard">Where <see cref="CopyLogCommand"/> puts the log; null is a clipboard that cannot copy.</param>
    /// <param name="timeProvider">The clock of the start time in the log; null uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="code">The decompiled code of the game, invalidated with <paramref name="assemblies"/>; null when nothing decompiles.</param>
    internal PatchRunViewModel(
        ProjectSession session,
        IPatchRunner runner,
        IDialogService dialogs,
        IGameAssemblyService assemblies,
        Func<Action<PatchProgress>, IProgress<PatchProgress>>? progressFactory,
        IFileSystemProbe? probe = null,
        IClipboardService? clipboard = null,
        TimeProvider? timeProvider = null,
        IGameCodeService? code = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(assemblies);

        _session = session;
        _runner = runner;
        _dialogs = dialogs;
        _assemblies = assemblies;
        _code = code;
        _progressFactory = progressFactory ?? (static handler => new Progress<PatchProgress>(handler));
        _probe = probe ?? DiskFileSystemProbe.Instance;
        _clipboard = clipboard ?? new UnavailableClipboardService();
        _clock = timeProvider ?? TimeProvider.System;
        _session.Changed += OnSessionChanged;
        Refresh();
    }

    /// <summary>
    /// Called at the very start of a run, before the project is looked at: the shell commits there what the user has typed but not committed yet, so the run belongs to the project the user sees.
    /// What cannot be applied because the value is invalid is not part of the run. Returns false when the run must not start at all (the shell cannot take the typed text now and says so itself).
    /// </summary>
    internal Func<bool>? BeforeRun { get; set; }

    /// <summary>
    /// Awaited before the engine reads the project: the shell checks the project against the game files there, which can flag hooks, and the run takes the project as
    /// it is afterwards. Its result is false when no check gave a result the run can go by. The token is that of the run; cancelling it ends the wait.
    /// </summary>
    internal Func<CancellationToken, Task<bool>>? CheckBeforeRun { get; set; }

    /// <summary>
    /// What to ask before a run writes the hooks of that project, because some of them may be out of place; null when there is nothing to ask. It gets the result of
    /// <see cref="CheckBeforeRun"/>.
    /// </summary>
    internal Func<ResolvedProject, bool, string?>? UnverifiedHooksQuestion { get; set; }

    /// <summary>
    /// Raised when the user asks to see a hook of the results (<see cref="GoToHookCommand"/>); the shell opens its tab.
    /// </summary>
    public event EventHandler<HookId>? GoToHookRequested;

    /// <summary>
    /// True from the start of a run until it has ended (finished, failed, or stopped after a cancel). The Run command stays enabled: starting a run cancels this one.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand), nameof(CopyLogCommand))]
    public partial bool IsRunning { get; private set; }

    /// <summary>
    /// How far the engine is in the current stage (see <see cref="ProgressTotal"/>); the values of the last report of the run that is going or of the last run.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSummary))]
    public partial int ProgressDone { get; private set; }

    /// <summary>
    /// How many steps the current stage has.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSummary))]
    public partial int ProgressTotal { get; private set; }

    /// <summary>
    /// The name of the stage the engine reports (for example <c>Applying hooks</c>); <c>Cancelling...</c> after Cancel, until the engine stops.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSummary))]
    public partial string Stage { get; private set; } = string.Empty;

    /// <summary>
    /// Where the run is.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSummary), nameof(VerifierText), nameof(ResultNote))]
    public partial PatchRunState State { get; private set; }

    /// <summary>
    /// Why the last run failed, in one line, when <see cref="State"/> is <see cref="PatchRunState.Failed"/>; otherwise null. A failed copy of the log does not use it (see <see cref="CopyError"/>).
    /// </summary>
    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>
    /// Why <see cref="RunCommand"/> is disabled: the game folder of the project is not set, or the Oxide.Core file the engine reads is not there (<c>Oxide.Core.dll</c> in the game folder, or the
    /// project's <see cref="Project.OxideCorePath"/> relative to it); null when it can run. The answer is kept: the disk is looked at when the view-model is created, when the game folder or the
    /// Oxide.Core path of the project change, on <see cref="Refresh"/> and when a run is started, never when this is read and never for another change of the project. A network or device game
    /// folder is not probed and counts as having it.
    /// </summary>
    public string? DisabledReason => _disabledReason;

    /// <summary>
    /// How many hooks, modifiers and fields were not applied, plus the problems that belong to none of them (the report's count); 0 until a run completes.
    /// </summary>
    [ObservableProperty]
    public partial int Problems { get; private set; }

    /// <summary>
    /// How many warnings the run reported.
    /// </summary>
    [ObservableProperty]
    public partial int Warnings { get; private set; }

    /// <summary>
    /// How long the last completed run took; null when there is none.
    /// </summary>
    [ObservableProperty]
    public partial TimeSpan? Elapsed { get; private set; }

    /// <summary>
    /// The rows of the Problems tab (<see cref="PatchProblems.Of"/>) of the last completed run. Empty while a run is going and after a run that published no results.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<PatchProblem> ProblemRows { get; private set; } = [];

    /// <summary>
    /// The line beside the tabs of the panel: which run is going and how far it is, or what the last one came to (<c>Patch done: 2 failed, 7 skipped</c>,
    /// <c>Verify done, nothing written: no problems</c>), with a note when the project has changed since; empty before the first run.
    /// </summary>
    public string PanelSummary
    {
        get
        {
            var run = IsVerifyRun ? "Verify" : "Patch";

            return State switch
            {
                PatchRunState.Running => Running(run),
                PatchRunState.Completed => Done(),
                PatchRunState.Stale => Done() + " (out of date: the project changed after this run)",
                PatchRunState.Cancelled => "Cancelled.",
                PatchRunState.Failed => $"{run} failed.",
                _ => string.Empty,
            };
        }
    }

    /// <summary>
    /// <see cref="ResultSummary"/> as the panel shows it under the tabs: empty when <see cref="PanelSummary"/> says all of it already, as for the result of a verify run.
    /// </summary>
    public string ResultNote => PanelSummary.StartsWith(ResultSummary, StringComparison.Ordinal) ? string.Empty : ResultSummary;

    /// <summary>
    /// The text of the ILVerify tab: what ILVerify found and what it did not check in the last completed run, that it was off for the run or did not run
    /// (<see cref="PatchProblems.VerifierText"/>), or why there is nothing to show.
    /// </summary>
    public string VerifierText => State switch
    {
        PatchRunState.Running => "Still running.",
        PatchRunState.Cancelled => "The run was cancelled: there are no results.",
        PatchRunState.Failed => "The run failed: there are no results.",
        PatchRunState.Completed or PatchRunState.Stale => _verified,
        _ => "Runs when you press Verify, and with every patch unless it is off in Project settings.",
    };

    /// <summary>
    /// The hooks of the last completed run whose outcome is not Applied (Skipped and Failed, the outcome stays visible), in report order. Empty while a run is going.
    /// </summary>
    public ObservableCollection<PatchRunHookRow> FailedHooks { get; } = [];

    /// <summary>
    /// Everything the last completed run reported, in report order.
    /// </summary>
    public ObservableCollection<DiagnosticRow> Diagnostics { get; } = [];

    /// <summary>
    /// How the last run was started: <see cref="PatchWriteMode.InPlace"/> by <see cref="RunCommand"/>, <see cref="PatchWriteMode.DryRun"/> by <see cref="VerifyCommand"/>; <see cref="PatchWriteMode.DryRun"/> until a run started.
    /// </summary>
    [ObservableProperty]
    public partial PatchWriteMode WriteMode { get; private set; }

    /// <summary>
    /// True when the last run was started by <see cref="VerifyCommand"/>; false until a run started.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelSummary), nameof(ResultNote))]
    public partial bool IsVerifyRun { get; private set; }

    /// <summary>
    /// True when the last run wrote the patched assemblies: an in-place run whose report has no write failure (<see cref="DiagnosticCodes.OutputWriteFailed"/>) and whose
    /// <see cref="WrittenFiles"/> hold at least one patched assembly (a file named like an assembly of the project; every other written file is a pristine <c>_Original</c> copy).
    /// A failed write can leave new <c>_Original</c> copies (pristine and complete), or patched assemblies the engine could not take back, and is not a write.
    /// Set for a cancelled run too when the engine wrote before it stopped; false while a run is going.
    /// </summary>
    [ObservableProperty]
    public partial bool WroteFiles { get; private set; }

    /// <summary>
    /// The files the last in-place run left with new content, relative to <see cref="OutputFolder"/> and in write order (<see cref="PatchRunResult.WrittenFiles"/>): the new <c>_Original</c>
    /// copies, then the patched assemblies. Empty for a verify run, while a run is going, and after a run that ended without a result.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<string> WrittenFiles { get; private set; } = [];

    /// <summary>
    /// How many patched assemblies the last in-place run left written in <see cref="OutputFolder"/>: the N of <see cref="ResultSummary"/>. Those of a write (<see cref="WroteFiles"/>), also of one that
    /// ended after a cancel; those a failed write could not take back; the pristine <c>_Original</c> copies are not counted. 0 for a verify run, while a run is going, and after a run that
    /// ended without a result.
    /// </summary>
    [ObservableProperty]
    public partial int PatchedFileCount { get; private set; }

    /// <summary>
    /// How many patched assemblies the in-place run before this one had already written when this run took over from it (that run published nothing of its own); 0 when there was no such run. Set when
    /// the run has ended; <see cref="ResultSummary"/> and <see cref="Log"/> say it in words.
    /// </summary>
    [ObservableProperty]
    public partial int EarlierPatchedFileCount { get; private set; }

    /// <summary>
    /// True while an in-place run is going or its engine has not returned yet (a cancelled or superseded one may still be writing): the process must not end now.
    /// </summary>
    internal bool HasInPlaceRun => _active is { Mode: PatchWriteMode.InPlace } || _lastWrite is { Work.IsCompleted: false };

    /// <summary>
    /// The folder the last in-place run wrote into (the game folder) when it wrote any file; null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial string? OutputFolder { get; private set; }

    /// <summary>
    /// One line about what the last run did to the disk, such as <c>Wrote N files to &lt;folder&gt; (originals kept as *_Original.dll)</c> or <c>Verify done, nothing written</c>,
    /// including what a run it took over from had written. Empty while a run is going, after a cancel that wrote nothing and after a run that ended without a result.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResultNote))]
    public partial string ResultSummary { get; private set; } = string.Empty;

    /// <summary>
    /// The patch log of the last run as plain text (<see cref="PatchLogBuilder"/> says what is in it). While a run goes it holds the header and a line per reported outcome;
    /// a run that failed or was cancelled keeps those, followed by what happened, except that a failed write shows the log of the whole report. Empty before the first run.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyLogCommand))]
    public partial string Log { get; private set; } = string.Empty;

    /// <summary>
    /// What each line of <see cref="Log"/> says, one entry a line, for the colours of the view; empty with the log. Set before <see cref="Log"/> changes.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<PatchLogKind> LogKinds { get; private set; } = [];

    /// <summary>
    /// Why the last <see cref="CopyLogCommand"/> failed (<c>The log could not be copied.</c>); null when the last copy worked or none was tried. Apart from <see cref="ErrorMessage"/>, which only says that the run failed. Cleared when the log is replaced or cleared (a run starts) and by a copy that works.
    /// </summary>
    [ObservableProperty]
    public partial string? CopyError { get; private set; }

    partial void OnLogChanged(string value) => CopyError = null;

    /// <summary>
    /// Stops following the session and cancels the run in progress, if any; the run ends without publishing anything. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _active?.Cancel();
    }

    /// <summary>
    /// Looks at the disk again for the game folder and the Oxide.Core file of the project and publishes <see cref="DisabledReason"/> and the state of <see cref="RunCommand"/>. The view calls it when
    /// its window is activated: the user may have copied <c>Oxide.Core.dll</c> into the game folder meanwhile, which changes nothing in the project.
    /// </summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        var project = _session.Project;
        _seenFolder = project.TargetDirectory;
        _seenCore = project.OxideCorePath;
        _disabledReason = WorkOutReason(project);
        OnPropertyChanged(nameof(DisabledReason));
        RunCommand.NotifyCanExecuteChanged();
        VerifyCommand.NotifyCanExecuteChanged();
    }

    private string? WorkOutReason(Project project)
    {
        var folder = _session.ResolveFolder(project.TargetDirectory);
        if (folder.Length == 0)
        {
            return _gameFolderReason;
        }

        if (ProjectCardViewModel.IsNetworkOrDevicePath(folder))
        {
            return null;
        }

        return _probe.FileExists(OxideCoreFile(project, folder)) ? null : _oxideCoreReason;
    }

    // Where a run looks for Oxide.Core.
    internal static string OxideCoreFile(Project project, string folder) =>
        Path.Combine(folder, string.IsNullOrWhiteSpace(project.OxideCorePath) ? _defaultOxideCore : project.OxideCorePath.Trim());

    private bool CanRun() => DisabledReason is null;

    private bool CanCancel() => IsRunning;

    // The command methods take no CancellationToken: the Toolkit would cancel it when the command is started again, and the view-model decides what cancels what.
    // A second start is not refused: it supersedes the first, which the identity check after the await keeps from publishing.

    /// <summary>
    /// Patches the game: runs the engine over the project as it is now and writes the patched assemblies into the game folder (<see cref="PatchWriteMode.InPlace"/>; the engine keeps
    /// the originals as <c>_Original</c> copies). Before the first such run on a game folder the user is asked to confirm, with the folder named; declining starts nothing and
    /// changes nothing, accepting is remembered for that folder. When the current file of an assembly may be a newer game build, the user is asked before anything is written, every time; declining ends
    /// the run as <see cref="PatchRunState.Cancelled"/> with nothing written. The result is checked with ILVerify when <see cref="Project.VerifyWhenPatching"/> says so. Otherwise as <see cref="VerifyCommand"/>.
    /// </summary>
    /// <returns>A task that completes when this run has ended.</returns>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task RunAsync() => StartAsync(PatchWriteMode.InPlace);

    /// <summary>
    /// Runs the engine over the project as it is now, checks the result with ILVerify whatever the project says and writes nothing (<see cref="PatchWriteMode.DryRun"/>); never asks. Cancels the run in progress first; a cancelled or superseded
    /// run publishes nothing. Does nothing while <see cref="DisabledReason"/> says the settings are missing or <see cref="BeforeRun"/> refuses. A <see cref="DirectoryNotFoundException"/> and
    /// any other exception of the runner end the run with <see cref="PatchRunState.Failed"/> and a message.
    /// </summary>
    /// <returns>A task that completes when this run has ended.</returns>
    [RelayCommand(CanExecute = nameof(CanRun), AllowConcurrentExecutions = true)]
    private Task VerifyAsync() => StartAsync(PatchWriteMode.DryRun);

    private async Task StartAsync(PatchWriteMode mode)
    {
        if (_disposed || _stopping)
        {
            return;
        }

        if (BeforeRun is { } before && !before())
        {
            return;
        }

        // The last look at the disk before the run: the file may be gone since the reason was worked out.
        Refresh();
        if (DisabledReason is not null)
        {
            return;
        }

        // Everything the run needs is taken now, before the first await: the merged project, its folders and whether to verify. The folder the question names is the folder written.
        // The check for a game update can change the project, so the run takes it again after that.
        var resolved = _session.Resolved;
        var project = resolved.Project;

        // No Oxide.Core override: the engine reads the project's path (or Oxide.Core.dll) relative to the game folder, which is where the settings keep it.
        var verify = mode == PatchWriteMode.DryRun || project.VerifyWhenPatching;
        var request = new PatchRunRequest(resolved, _session.ResolveFolder(project.TargetDirectory), null, verify, mode);

        if (mode == PatchWriteMode.InPlace && (_confirmedFolder is null || !GameFolderLock.IsSameFolder(_confirmedFolder, request.GameFolder)))
        {
            // Nothing has changed yet: declining leaves the run in progress (if any) and every property as they are.
            var message = $"Write the patched assemblies into {request.GameFolder}? The original files are kept as *_Original.dll next to them.";
            if (!await _dialogs.ConfirmAsync("Patch the game", message, "Patch", "Cancel") || _disposed || _stopping)
            {
                return;
            }

            _confirmedFolder = request.GameFolder;
        }

        _active?.Cancel();
        var startedAt = _clock.GetLocalNow();
        using var run = new Run(mode, new PatchLogBuilder.Running(mode, project.Name, startedAt, request.Verify));
        _active = run;
        BeginRun(mode);
        ShowLog(run.Log);

        PatchRunResult? result = null;
        string? failure = null;

        // A superseded in-place run that is already writing does not stop; this run reaches the engine only when that one has finished.
        if (_lastWrite is { } previousWrite)
        {
            if (!previousWrite.Work.IsCompleted)
            {
                Stage = _waitingForWrite;
                await Task.WhenAny(previousWrite.Work);

                // The wait is over: the stage is this run's again until its engine reports (a cancel meanwhile keeps its own text).
                if (ReferenceEquals(_active, run) && !run.Token.IsCancellationRequested && !_disposed)
                {
                    Stage = _starting;
                }
            }

            TakeOverFrom(previousWrite);
        }

        var declined = false;
        if (IsLive(run) && CheckBeforeRun is { } check)
        {
            try
            {
                var checking = check(run.Token);
                if (!checking.IsCompleted)
                {
                    Stage = _checkingStage;
                }

                var isChecked = await checking;
                if (IsLive(run))
                {
                    Stage = _starting;

                    // The check can have flagged hooks, and the project can have been edited meanwhile: the run takes it as it is now.
                    resolved = _session.Resolved;
                    project = resolved.Project;
                    var folder = _session.ResolveFolder(project.TargetDirectory);
                    if (folder.Length == 0 || !GameFolderLock.IsSameFolder(request.GameFolder, folder))
                    {
                        failure = _folderChanged;
                    }
                    else
                    {
                        verify = mode == PatchWriteMode.DryRun || project.VerifyWhenPatching;
                        request = new PatchRunRequest(resolved, request.GameFolder, null, verify, mode);
                        if (mode == PatchWriteMode.InPlace && UnverifiedHooksQuestion?.Invoke(resolved, isChecked) is { } question)
                        {
                            Stage = _waitingForAnswer;
                            declined = !await _dialogs.ConfirmAsync("Hooks may be out of place", question, "Patch anyway", "Cancel", ConfirmDefault.Cancel);
                            if (!declined && IsLive(run))
                            {
                                Stage = _starting;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                // Cancelled while it waited: nothing was run.
            }
#pragma warning disable CA1031 // A check that throws ends the run with a message, as a runner that throws does: the command must not take the application down.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = OneLine(ex.Message);
            }
        }

        if (!declined && failure is null && !run.Token.IsCancellationRequested && !_disposed)
        {
            try
            {
                result = await RunEngineAsync(run, request);
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                // Our own cancel (Cancel, a newer run, Dispose): not an error, and below nothing is published for it.
            }
            catch (DirectoryNotFoundException)
            {
                failure = $"The game folder '{request.GameFolder}' does not exist. Check it in Project settings.";
            }
#pragma warning disable CA1031 // Any exception of the runner ends the run with a message: the engine reads and rewrites assemblies, so it can fail with exceptions nobody can list (a damaged file, Cecil, I/O), and the command must show that, not take the application down.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failure = OneLine(ex.Message);
            }
        }

        // Files were written: the game folder is not what the caches read any more, whether or not this run still owns the state (a superseded or cancelled
        // write is not undone). A runner that threw may have written before it did. Done once, before the state says the run has ended.
        var written = mode == PatchWriteMode.InPlace && result is not null ? result.WrittenFiles : [];
        if (!written.IsDefaultOrEmpty || (mode == PatchWriteMode.InPlace && failure is not null))
        {
            _assemblies.Invalidate(request.GameFolder);
            _code?.Invalidate(request.GameFolder);
        }

        // A run that is not the current one any more (a newer run took over, or the view-model was disposed) leaves the state alone.
        if (!ReferenceEquals(_active, run) || _disposed)
        {
            if (ReferenceEquals(_active, run))
            {
                _active = null; // Disposed while running: nothing may cancel this run's source after it is disposed.
            }

            return;
        }

        _active = null;
        IsRunning = false;
        _lastWrite = null;

        // What a run this one took over from had written: said with whatever this run comes to, since that run said nothing itself.
        var earlier = _earlierWrite;
        _earlierWrite = null;
        EarlierPatchedFileCount = earlier?.Patched ?? 0;
        if (run.Token.IsCancellationRequested)
        {
            // Cancelled; the rows, diagnostics and counts the runner returned (it may ignore the token) are dropped. What it wrote is not: the disk changed.
            var headline = "Cancelled";
            if (!written.IsDefaultOrEmpty)
            {
                var write = DescribeWrite(result!, request, resolved);
                PublishWrite(write, written, result!, request, write.Wrote ? $"Cancelled after writing {Files(write.Patched)}" : write.Summary);
                if (write.Wrote)
                {
                    headline = ResultSummary;
                }
            }

            // The rows of a cancelled run are dropped, and so is its report; the log keeps the lines of what the engine did report.
            SetLog(kinds => PatchLogBuilder.BuildStopped(mode, project.Name, startedAt, request.Verify, headline, ResultSummary, written, earlier?.Text, kinds: kinds, hooks: run.Log.Hooks));
            AddToSummary(earlier?.Text);
            Stage = string.Empty;
            State = PatchRunState.Cancelled;

            return;
        }

        if (declined)
        {
            ResultSummary = _outOfPlaceDeclined;
            SetLog(kinds => PatchLogBuilder.BuildStopped(mode, project.Name, startedAt, request.Verify, ResultSummary, string.Empty, [], earlier?.Text, kinds: kinds, hooks: run.Log.Hooks));
            AddToSummary(earlier?.Text);
            Stage = string.Empty;
            State = PatchRunState.Cancelled;

            return;
        }

        if (failure is not null || result is null)
        {
            ErrorMessage = failure ?? "The patch run produced no result.";
            SetLog(kinds => PatchLogBuilder.BuildStopped(mode, project.Name, startedAt, request.Verify, $"Failed: {ErrorMessage}", string.Empty, [], earlier?.Text, PatchLogKind.Failed, kinds, run.Log.Hooks));
            AddToSummary(earlier?.Text);
            Stage = string.Empty;
            State = PatchRunState.Failed;

            return;
        }

        // The log says how this run was started, whatever mode the runner put in its result.
        var logged = result with { WriteMode = mode };
        if (mode == PatchWriteMode.DryRun)
        {
            ResultSummary = PatchLogBuilder.VerifyResult(result.Report);
            SetLog(kinds => PatchLogBuilder.Build(logged, project.Name, startedAt, request.Verify, ResultSummary, earlierWrite: earlier?.Text, kinds: kinds));
            AddToSummary(earlier?.Text);
            Publish(result, resolved, request.Verify);

            return;
        }

        if (result.Report.WriteRefused)
        {
            // The user chose not to replace the files. The rows are those of a run that did nothing, so they are not shown; the log keeps the report with the warnings.
            var suspects = result.Report.StaleOriginals;
            ResultSummary = $"Nothing was written: {string.Join(", ", suspects.Select(static s => s.AssemblyName))} may be a newer game build, and you chose not to replace {(suspects.Length == 1 ? "it" : "them")}";
            SetLog(kinds => PatchLogBuilder.Build(logged, project.Name, startedAt, request.Verify, ResultSummary, earlierWrite: earlier?.Text, kinds: kinds));
            AddToSummary(earlier?.Text);
            Stage = string.Empty;
            State = PatchRunState.Cancelled;

            return;
        }

        var outcome = DescribeWrite(result, request, resolved);
        PublishWrite(outcome, written, result, request, outcome.Summary);
        SetLog(kinds => PatchLogBuilder.Build(logged, project.Name, startedAt, request.Verify, outcome.Summary, outcome.WriteError, earlier?.Text, kinds));
        AddToSummary(earlier?.Text);
        if (outcome.WriteError is { } error)
        {
            // The engine took the patched assemblies back: the run failed, and like any failed run it shows no rows (the log keeps the report).
            ErrorMessage = error;
            Stage = string.Empty;
            State = PatchRunState.Failed;

            return;
        }

        Publish(result, resolved, request.Verify);
    }

    /// <summary>
    /// Before the editor closes: cancels the in-place run that is going, if any, and waits until its engine has returned, so that the folder holds all of the run or none of it. No run is started
    /// meanwhile. Returns at once when nothing can be writing.
    /// </summary>
    /// <returns>What to tell the user when the write failed and left patched files behind; otherwise null.</returns>
    internal async Task<string?> StopWritingAsync()
    {
        _stopping = true;
        try
        {
            if (HasInPlaceRun)
            {
                Cancel();
            }

            string? problem = null;
            while (_lastWrite is { Work.IsCompleted: false } write)
            {
                // Not awaited for its result: a run that was cancelled or failed ends the wait all the same.
                await Task.WhenAny(write.Work);
                problem = write.Result is { } result && DescribeWrite(result, write.Request, write.Request.Project) is { WriteError: not null, Patched: > 0 } outcome ? outcome.Summary : null;
            }

            return problem;
        }
        finally
        {
            _stopping = false;
        }
    }

    private bool CanCopyLog() => !IsRunning && Log.Length > 0;

    /// <summary>
    /// Copies <see cref="Log"/> to the clipboard. When the clipboard does not take it, <see cref="CopyError"/> says so; the run's <see cref="State"/> and <see cref="ErrorMessage"/> are never touched. A copy that works clears <see cref="CopyError"/>.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCopyLog))]
    private void CopyLog() => CopyError = _clipboard.TrySetText(Log) ? null : _logNotCopied;

    /// <summary>
    /// Runs the engine for <paramref name="run"/>. When it refused to write because files may be a newer game build, asks the user about them and, on a yes, runs it again with exactly those files
    /// allowed; a file that turned up meanwhile is asked about again. A run that was cancelled, superseded or disposed while the question was open does not run again, whatever the answer.
    /// </summary>
    /// <returns>The result of the last engine run; one whose report says the write was refused means the user declined (or the run was cancelled).</returns>
    private async Task<PatchRunResult> RunEngineAsync(Run run, PatchRunRequest request)
    {
        var progress = _progressFactory(report => OnProgress(run, report));
        while (true)
        {
            var work = InvokeRunnerAsync(request, progress, run.Token);
            if (run.Mode == PatchWriteMode.InPlace)
            {
                _lastWrite = new InPlaceWork(work, request);
            }

            var result = await work;
            if (run.Mode != PatchWriteMode.InPlace || !result.Report.WriteRefused || !IsLive(run))
            {
                return result;
            }

            Stage = _waitingForAnswer;
            var suspects = result.Report.StaleOriginals;
            var accepted = await _dialogs.ConfirmAsync("The game may have been updated", StaleQuestion(suspects), "Patch anyway", "Cancel", ConfirmDefault.Cancel);
            if (!accepted || !IsLive(run))
            {
                return result;
            }

            Stage = _starting;
            run.Log.Restart();
            ShowLog(run.Log);
            request = request with { AllowedStaleOriginals = suspects };
        }
    }

    private bool IsLive(Run run) => !_disposed && ReferenceEquals(_active, run) && !run.Token.IsCancellationRequested;

    private static string StaleQuestion(ImmutableArray<StaleOriginal> suspects)
    {
        var one = suspects.Length == 1;
        var files = string.Join(", ", suspects.Select(static s => s.AssemblyName));
        var originals = string.Join(", ", suspects.Select(static s => s.OriginalName));

        return $"{files} {(one ? "has" : "have")} no Oxide calls and {(one ? "differs" : "differ")} from {originals}, the {(one ? "copy" : "copies")} this patch starts from. {(one ? "It" : "They")} may be a newer game build.\n\n"
            + $"Patching replaces {(one ? "it with a patched copy" : "them with patched copies")} of the old build. The current {(one ? "file is" : "files are")} not kept anywhere.\n\n"
            + "If the game was updated: choose Cancel and check for a game update first. Preparing the new build there keeps the old files and shows which hooks still match.\n\n"
            + $"If the game was not updated and only the project changed since your last patch, {(one ? "the file is" : "the files are")} probably that patch's output and can be replaced.";
    }

    /// <summary>
    /// Remembers what an in-place run wrote that this one took over from: that run publishes nothing, so the next run that is published says it.
    /// </summary>
    private void TakeOverFrom(InPlaceWork previous)
    {
        if (!ReferenceEquals(_lastWrite, previous))
        {
            return; // Another run that waited for the same write has taken it over already.
        }

        _lastWrite = null;
        if (previous.Result is { } result && DescribeWrite(result, previous.Request, previous.Request.Project) is { Patched: > 0 } outcome)
        {
            var text = outcome.Wrote
                ? $"The previous patch had already written {Files(outcome.Patched)} to {result.OutputFolder ?? previous.Request.GameFolder}"
                : $"The previous patch: {outcome.Summary}";
            _earlierWrite = (text, outcome.Patched);
        }
    }

    // The kinds first: the view reads them when the text changes.
    private void SetLog(Func<List<PatchLogKind>, string> build)
    {
        var kinds = new List<PatchLogKind>();
        var text = build(kinds);
        LogKinds = kinds;
        Log = text;
    }

    private void ShowLog(PatchLogBuilder.Running log)
    {
        LogKinds = log.Kinds;
        Log = log.Text;
    }

    // The first line since the last batch starts the pause; those that come meanwhile are shown with it.
    private async Task ShowLogAfterPauseAsync(Run run)
    {
        run.LogPending = true;
        await Task.Delay(_logPause, _clock);
        run.LogPending = false;

        // A run that has ended has its finished log, and one that was superseded has none.
        if (!_disposed && ReferenceEquals(_active, run))
        {
            ShowLog(run.Log);
        }
    }

    private void AddToSummary(string? sentence)
    {
        if (sentence is not null)
        {
            ResultSummary = ResultSummary.Length == 0 ? sentence : $"{ResultSummary}. {sentence}";
        }
    }

    /// <summary>
    /// Calls the runner inside an async method, so that a runner that throws before it returns its task ends the run like one that fails later.
    /// </summary>
    private async Task<PatchRunResult> InvokeRunnerAsync(PatchRunRequest request, IProgress<PatchProgress> progress, CancellationToken ct) =>
        await _runner.RunAsync(request, progress, ct);

    /// <summary>
    /// What an in-place result did to the disk: whether the patched assemblies were written, how many, the summary and the write error of the engine (null when there is none).
    /// A written file is a patched assembly when its file name is the file name of an assembly of the project (in any case); every other written file is a pristine copy.
    /// </summary>
    private static WriteOutcome DescribeWrite(PatchRunResult result, PatchRunRequest request, ResolvedProject resolved)
    {
        var written = result.WrittenFiles.IsDefault ? [] : result.WrittenFiles;
        var assemblies = resolved.Manifests.Select(static manifest => Path.GetFileName(manifest.AssemblyName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var patchedNames = written.Select(static path => Path.GetFileName(path)).Where(assemblies.Contains).ToList();
        var patched = patchedNames.Count;
        var originals = written.Length - patched;
        var folder = result.OutputFolder ?? request.GameFolder;
        var errors = result.Report.Diagnostics.Where(static diagnostic => diagnostic.Code == DiagnosticCodes.OutputWriteFailed).Select(static diagnostic => OneLine(diagnostic.Message)).ToList();
        var error = errors.Count > 0 ? string.Join(' ', errors) : null;
        if (error is null && patched > 0)
        {
            return new WriteOutcome(true, patched, $"Wrote {Files(patched)} to {folder} (originals kept as *_Original.dll)", null);
        }

        if (error is not null && patched > 0)
        {
            // The engine could not take every patched assembly back: those files hold this run's output. Said as it is.
            var remain = patched == 1 ? "1 patched assembly remains" : $"{patched} patched assemblies remain";

            return new WriteOutcome(false, patched, $"The write failed part-way and could not be fully undone: {remain} in {folder} ({string.Join(", ", patchedNames)})", error);
        }

        var copies = originals switch
        {
            0 => string.Empty,
            1 => " (1 pristine *_Original.dll copy was made)",
            _ => $" ({originals} pristine *_Original.dll copies were made)",
        };

        return new WriteOutcome(false, patched, "The patched assemblies were not written" + copies, error);
    }

    private void PublishWrite(WriteOutcome outcome, ImmutableArray<string> written, PatchRunResult result, PatchRunRequest request, string summary)
    {
        WrittenFiles = written;
        OutputFolder = written.IsDefaultOrEmpty ? null : result.OutputFolder ?? request.GameFolder;
        WroteFiles = outcome.Wrote;
        PatchedFileCount = outcome.Patched;
        ResultSummary = summary;
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count} files";

    /// <summary>
    /// Cancels the run in progress. The run ends as soon as the engine stops; nothing of it is published. Enabled while a run is going. An in-place run whose engine reports the
    /// writing or verifying stage may already be writing files, which the engine finishes (or it may still stop): the stage then says that a write that has already started is
    /// finished first, and <see cref="ResultSummary"/> says what was written when the run ends.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        if (!_disposed && _active is { } run && !run.Token.IsCancellationRequested)
        {
            run.Cancel();
            Stage = run.Mode == PatchWriteMode.InPlace && Stage is PatchEngine.WritingStage or PatchEngine.VerifyingStage ? _cancellingWrite : "Cancelling...";
        }
    }

    /// <summary>
    /// Asks to see a hook of the results: raises <see cref="GoToHookRequested"/>.
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand]
    private void GoToHook(HookId id) => GoToHookRequested?.Invoke(this, id);

    private void BeginRun(PatchWriteMode mode)
    {
        LogKinds = [];
        Log = string.Empty;
        CopyError = null;
        ProblemRows = [];
        FailedHooks.Clear();
        Diagnostics.Clear();
        Problems = 0;
        Warnings = 0;
        Elapsed = null;
        ErrorMessage = null;
        ProgressDone = 0;
        ProgressTotal = 0;
        WriteMode = mode;
        IsVerifyRun = mode == PatchWriteMode.DryRun;
        WroteFiles = false;
        WrittenFiles = [];
        PatchedFileCount = 0;
        EarlierPatchedFileCount = 0;
        OutputFolder = null;
        ResultSummary = string.Empty;
        Stage = _starting;
        _resultProject = null;
        IsRunning = true;
        State = PatchRunState.Running;
    }

    private void OnProgress(Run run, PatchProgress report)
    {
        // Reports of a run that is over or superseded are dropped.
        if (_disposed || !ReferenceEquals(_active, run))
        {
            return;
        }

        // An outcome is something the engine did, so a cancelled run takes it too: its log keeps it, and "applied" must not stand where a rollback followed.
        if (report.Hook is { } hook)
        {
            run.Log.Add(hook);
            if (!run.LogPending)
            {
                _ = ShowLogAfterPauseAsync(run);
            }
        }

        // A cancelled run shows no progress any more.
        if (run.Token.IsCancellationRequested)
        {
            return;
        }

        Stage = report.Stage;
        ProgressDone = report.Done;
        ProgressTotal = report.Total;
    }

    private string Running(string run)
    {
        if (string.IsNullOrWhiteSpace(Stage))
        {
            return $"{run} running…";
        }

        // "Starting..." and "Cancelling..." are whole sentences already.
        if (Stage.EndsWith("...", StringComparison.Ordinal))
        {
            return Stage;
        }

        return ProgressTotal > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{run} running: {Stage} ({ProgressDone} of {ProgressTotal})")
            : $"{run} running: {Stage}";
    }

    private string Done() => (IsVerifyRun ? "Verify done, nothing written: " : "Patch done: ") + _outcomes;

    /// <summary>
    /// What a run came to: what was not applied, then the problems that belong to none of them, else the warnings of the panel, else no problems.
    /// </summary>
    private static string Outcomes(PatchReport report, IReadOnlyCollection<PatchProblem> rows)
    {
        var parts = PatchLogBuilder.NotApplied(report);
        var others = report.OtherProblems;
        if (others > 0)
        {
            var what = parts.Count > 0 ? "other problem" : "problem";
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{others} {what}{(others == 1 ? string.Empty : "s")}"));
        }

        if (parts.Count > 0)
        {
            return string.Join(", ", parts);
        }

        var warnings = rows.Count(static row => row.Kind == PatchProblemKind.Other);

        return warnings switch
        {
            0 => "no problems",
            1 => "1 warning",
            _ => string.Create(CultureInfo.InvariantCulture, $"{warnings} warnings"),
        };
    }

    private void Publish(PatchRunResult result, ResolvedProject resolved, bool verified)
    {
        var report = result.Report;
        var names = resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static hook => hook.Hook).ToLookup(static hook => hook.Id, static hook => hook.Name);
        ProblemRows = PatchProblems.Of(report, id => names[id].FirstOrDefault());
        _outcomes = Outcomes(report, ProblemRows);
        _verified = verified ? PatchProblems.VerifierText(report) : "ILVerify was off for this patch. Turn it on in Project settings, or press Verify.";
        foreach (var hook in report.Hooks)
        {
            if (hook.Outcome != HookOutcome.Applied)
            {
                FailedHooks.Add(CreateRow(hook, resolved));
            }
        }

        foreach (var diagnostic in report.Diagnostics)
        {
            Diagnostics.Add(new DiagnosticRow(diagnostic.Code, diagnostic.Severity, diagnostic.Message, HookNameOf(diagnostic, report.Hooks), diagnostic.Hook));
        }

        Problems = report.Problems;
        Warnings = report.Warnings;
        Elapsed = result.Elapsed;
        Stage = string.Empty;
        _resultProject = resolved.Project;

        // An edit made during the run is found here: the results are of the project that was run, not of the current one.
        State = IsCurrent() ? PatchRunState.Completed : PatchRunState.Stale;
    }

    // A run reads no context fingerprint, and a save or an edit may have given or dropped some since: they are left out of the comparison.
    private bool IsCurrent() => _resultProject is { } run
        && (ReferenceEquals(run, _session.Project) || run.Equals(_session.Project) || HookContexts.Without(run).Equals(HookContexts.Without(_session.Project)));

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        var project = _session.Project;
        if (!string.Equals(project.TargetDirectory, _seenFolder, StringComparison.Ordinal) || !string.Equals(project.OxideCorePath, _seenCore, StringComparison.Ordinal))
        {
            Refresh();
        }

        if (State is PatchRunState.Completed or PatchRunState.Stale)
        {
            State = IsCurrent() ? PatchRunState.Completed : PatchRunState.Stale;
        }
    }

    private static PatchRunHookRow CreateRow(HookResult hook, ResolvedProject resolved)
    {
        var reason = string.IsNullOrWhiteSpace(hook.Reason) ? hook.Outcome.ToString() : OneLine(hook.Reason);
        var method = FindHook(resolved, hook) is { } definition ? $"{definition.TypeName}::{HookListItemViewModel.FormatMethod(definition.Signature)}" : string.Empty;

        return new PatchRunHookRow(hook.Id, hook.Name, method, reason, hook.Outcome, hook.AssemblyName);
    }

    /// <summary>
    /// The hook of the resolved project a result is about: a hook id is only unique within one assembly's manifest, so the assembly decides when the report names it.
    /// </summary>
    private static HookDefinition? FindHook(ResolvedProject resolved, HookResult hook)
    {
        foreach (var manifest in resolved.Manifests)
        {
            if (hook.AssemblyName is not null && !string.Equals(manifest.AssemblyName, hook.AssemblyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var candidate in manifest.Hooks)
            {
                if (candidate.Hook.Id == hook.Id)
                {
                    return candidate.Hook;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The name of the hook a diagnostic is about, when the report lists that hook (by id, and by assembly when the diagnostic names one); otherwise null.
    /// </summary>
    private static string? HookNameOf(Diagnostic diagnostic, ImmutableArray<HookResult> hooks)
    {
        if (diagnostic.Hook is not { } id)
        {
            return null;
        }

        string? fallback = null;
        foreach (var hook in hooks)
        {
            if (hook.Id != id)
            {
                continue;
            }

            if (diagnostic.Assembly is null || hook.AssemblyName is null || string.Equals(hook.AssemblyName, diagnostic.Assembly, StringComparison.OrdinalIgnoreCase))
            {
                return hook.Name;
            }

            fallback ??= hook.Name;
        }

        return fallback;
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// What an in-place run did to the disk.
    /// </summary>
    /// <param name="Wrote">True when the patched assemblies were written.</param>
    /// <param name="Patched">How many written files are patched assemblies (not <c>_Original</c> copies).</param>
    /// <param name="Summary">The line for <see cref="ResultSummary"/> of a run that was not cancelled.</param>
    /// <param name="WriteError">The engine's write failure (<see cref="DiagnosticCodes.OutputWriteFailed"/>) in one line; null when there is none.</param>
    private readonly record struct WriteOutcome(bool Wrote, int Patched, string Summary, string? WriteError);

    /// <summary>
    /// An in-place run of the engine: its task and what it was asked to do.
    /// </summary>
    private sealed record InPlaceWork(Task<PatchRunResult> Work, PatchRunRequest Request)
    {
        /// <summary>
        /// What the run returned; null while it is going and when it was cancelled or failed.
        /// </summary>
        public PatchRunResult? Result => Work.IsCompletedSuccessfully ? Work.Result : null;
    }

    /// <summary>
    /// One run: the source of its cancellation token, its write mode, its log while it goes and its identity. Disposed when the run method ends.
    /// </summary>
    private sealed class Run(PatchWriteMode mode, PatchLogBuilder.Running log) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public PatchWriteMode Mode { get; } = mode;

        public PatchLogBuilder.Running Log { get; } = log;

        /// <summary>
        /// True while lines wait for the pause to end before they are shown.
        /// </summary>
        public bool LogPending { get; set; }

        public CancellationToken Token => _cts.Token;

        public void Cancel() => _cts.Cancel();

        public void Dispose() => _cts.Dispose();
    }
}
