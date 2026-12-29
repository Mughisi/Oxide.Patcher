using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Exceptions;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.ViewModels.Review;

/// <summary>
/// The review of a project after a game update: checks the hooks against the game files, lists those that are to be decided, records the user's decisions as edits of
/// the project and prepares the new game files.
/// <para>
/// A check that finds hooks that no longer match flags them as one edit. A decision is about the hooks as the check saw them: when the hook, another hook of its method or
/// the game folder differs from that, nothing is done and the project is checked again. Every decision is followed by a check.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: create and use it on the UI thread. Call <see cref="Dispose"/> when the editor closes; it cancels what is running.
/// </remarks>
public sealed partial class UpdateReviewViewModel : ObservableObject, IDisposable
{
    private const string _flagEdit = "Flag hooks changed by the game update";
    private const string _contextEdit = "Keep the hook contexts of the old build";
    private const string _gameFolderReason = "Set the game folder in Project settings.";
    private const string _checking = "Checking the project against the game files...";
    private const string _cancelled = "The check was cancelled.";
    private const string _keptChanging = "The project changed while it was checked, so the result was not used. Check again.";
    private const string _changedSinceCheck = "The project changed since the last check, so nothing was done. It was checked again.";
    private const string _preparingFiles = "Preparing the new game files...";
    private const string _preparationCancelled = "Preparing the new game files was cancelled; nothing was changed.";
    private const string _nothingToPrepare = "None of the files you confirmed needs preparing any more, so nothing was changed.";
    private const string _contextsNotKept = "The hook contexts could not be kept in the project, so nothing was changed.";
    private const string _decideEarlier = "Decide the earlier hook on this method first";
    private const string _notFlagged = "The hooks that no longer match could not be flagged. Check again once the project can be edited.";
    private const string _unreadable = "Not prepared because the game file could not be read: ";

    private readonly ProjectSession _session;
    private readonly IUpdateCheckService _checks;
    private readonly IOriginalsRefresher _refresher;
    private readonly IReviewCodeService _codeService;
    private readonly IMethodPreviewService? _previews;
    private readonly IGameAssemblyService _assemblies;
    private readonly IGameCodeService? _gameCode;
    private readonly IDialogService _dialogs;
    private readonly Func<string, Func<Project, Project>, bool> _applyEdit;
    private readonly Action<HookId> _openHook;
    private readonly Func<Action<PatchProgress>, IProgress<PatchProgress>> _progressFactory;

    // The hooks that were to be decided in a check of current game files, for the count of the summary.
    private readonly HashSet<(string Assembly, HookId Id)> _seen = [];

    // The backup of the old build of each prepared assembly, by the full path of the assembly.
    private readonly Dictionary<string, string> _backups = new(StringComparer.OrdinalIgnoreCase);

    // What failed preparations said. A message can name the only file that holds an old build, so none is dropped.
    private readonly List<string> _failures = [];

    // What the rows are made from; null while there is no result.
    private Checked? _checked;

    // True while the hooks of that result that no longer match could not be flagged.
    private bool _flagsPending;

    // How many checks have published their result.
    private int _checksPublished;

    private CancellationTokenSource? _check;

    // Completes when the newest check has ended, however it ended.
    private Task _checkEnded = Task.CompletedTask;
    private CancellationTokenSource? _preparation;
    private CancellationTokenSource? _codeRequest;
    private bool _disposed;

    /// <summary>
    /// Creates the view-model of the review of <paramref name="session"/>. Nothing is checked until <see cref="CheckCommand"/> runs.
    /// </summary>
    /// <param name="session">The open project; the view-model follows its changes.</param>
    /// <param name="checks">Checks the project against the game files.</param>
    /// <param name="refresher">Prepares the new game files.</param>
    /// <param name="code">The old and new code of the selected hook.</param>
    /// <param name="previews">Finds the line of a proposal of a hook that counts the earlier hooks of its method; null marks no line for those.</param>
    /// <param name="assemblies">The cache of the game's assemblies; invalidated after a preparation.</param>
    /// <param name="gameCode">The decompiled code of the game, invalidated with <paramref name="assemblies"/>; null when nothing decompiles.</param>
    /// <param name="dialogs">Asks for the confirmation of a preparation and shows why one failed.</param>
    /// <param name="applyEdit">Applies an edit to the project and tells whether it changed it.</param>
    /// <param name="openHook">Opens the editor of a hook.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    public UpdateReviewViewModel(
        ProjectSession session,
        IUpdateCheckService checks,
        IOriginalsRefresher refresher,
        IReviewCodeService code,
        IMethodPreviewService? previews,
        IGameAssemblyService assemblies,
        IGameCodeService? gameCode,
        IDialogService dialogs,
        Func<string, Func<Project, Project>, bool> applyEdit,
        Action<HookId> openHook)
        : this(session, checks, refresher, code, previews, assemblies, gameCode, dialogs, applyEdit, openHook, null)
    {
    }

    /// <summary>
    /// Creates the view-model with its own way of delivering the progress of a check (a test delivers it at once).
    /// </summary>
    internal UpdateReviewViewModel(
        ProjectSession session,
        IUpdateCheckService checks,
        IOriginalsRefresher refresher,
        IReviewCodeService code,
        IMethodPreviewService? previews,
        IGameAssemblyService assemblies,
        IGameCodeService? gameCode,
        IDialogService dialogs,
        Func<string, Func<Project, Project>, bool> applyEdit,
        Action<HookId> openHook,
        Func<Action<PatchProgress>, IProgress<PatchProgress>>? progressFactory)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentNullException.ThrowIfNull(refresher);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(applyEdit);
        ArgumentNullException.ThrowIfNull(openHook);

        _session = session;
        _checks = checks;
        _refresher = refresher;
        _codeService = code;
        _previews = previews;
        _assemblies = assemblies;
        _gameCode = gameCode;
        _dialogs = dialogs;
        _applyEdit = applyEdit;
        _openHook = openHook;
        _progressFactory = progressFactory ?? (static handler => new Progress<PatchProgress>(handler));
        _session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// Called before a check the user asks for looks at the project: the shell commits there what the user has typed but not committed yet. False means nothing is done
    /// (the shell says why).
    /// </summary>
    internal Func<bool>? BeforeCheck { get; set; }

    /// <summary>
    /// <see cref="BeforeCheck"/> of a decision, which changes hooks: the shell also refuses it when it cannot take the change or a value is typed that cannot be applied.
    /// </summary>
    internal Func<Task<bool>>? BeforeDecision { get; set; }

    /// <summary>
    /// <see cref="BeforeCheck"/> of a preparation of the new game files.
    /// </summary>
    internal Func<bool>? BeforePreparation { get; set; }

    /// <summary>
    /// Saves the project before a preparation replaces any file, when it has unsaved changes: the old build is gone afterwards, and what the project keeps of it must be
    /// on disk by then. Null saves nothing.
    /// </summary>
    internal Func<Task<SaveOutcome>>? SaveBeforePreparation { get; set; }

    /// <summary>
    /// Where a failed check is logged.
    /// </summary>
    internal ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>
    /// Where the review is.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShownState))]
    public partial ReviewState State { get; private set; }

    /// <summary>
    /// The state whose content is shown: <see cref="State"/>, but while a check runs that of the last result, which stays until the new one replaces it. Nothing of it
    /// can be decided meanwhile.
    /// </summary>
    public ReviewState ShownState => State == ReviewState.Checking && _checked is { } last ? StateOf(last.Result.Review) : State;

    /// <summary>
    /// The hooks that are to be decided: those that are flagged or no longer match.
    /// </summary>
    public ObservableCollection<UpdateReviewRowViewModel> Rows { get; } = [];

    /// <summary>
    /// The modifiers and new fields that no longer match.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<FlaggedItem> OtherItems { get; private set; } = [];

    /// <summary>
    /// The row whose code is shown and that the commands decide.
    /// </summary>
    [ObservableProperty]
    public partial UpdateReviewRowViewModel? SelectedRow { get; set; }

    /// <summary>
    /// The old and new code of the selected hook; null while there is none, which includes every state but <see cref="ReviewState.Ready"/>.
    /// </summary>
    [ObservableProperty]
    public partial ReviewCode? Code { get; private set; }

    /// <summary>
    /// The comparison of <see cref="Code"/> as the lines of a code view: the lines of the new code are its lines, the removed ones are drawn between them.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<CodeLine> CodeLines { get; private set; } = [];

    /// <summary>
    /// The line of the new code to bring into view: the proposed one, else the first where the two differ; null when there is neither.
    /// </summary>
    public int? CodeFocusLine => Code is not { } code ? null : code.ProposedLine ?? FirstChange(code.Lines);

    /// <summary>
    /// True when the result leaves nothing to look at: no hook to decide, no error of the check and no modifier or field that no longer matches.
    /// </summary>
    [ObservableProperty]
    public partial bool IsClean { get; private set; }

    /// <summary>
    /// How much is left to review and what could not be checked; empty without a result.
    /// </summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    /// <summary>
    /// How many hooks <see cref="AcceptConfidentCommand"/> would accept.
    /// </summary>
    [ObservableProperty]
    public partial int ConfidentCount { get; private set; }

    /// <summary>
    /// What is happening or what became of the last action, in one line; null when there is nothing to say.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// What the failed preparations said, followed by the errors of the last check.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> Errors { get; private set; } = [];

    /// <summary>
    /// True from the start of <see cref="PrepareNewFilesCommand"/> until it has ended.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPreparing { get; private set; }

    /// <summary>
    /// The load of <see cref="Code"/> that was started last; for tests.
    /// </summary>
    internal Task CodeLoad { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Cancels what is running and stops following the session. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _check?.Cancel();
        _check = null;
        _preparation?.Cancel();
        _codeRequest?.Cancel();
        _codeRequest = null;
    }

    private bool CanCheck() => !IsPreparing && !_disposed;

    private bool CanPrepareNewFiles() => State == ReviewState.NeedsNewFiles && !IsPreparing && !_disposed;

    private bool CanCancel() => State == ReviewState.Checking || IsPreparing;

    private bool CanDecide() => State == ReviewState.Ready && !_disposed && SelectedRow is not null;

    private bool CanAccept() => CanDecide() && SelectedRow!.SelectedProposal is not null && IsAcceptable(SelectedRow);

    private bool CanKeepPosition() => CanDecide() && SelectedRow!.StoredIndex is not null && IsAcceptable(SelectedRow);

    private bool CanRetarget() => CanDecide() && SelectedRow!.SelectedCandidate is not null && HookEdits.Find(_checked!.Project, SelectedRow.Id) is { Layer.ReadOnly: false };

    private bool CanAcceptConfident() => State == ReviewState.Ready && !_disposed && ConfidentCount > 0;

    private bool CanOpenHook() => SelectedRow is not null;

    private bool CanSkip() => SelectedRow is not null && Rows.Count > 1;

    private bool IsAcceptable(UpdateReviewRowViewModel row) => UpdateDecisions.CanAccept(_checked!.Project, _checked.Result.Review, row.Review);

    /// <summary>
    /// Checks the project as it is now against the game files and lists what is to be decided. The context fingerprints the check computed are kept in
    /// <see cref="ProjectSession.Contexts"/> and the hooks that no longer match are flagged. Cancels an earlier check; when the project changes while it is checked, it is
    /// checked once more.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCheck), AllowConcurrentExecutions = true)]
    private async Task CheckAsync()
    {
        if (BeforeCheck?.Invoke() != false)
        {
            await RunCheckAsync(null);
        }
    }

    /// <summary>
    /// <see cref="CheckCommand"/> for a check nobody asked for, which leaves alone what is typed.
    /// </summary>
    internal Task StartCheckAsync() => RunCheckAsync(null);

    private async Task<bool> IsReadyToDecideAsync() => BeforeDecision is null || await BeforeDecision();

    // Whether the last result is of the game folder the project has now.
    internal bool IsOfCurrentFolder => _checked is { } last && IsCurrentFolder(last.Folder);

    // How many of the listed hooks still differ from the game files. Counted from the project as it is now, so that a hook that was accepted, deleted or put on
    // another method since the check is not one of them.
    internal int CountUnmatched()
    {
        if (_checked is not { } last)
        {
            return 0;
        }

        var project = _session.Project;

        return Rows.Count(row => HookEdits.Find(project, row.Id) is { Hook: var hook }
            && HookEdits.Find(last.Project, row.Id) is { Hook: var reviewed }
            && MethodHooks.MethodOf(hook) == MethodHooks.MethodOf(reviewed)
            && (row.Status == ReviewStatus.MethodMissing
                || (row.Review.CurrentHash is { } current && !string.Equals(hook.MsilHash, current, StringComparison.Ordinal))));
    }

    // Adds the flags a check could not add, to the project as it is now; a project that changed otherwise meanwhile is checked again.
    internal Task ApplyPendingFlagsAsync()
    {
        if (!_flagsPending || _disposed || State == ReviewState.Checking || _checked is not { } last)
        {
            return Task.CompletedTask;
        }

        _flagsPending = false;
        if (!IsStillCurrent(last.Project, last.Folder))
        {
            return RunCheckAsync(null);
        }

        Publish(last.Project, last.Folder, last.Files, last.Result, null);

        return Task.CompletedTask;
    }

    // Before a patch run: waits for the check that is going, adds the flags a check could not add, and checks when there is no result for the project and the game
    // files as they are now. Cancelling ends the wait only: the check goes on.
    // False when there is neither a current result nor the one of a check made for this run: what is listed can then be older than the game files.
    internal async Task<bool> EnsureCheckedAsync(CancellationToken ct)
    {
        await WaitForCheckAsync(ct);
        await ApplyPendingFlagsAsync().WaitAsync(ct);
        var published = _checksPublished;
        if (!_disposed && !HasCurrentResult())
        {
            await RunCheckAsync(null).WaitAsync(ct);
        }

        // A newer check can have taken over from the one that was waited for.
        await WaitForCheckAsync(ct);

        return HasCurrentResult() || _checksPublished != published;
    }

    // What to ask before a run writes, because some hooks it would apply may be out of place; null when each of them was checked and is in the method body it was
    // made for. Without a check of the run's own (isChecked), none of them counts as checked.
    internal string? UnverifiedHooksQuestion(ResolvedProject resolved, bool isChecked)
    {
        var reviews = new Dictionary<(HookId Id, string Assembly), HookReview>();
        if (isChecked && _checked is { } last && IsStillCurrent(last.Project, last.Folder))
        {
            foreach (var review in last.Result.Review.Hooks)
            {
                _ = reviews.TryAdd((review.Id, review.AssemblyName), review);
            }
        }

        var changed = 0;
        var missed = 0;
        foreach (var manifest in resolved.Manifests)
        {
            var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
            foreach (var each in manifest.Hooks)
            {
                _ = byName.TryAdd(each.Hook.Name, each.Hook);
            }

            foreach (var hook in manifest.Hooks.Select(static each => each.Hook).Where(hook => !MethodHooks.IsSkipped(hook, byName)))
            {
                if (!reviews.TryGetValue((hook.Id, hook.AssemblyName), out var review) || review.Status == ReviewStatus.NotReviewed)
                {
                    missed++;
                }
                else if (review.Status != ReviewStatus.NotApplicable && !string.Equals(review.CurrentHash, hook.MsilHash, StringComparison.Ordinal))
                {
                    changed++;
                }
            }
        }

        if (changed + missed == 0)
        {
            return null;
        }

        var found = Sentences(
            changed switch
            {
                0 => null,
                1 => "1 hook is in a method that changed or is gone since it was made.",
                _ => string.Create(CultureInfo.InvariantCulture, $"{changed} hooks are in methods that changed or are gone since they were made."),
            },
            missed switch
            {
                0 => null,
                1 => "1 hook could not be checked against the game files.",
                _ => string.Create(CultureInfo.InvariantCulture, $"{missed} hooks could not be checked against the game files."),
            });
        var would = changed + missed == 1 ? "It would be patched at its old position." : "They would be patched at their old positions.";

        return $"{found} {would} Patch anyway?";
    }

    private async Task WaitForCheckAsync(CancellationToken ct)
    {
        while (_check is not null && !_disposed)
        {
            await _checkEnded.WaitAsync(ct);
        }
    }

    // Whether the last result still says what a check would say now.
    private bool HasCurrentResult() =>
        _checked is { Files: { } files } last
        && IsStillCurrent(last.Project, last.Folder)
        && !last.Result.Review.Hooks.Any(static review => review.Status == ReviewStatus.NotReviewed)
        && string.Equals(files, GameFilesOf(last.Merged, last.Folder), StringComparison.Ordinal);

    // What tells that the game files are still those a result was made from: the size and write time of each assembly of the project and of its _Original copy. Null for
    // a network folder, which is not looked at here, and for files that cannot be looked at.
    private static string? GameFilesOf(ResolvedProject project, string folder)
    {
        if (ProjectCardViewModel.IsNetworkOrDevicePath(folder))
        {
            return null;
        }

        var files = new StringBuilder();
        try
        {
            foreach (var assembly in project.Manifests.Select(static manifest => manifest.AssemblyName))
            {
                var extension = Path.GetExtension(assembly);
                foreach (var name in new[] { assembly, assembly[..^extension.Length] + "_Original" + extension })
                {
                    var file = new FileInfo(Path.Combine(folder, name));
                    _ = files.Append(name).Append('|');
                    _ = file.Exists
                        ? files.Append(CultureInfo.InvariantCulture, $"{file.Length}|{file.LastWriteTimeUtc.Ticks}")
                        : files.Append("missing");
                    _ = files.Append('\n');
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return files.ToString();
    }

    // True when this check published its result. The note is what the user is told with the result.
    private async Task<bool> RunCheckAsync(string? note)
    {
        if (_disposed)
        {
            return false;
        }

        using var run = new CancellationTokenSource();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var earlier = _check;
        _check = run;
        _checkEnded = ended.Task;
        earlier?.Cancel();
        State = ReviewState.Checking;
        Message = note ?? _checking;

        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var project = _session.Project;
                var resolved = WithHeldContexts(project);
                var folder = _session.ResolveFolder(project.TargetDirectory);
                if (folder.Length == 0)
                {
                    Fail(_gameFolderReason);

                    return false;
                }

                var files = GameFilesOf(resolved, folder);
                var progress = _progressFactory(report => OnProgress(run, report));
                var result = await _checks.CheckAsync(new UpdateCheckRequest(resolved, folder, null), progress, run.Token);
                if (!IsLive(run))
                {
                    return false;
                }

                if (IsStillCurrent(project, folder))
                {
                    Publish(project, folder, files, result, note);
                    _checksPublished++;

                    return true;
                }
            }

            Restore(_keptChanging);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            // Cancelled by the user, a newer check or Dispose: whoever did so has set the state.
        }
        catch (DirectoryNotFoundException ex) when (IsLive(run))
        {
            Logger.LogError(ex, "The game update check failed");
            Fail($"The game folder '{_session.ResolveFolder(_session.Project.TargetDirectory)}' does not exist. Check it in Project settings.");
        }
#pragma warning disable CA1031 // Any exception of the check ends it with a message: it reads assemblies, which can fail with exceptions nobody can list.
        catch (Exception ex) when (IsLive(run))
#pragma warning restore CA1031
        {
            Logger.LogError(ex, "The game update check failed");
            Fail(OneLine(ex.Message));
        }
#pragma warning disable CA1031 // A check that was superseded, cancelled or disposed of has nobody to tell, and must not take the command down.
        catch (Exception) when (!IsLive(run))
#pragma warning restore CA1031
        {
            // The run that took over has set the state.
        }
        finally
        {
            if (ReferenceEquals(_check, run))
            {
                _check = null;
            }

            ended.SetResult();
        }

        return false;
    }

    private bool IsLive(CancellationTokenSource run) => !_disposed && ReferenceEquals(_check, run) && !run.IsCancellationRequested;

    private void OnProgress(CancellationTokenSource run, PatchProgress report)
    {
        if (IsLive(run))
        {
            Message = report.Total > 0 ? string.Create(CultureInfo.InvariantCulture, $"{report.Stage} ({report.Done} of {report.Total})") : report.Stage;
        }
    }

    // The project as a patch run would save it: a context that is only held can be all there is left of the old build.
    private ResolvedProject WithHeldContexts(Project project)
    {
        var held = _session.Contexts.Apply(project);

        return ReferenceEquals(held, project) ? _session.Resolved : new LayerMerger().Merge(held);
    }

    // A save adds only contexts that the check was given or has computed itself, so it leaves the result as good as it was.
    private bool IsStillCurrent(Project project, string folder) =>
        IsCurrentFolder(folder)
        && (ReferenceEquals(project, _session.Project) || HookContexts.Without(project).Equals(HookContexts.Without(_session.Project)));

    private bool IsCurrentFolder(string folder)
    {
        var now = _session.ResolveFolder(_session.Project.TargetDirectory);

        return now.Length > 0 && GameFolderLock.IsSameFolder(folder, now);
    }

    private void Publish(Project project, string folder, string? files, UpdateCheckResult result, string? note)
    {
        var report = result.Review;
        _session.Contexts.Record(project, TrustedStamps(project, report, result.Stamps));

        // Not asked for when there is nothing to flag: an edit, even one that changes nothing, clears the editor's messages.
        var refused = !ReferenceEquals(UpdateDecisions.FlagUnresolved(_session.Project, report), _session.Project)
            && !_applyEdit(_flagEdit, current => UpdateDecisions.FlagUnresolved(current, report));

        _flagsPending = refused;

        var selected = SelectedRow;
        var position = selected is null ? 0 : Math.Max(0, Rows.IndexOf(selected));
        SelectedRow = null;

        _checked = new Checked(result, _session.Project, folder, files);
        Rows.Clear();
        foreach (var review in report.Hooks)
        {
            if (HookEdits.Find(_checked.Project, review.Id) is { Hook: var hook }
                && (hook.Flagged || review.Status is not (ReviewStatus.Unchanged or ReviewStatus.NotApplicable)))
            {
                Rows.Add(new UpdateReviewRowViewModel(review, hook, BlockedReason(review, hook)));
            }
        }

        var stale = !report.StaleOriginals.IsDefaultOrEmpty;
        if (!stale)
        {
            _seen.UnionWith(Rows.Select(static row => (row.AssemblyName, row.Id)));
            _ = _seen.RemoveWhere(key => HookEdits.Find(_session.Project, key.Id) is null);
        }

        OtherItems = result.OtherItems.IsDefault ? [] : result.OtherItems;
        var errors = ErrorsOf(report);
        Errors = [.. _failures, .. errors];
        IsClean = Rows.Count == 0 && errors.Count == 0 && OtherItems.Count == 0;
        Summary = SummaryOf(report, stale, errors.Count > 0);
        CountConfident();
        State = StateOf(report);
        SelectedRow = Rows.FirstOrDefault(row => row.Id == selected?.Id && row.AssemblyName == selected.AssemblyName)
            ?? (Rows.Count > 0 ? Rows[Math.Min(position, Rows.Count - 1)] : null);

        var staleMessage = stale
            ? $"The game files have changed: {string.Join(", ", report.StaleOriginals)}. Prepare the new build before reviewing the hooks."
            : null;
        Message = Sentences(note, refused ? _notFlagged : null, staleMessage);
        NotifyCommands();
    }

    // A hook that counts the instructions of earlier hooks was stamped in a body that may not be the one it is applied to: one of those hooks is still to be
    // decided, or the hook is flagged because they changed. Its stamp would later say that it belongs where it is now.
    private static IEnumerable<(HookId Id, string Fingerprint)> TrustedStamps(Project project, ReviewReport report,
        ImmutableArray<(HookId Id, string Fingerprint)> stamps)
    {
        if (stamps.IsDefaultOrEmpty)
        {
            return [];
        }

        return stamps.Where(stamp =>
            HookEdits.Find(project, stamp.Id) is not { Hook: var hook }
            || !HookDeletion.CountsEarlierInstructions(hook)
            || (!(hook.Flagged && !UpdateDecisions.IsFlaggedByUser(hook))
                && report.Hooks.FirstOrDefault(review => review.Id == stamp.Id) is var review
                && (review is null || !UpdateDecisions.IsBehindUndecided(project, report, review, hook))));
    }

    private static string? Sentences(params string?[] sentences) =>
        string.Join(' ', sentences.Where(static sentence => sentence is not null)) is { Length: > 0 } text ? text : null;

    private static ReviewState StateOf(ReviewReport report) => report.StaleOriginals.IsDefaultOrEmpty ? ReviewState.Ready : ReviewState.NeedsNewFiles;

    private static List<string> ErrorsOf(ReviewReport report) =>
        [.. report.Diagnostics.Where(static diagnostic => diagnostic.Severity == Severity.Error).Select(static diagnostic => diagnostic.Message)];

    // "All hooks match" is only said when every hook was checked and the check reported no error.
    private string SummaryOf(ReviewReport report, bool stale, bool hasErrors)
    {
        var missed = report.Hooks.Count(static review => review.Status == ReviewStatus.NotReviewed);
        var couldNot = missed switch
        {
            0 => string.Empty,
            1 => ", 1 hook could not be checked",
            _ => string.Create(CultureInfo.InvariantCulture, $", {missed} hooks could not be checked"),
        };

        if (stale)
        {
            return "The hooks can be reviewed once the new build is prepared" + couldNot;
        }

        if (Rows.Count > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Rows.Count} of {_seen.Count} still to review") + couldNot;
        }

        if (hasErrors || missed > 0)
        {
            return "No hook needs review, but not everything could be checked" + couldNot;
        }

        return OtherItems.Count switch
        {
            0 => "All hooks match the game files",
            1 => "All hooks match the game files, but 1 modifier or field does not",
            _ => string.Create(CultureInfo.InvariantCulture, $"All hooks match the game files, but {OtherItems.Count} modifiers or fields do not"),
        };
    }

    // Why a hook whose method was read cannot be accepted yet; null for one that can, and for one whose review already says why not.
    private string? BlockedReason(HookReview review, HookDefinition hook)
    {
        if (review.CurrentHash is null
            || review.Status is ReviewStatus.BaseUnresolved or ReviewStatus.MethodMissing or ReviewStatus.NotReviewed or ReviewStatus.NotApplicable)
        {
            return null;
        }

        if (HookEdits.Find(_checked!.Project, review.Id) is { Layer.ReadOnly: true })
        {
            return "This hook is in a read-only layer file";
        }

        return HookDeletion.CountsEarlierInstructions(hook) && UpdateDecisions.IsBehindUndecided(_checked.Project, _checked.Result.Review, review, hook)
            ? _decideEarlier
            : null;
    }

    private void Fail(string message)
    {
        Clear();
        State = ReviewState.Failed;
        Message = message;
    }

    // Drops the result, with everything that is shown of it.
    private void Clear()
    {
        _checked = null;
        _flagsPending = false;
        SelectedRow = null;
        Rows.Clear();
        OtherItems = [];
        Errors = [.. _failures];
        Summary = string.Empty;
        ConfidentCount = 0;
        IsClean = false;
    }

    // Back to the last result, which the list still shows, after a check that gave none.
    private void Restore(string message)
    {
        State = _checked is null ? ReviewState.NotChecked : StateOf(_checked.Result.Review);
        Message = message;
    }

    private List<HookReview> Confident()
    {
        if (_checked is not { } last || StateOf(last.Result.Review) != ReviewState.Ready)
        {
            return [];
        }

        var project = _session.Project;

        return
        [
            .. Rows.Select(static row => row.Review).Where(review =>
                review.Status is ReviewStatus.Confirmed or ReviewStatus.Moved
                && !review.Proposals.IsDefaultOrEmpty
                && UpdateDecisions.MisfitAt(review, review.Proposals[0].InjectionIndex) is null
                && UpdateDecisions.CanAccept(project, last.Result.Review, review)
                && !UpdateDecisions.IsFlaggedByUser(HookEdits.Find(project, review.Id)!.Value.Hook)),
        ];
    }

    private void CountConfident() => ConfidentCount = Confident().Count;

    /// <summary>
    /// Puts the selected hook at its selected proposal.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAccept))]
    private async Task AcceptAsync()
    {
        if (!await IsReadyToDecideAsync() || !CanDecide() || SelectedRow!.SelectedProposal is not { Index: var index })
        {
            return;
        }

        var review = SelectedRow.Review;
        var report = _checked!.Result.Review;
        if (SaysWhyNotAccepted(review, index))
        {
            return;
        }

        await DecideAsync([review], $"Accept {review.Name}", project => UpdateDecisions.Accept(project, report, review, index));
    }

    /// <summary>
    /// Keeps the selected hook at the index it has, for the method as it is now.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanKeepPosition))]
    private async Task KeepPositionAsync()
    {
        if (!await IsReadyToDecideAsync() || !CanDecide() || SelectedRow!.StoredIndex is not { } index)
        {
            return;
        }

        var review = SelectedRow.Review;
        var report = _checked!.Result.Review;
        if (SaysWhyNotAccepted(review, index))
        {
            return;
        }

        await DecideAsync([review], $"Keep the position of {review.Name}", project => UpdateDecisions.Accept(project, report, review, index));
    }

    /// <summary>
    /// Puts the selected hook on the chosen candidate method.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRetarget))]
    private async Task RetargetAsync()
    {
        if (!await IsReadyToDecideAsync() || !CanDecide() || SelectedRow!.SelectedCandidate is not { Candidate: var candidate })
        {
            return;
        }

        var review = SelectedRow.Review;

        await DecideAsync([review], $"Retarget {review.Name}", project => Retarget(project, review, candidate));
    }

    /// <summary>
    /// Puts every confirmed and moved hook at its best proposal, as one edit; hooks the user flagged are left alone.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAcceptConfident))]
    private async Task AcceptConfidentAsync()
    {
        if (!await IsReadyToDecideAsync())
        {
            return;
        }

        var confident = Confident();
        if (State != ReviewState.Ready || confident.Count == 0)
        {
            return;
        }

        var report = _checked!.Result.Review;
        var description = confident.Count == 1 ? $"Accept {confident[0].Name}" : string.Create(CultureInfo.InvariantCulture, $"Accept {confident.Count} hooks");

        await DecideAsync(confident, description, project => UpdateDecisions.AcceptConfident(project, report));
    }

    // True when the hook does not fit its method at the index, which the message then says.
    private bool SaysWhyNotAccepted(HookReview review, int index)
    {
        if (UpdateDecisions.MisfitAt(review, index) is not { } problem)
        {
            return false;
        }

        Message = string.Create(CultureInfo.InvariantCulture, $"{review.Name} cannot be applied at index {index}, so nothing was changed. {problem}");

        return true;
    }

    // The contexts that are only held are put into the project with the move: they are held for the method each hook is on, and a hook that is flagged by the move
    // needs its own to be found again.
    private Project Retarget(Project project, HookReview review, MethodCandidate candidate)
    {
        var held = _session.Contexts.Apply(project);
        var moved = UpdateDecisions.Retarget(held, review, candidate);

        return ReferenceEquals(moved, held) ? project : moved;
    }

    private async Task DecideAsync(List<HookReview> reviews, string description, Func<Project, Project> edit)
    {
        if (HaveChangedSinceCheck(reviews))
        {
            await RunCheckAsync(_changedSinceCheck);
        }
        else if (_applyEdit(description, edit))
        {
            await RunCheckAsync(null);
        }
    }

    // A position was worked out with the hook and the other hooks of its method as they were, in the game files of one folder.
    private bool HaveChangedSinceCheck(IEnumerable<HookReview> reviews)
    {
        var last = _checked!;
        if (!IsCurrentFolder(last.Folder))
        {
            return true;
        }

        var before = last.Merged;
        var now = _session.Resolved;

        return reviews.Any(review =>
        {
            if (HookEdits.Find(last.Project, review.Id) is not { Hook: var was }
                || HookEdits.Find(_session.Project, review.Id) is not { Hook: var current }
                || !IsSameRecord(was, current))
            {
                return true;
            }

            var method = MethodHooks.MethodOf(was);
            var earlier = HooksOn(before, method);
            var later = HooksOn(now, method);

            return earlier.Count != later.Count || !earlier.Zip(later).All(static pair => IsSameRecord(pair.First, pair.Second));
        });
    }

    private static List<HookDefinition> HooksOn(ResolvedProject resolved, (string, string, string, MethodExposure, string, string) method) =>
        [.. resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static each => each.Hook).Where(hook => MethodHooks.MethodOf(hook) == method)];

    // A context that a save added to a hook that had none is no edit of the hook.
    private static bool IsSameRecord(HookDefinition was, HookDefinition now) =>
        was.Equals(now) || (was.ContextFingerprint is null && was.Equals(now with { ContextFingerprint = null }));

    /// <summary>
    /// Replaces the <c>_Original</c> copy of every assembly whose game file has changed, after a confirmation, and checks again. The contexts recorded from the old
    /// copies are kept in the project first. The old copies are kept as backups, which the old code of the review is read from.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPrepareNewFiles))]
    private async Task PrepareNewFilesAsync()
    {
        if (BeforePreparation?.Invoke() == false || !CanPrepareNewFiles())
        {
            return;
        }

        var folder = _checked!.Folder;

        // What was just committed can be another game folder, and the files that changed are those of the one that was checked.
        if (!IsCurrentFolder(folder))
        {
            await RunCheckAsync(_changedSinceCheck);

            return;
        }

        var confirmed = _checked.Result.Review.StaleOriginals;
        using var preparation = new CancellationTokenSource();
        _preparation = preparation;
        IsPreparing = true;
        try
        {
            await PrepareAsync(folder, confirmed, preparation.Token);
        }
        finally
        {
            _preparation = null;
            IsPreparing = false;
        }
    }

    private async Task PrepareAsync(string folder, ImmutableArray<string> confirmed, CancellationToken ct)
    {
        var question = $"Replace the _Original copy of {string.Join(", ", confirmed)} in {folder} with a copy of the current file? "
            + "The project is saved first, with any unsaved changes, so that what it keeps of the old build is on disk. Each old copy is kept next to it as a .bak file.";
        if (!await _dialogs.ConfirmAsync("Prepare the new build", question, "Save and prepare", "Cancel") || ct.IsCancellationRequested)
        {
            return;
        }

        // The files may have changed while the question was open: only what is still stale is replaced.
        if (!await RunCheckAsync(null) || ct.IsCancellationRequested || _checked is not { } latest)
        {
            return;
        }

        var sameFolder = GameFolderLock.IsSameFolder(folder, latest.Folder);
        ImmutableArray<string> assemblies = sameFolder
            ? [.. confirmed.Intersect(latest.Result.Review.StaleOriginals, StringComparer.OrdinalIgnoreCase)]
            : [];
        var unread = sameFolder ? CouldNotBeRead(confirmed.Except(assemblies, StringComparer.OrdinalIgnoreCase), latest.Result.Review) : null;
        if (assemblies.IsEmpty)
        {
            Message = unread is null ? _nothingToPrepare : $"{unread} Nothing was changed.";

            return;
        }

        if (!KeepContexts())
        {
            Message = _contextsNotKept;

            return;
        }

        if (!await SaveProjectAsync(folder, ct))
        {
            return;
        }

        Message = _preparingFiles;
        string? failure = null;
        try
        {
            Remember(folder, await _refresher.RefreshAsync(folder, assemblies, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Message = _preparationCancelled;

            return;
        }
        catch (OriginalsRefreshException ex)
        {
            Remember(folder, ex.Refreshed);
            failure = ex.Message;
        }
#pragma warning disable CA1031 // Whatever the refresher throws is told to the user: the files may be half prepared, which must not be silent.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex.Message;
        }

        // Also after a failure, which may have replaced some of the files; and before the dialog, which stays open while others read the folder.
        _assemblies.Invalidate(folder);
        _gameCode?.Invalidate(folder);
        if (failure is not null)
        {
            await ReportFailureAsync(failure);
        }

        _seen.Clear();
        Clear();
        await RunCheckAsync(unread);
    }

    // The check lists an assembly it cannot read with an error, not as stale.
    private static string? CouldNotBeRead(IEnumerable<string> assemblies, ReviewReport report)
    {
        var unread = assemblies
            .Where(assembly => report.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == Severity.Error && string.Equals(diagnostic.Assembly, assembly, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return unread.Count > 0 ? $"{_unreadable}{string.Join(", ", unread)}." : null;
    }

    // False when the preparation is not to go on; the message says why.
    private async Task<bool> SaveProjectAsync(string folder, CancellationToken ct)
    {
        if (!_session.IsDirty || SaveBeforePreparation is not { } save)
        {
            return true;
        }

        var outcome = await save();
        if (!outcome.Completed)
        {
            Message = outcome.Error is { } error
                ? $"The project was not saved, so no file was replaced. {error}"
                : "Saving the project was cancelled, so no file was replaced.";
        }
        else if (ct.IsCancellationRequested)
        {
            Message = _preparationCancelled;
        }
        else if (!IsCurrentFolder(folder))
        {
            // A save under another name can resolve a relative game folder elsewhere.
            Message = "The project was saved, and its game folder is another one now, so no file was replaced.";
        }
        else
        {
            return true;
        }

        return false;
    }

    // The new copies cannot give the contexts of the old build, so they go into the project before the old ones are replaced.
    private bool KeepContexts()
    {
        if (ReferenceEquals(_session.Contexts.Apply(_session.Project), _session.Project))
        {
            return true;
        }

        _ = _applyEdit(_contextEdit, _session.Contexts.Apply);

        return ReferenceEquals(_session.Contexts.Apply(_session.Project), _session.Project);
    }

    private void Remember(string folder, ImmutableArray<RefreshedOriginal> refreshed)
    {
        foreach (var original in refreshed)
        {
            _backups[Path.GetFullPath(original.Assembly, folder)] = original.BackupPath;
        }
    }

    private async Task ReportFailureAsync(string message)
    {
        _failures.Add(message);
        Errors = [.. _failures];

        // Also after Dispose: the message can name the only file that holds an old build.
        await _dialogs.ShowErrorAsync("Prepare the new build", message);
    }

    /// <summary>
    /// Cancels the check or the preparation that is running. A preparation that has started to replace files is finished.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _preparation?.Cancel();
        if (_check is { } run)
        {
            _check = null;
            run.Cancel();
            Restore(_cancelled);
        }
    }

    /// <summary>
    /// Opens the editor of the selected hook.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpenHook))]
    private void OpenHook()
    {
        if (SelectedRow is { } row)
        {
            _openHook(row.Id);
        }
    }

    /// <summary>
    /// Leaves the selected hook for later and selects the next row, or the first after the last.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSkip))]
    private void Skip()
    {
        if (CanSkip())
        {
            SelectedRow = Rows[(Rows.IndexOf(SelectedRow!) + 1) % Rows.Count];
        }
    }

    private void LoadCode()
    {
        _codeRequest?.Cancel();
        _codeRequest = null;
        Code = null;
        if (_disposed || ShownState != ReviewState.Ready || SelectedRow is not { } row || _checked is not { } last)
        {
            return;
        }

        var request = new CancellationTokenSource();
        _codeRequest = request;
        CodeLoad = LoadCodeAsync(last, row, request);
    }

    private async Task LoadCodeAsync(Checked last, UpdateReviewRowViewModel row, CancellationTokenSource request)
    {
        var ct = request.Token;
        try
        {
            if (HookEdits.Find(last.Project, row.Id) is not { Hook: var hook })
            {
                return;
            }

            var key = new MethodKey(hook.AssemblyName, hook.TypeName, hook.Signature);
            var (index, why) = await OriginalIndexAsync(last, row, hook, key, ct);
            ct.ThrowIfCancellationRequested();

            var old = _backups.GetValueOrDefault(Path.GetFullPath(hook.AssemblyName, last.Folder));
            var code = await _codeService.LoadAsync(last.Folder, old, key, index, ct);
            if (!ct.IsCancellationRequested)
            {
                Code = why is null ? code : code with { Note = code.Note is null ? why : $"{code.Note} {why}" };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Another row, proposal or state has taken over.
        }
#pragma warning disable CA1031 // The code is shown from assemblies, which can fail to read with exceptions nobody can list; the decision does not depend on it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!ct.IsCancellationRequested)
            {
                Code = new ReviewCode([], null, OneLine(ex.Message));
            }
        }
        finally
        {
            if (ReferenceEquals(_codeRequest, request))
            {
                _codeRequest = null;
            }

            request.Dispose();
        }
    }

    // The selected proposal counted on the untouched game method, which the code is shown from; or why it cannot be.
    private async ValueTask<(int? Index, string? Why)> OriginalIndexAsync(Checked last, UpdateReviewRowViewModel row, HookDefinition hook, MethodKey key,
        CancellationToken ct)
    {
        if (row.SelectedProposal is not { Index: var proposed })
        {
            return (null, null);
        }

        if (!HookDeletion.CountsEarlierInstructions(hook))
        {
            return (proposed, null);
        }

        const string notShown = "The proposed line cannot be shown";
        if (UpdateDecisions.IsBehindUndecided(last.Project, last.Result.Review, row.Review, hook))
        {
            return (null, $"{notShown}: {_decideEarlier.ToLowerInvariant()}.");
        }

        if (HaveChangedSinceCheck([row.Review]))
        {
            return (null, $"{notShown}: the hooks of the method changed since the check.");
        }

        if (_previews is null)
        {
            return (null, $"{notShown}, as the earlier hooks of the method cannot be applied here.");
        }

        var preview = await _previews.WeaveAsync(_session, last.Folder, key, row.Id, ct);
        if (preview.Preview is not { IsIncomplete: false } woven)
        {
            return (null, $"{notShown}: {preview.Problem ?? "an earlier hook of the method could not be applied."}");
        }

        var original = proposed >= 0 && proposed < woven.Rows.Length
            ? woven.Rows.Skip(proposed).Select(static each => each.OriginalIndex).FirstOrDefault(static index => index is not null)
            : null;

        return original is null ? (null, $"{notShown}: it is outside the method.") : (original, null);
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        CountConfident();
        NotifyCommands();
    }

    partial void OnCodeChanged(ReviewCode? value) => CodeLines = value is null ? [] : [.. value.Lines.Select(ViewLine)];

    private static CodeLine ViewLine(DiffLine line) => line.Kind switch
    {
        DiffKind.Added => new CodeLine(CodeLineKind.Added, line.Text, line.Line, null, null, null, false),
        DiffKind.Removed => new CodeLine(CodeLineKind.Removed, line.Text, null, null, null, null, false),
        _ => new CodeLine(CodeLineKind.Game, line.Text, line.Line, line.Line, null, null, false),
    };

    // A removed line has no number of the new code: the line that stands where it was is the one after it, or the last before it.
    private static int? FirstChange(ImmutableArray<DiffLine> lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Kind != DiffKind.Same)
            {
                return lines.Skip(i).FirstOrDefault(static line => line.Line is not null)?.Line ?? lines.Take(i).LastOrDefault(static line => line.Line is not null)?.Line;
            }
        }

        return null;
    }

    partial void OnStateChanged(ReviewState value)
    {
        // While a check runs the code of the selected row stays, with the row.
        if (value != ReviewState.Checking)
        {
            LoadCode();
        }

        NotifyCommands();
    }

    partial void OnSelectedRowChanged(UpdateReviewRowViewModel? oldValue, UpdateReviewRowViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnSelectedRowPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnSelectedRowPropertyChanged;
        }

        LoadCode();
        NotifyCommands();
    }

    partial void OnIsPreparingChanged(bool value) => NotifyCommands();

    partial void OnConfidentCountChanged(int value) => AcceptConfidentCommand.NotifyCanExecuteChanged();

    private void OnSelectedRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateReviewRowViewModel.SelectedProposal))
        {
            LoadCode();
        }

        NotifyCommands();
    }

    private void NotifyCommands()
    {
        CheckCommand.NotifyCanExecuteChanged();
        PrepareNewFilesCommand.NotifyCanExecuteChanged();
        AcceptCommand.NotifyCanExecuteChanged();
        AcceptConfidentCommand.NotifyCanExecuteChanged();
        KeepPositionCommand.NotifyCanExecuteChanged();
        RetargetCommand.NotifyCanExecuteChanged();
        OpenHookCommand.NotifyCanExecuteChanged();
        SkipCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// A result of the check with the project and the game folder it belongs to; the project has the flags the check added.
    /// </summary>
    private sealed record Checked(UpdateCheckResult Result, Project Project, string Folder, string? Files)
    {
        private ResolvedProject? _merged;

        public ResolvedProject Merged => _merged ??= new LayerMerger().Merge(Project);
    }
}
