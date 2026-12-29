using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.App.ViewModels;

/// <summary>
/// How the editor shell wires in the game update review.
/// </summary>
public sealed class EditorViewModelReviewTests : IDisposable
{
    private const string _newHash = "new=";

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeUpdateCheckService _checks = new();
    private readonly FakeOriginalsRefresher _refresher = new();
    private readonly FakeReviewCodeService _code = new();
    private readonly ListLogger _logger = new();

    // What the fake check finds for a hook; every other hook is unchanged.
    private readonly Dictionary<HookId, ReviewStatus> _findings = [];

    // Hooks the fake check reviews although their method still has the stored hash, as it does with a flagged hook.
    private readonly HashSet<HookId> _stillMatching = [];
    private ImmutableArray<string> _stale = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SimpleHook Hurt => EditorCorpus.PlayerHurt;

    private static SimpleHook Spawned => EditorCorpus.EntitySpawned;

    private string GameFolder => _temp.Combine("game");

    public void Dispose() => _temp.Dispose();

    private async Task<ProjectSession> OpenSessionAsync(string? targetDirectory = null, bool withCore = true, Func<Project, Project>? change = null)
    {
        Directory.CreateDirectory(GameFolder);
        if (withCore)
        {
            await File.WriteAllBytesAsync(Path.Combine(GameFolder, "Oxide.Core.dll"), [0], Token);
        }

        _checks.OnCheck ??= (request, _) => Task.FromResult(Result(request));
        var project = EditorCorpus.Project() with { TargetDirectory = targetDirectory ?? GameFolder, OxideCorePath = null };

        return await EditorCorpus.OpenAsync(_temp, change?.Invoke(project) ?? project, ct: Token);
    }

    private EditorViewModel Edit(ProjectSession session) =>
        new(session, _dialogs, _picker, _windows, _assemblies, _runner, checks: _checks, refresher: _refresher, reviewCode: _code, logger: _logger);

    private async Task<(ProjectSession Session, EditorViewModel Editor)> CreateAsync()
    {
        var session = await OpenSessionAsync();

        return (session, Edit(session));
    }

    private UpdateCheckResult Result(UpdateCheckRequest request)
    {
        var reviews = new List<HookReview>();
        foreach (var hook in request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook))
        {
            var status = _findings.GetValueOrDefault(hook.Id, ReviewStatus.Unchanged);
            ImmutableArray<AnchorProposal> proposals = status == ReviewStatus.Moved ? [new AnchorProposal(9, 0.95, "match")] : [];
            var hash = status switch
            {
                ReviewStatus.MethodMissing => null,
                _ when status == ReviewStatus.Unchanged || _stillMatching.Contains(hook.Id) => hook.MsilHash,
                _ => _newHash,
            };
            reviews.Add(new HookReview(hook.Id, hook.Name, hook.AssemblyName, status, $"why {hook.Name}", HookEdits.PlaceOf(hook)?.Index, proposals, [], hash, null));
        }

        return new UpdateCheckResult(new ReviewReport([.. reviews], _stale, []), [], []);
    }

    private TaskCompletionSource<UpdateCheckResult> HoldChecks()
    {
        var held = new TaskCompletionSource<UpdateCheckResult>();
        _checks.OnCheck = (_, ct) => held.Task.WaitAsync(ct);

        return held;
    }

    private static SimpleHook HurtOf(Project project) => Assert.IsType<SimpleHook>(HookEdits.Find(project, Hurt.Id)!.Value.Hook);

    private static SimpleHookEditorViewModel TypeDescription(EditorViewModel editor, string text)
    {
        editor.OpenHookCommand.Execute(Hurt.Id);
        var hook = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        hook.Description = text;
        Assert.True(hook.HasPendingEdits);

        return hook;
    }

    private async Task<(EditorViewModel Editor, TaskCompletionSource<ImmutableArray<RefreshedOriginal>> Refresh, Task Preparation)> PrepareAsync()
    {
        _stale = [EditorCorpus.Main];
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;
        var refresh = new TaskCompletionSource<ImmutableArray<RefreshedOriginal>>();
        _refresher.OnRefresh = (_, _, _) => refresh.Task;

        var preparation = editor.Review.PrepareNewFilesCommand.ExecuteAsync(null);
        Assert.True(editor.Review.IsPreparing);
        Assert.Single(_refresher.Requests);

        return (editor, refresh, preparation);
    }

    [Fact]
    public async Task Opening_a_project_checks_it_in_the_background()
    {
        var session = await OpenSessionAsync();
        var held = HoldChecks();

        using var editor = Edit(session);

        Assert.False(editor.StartupCheck.IsCompleted);
        Assert.Equal(ReviewState.Checking, editor.Review.State);
        var request = Assert.Single(_checks.Requests).Request;
        Assert.Equal(GameFolder, request.GameFolder);

        held.SetResult(Result(request));
        await editor.StartupCheck;

        Assert.Equal(ReviewState.Ready, editor.Review.State);
        Assert.False(session.IsDirty);
        Assert.Empty(_dialogs.Errors);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(null, false)]
    public async Task No_check_without_a_game_folder(string? targetDirectory, bool withCore)
    {
        var session = await OpenSessionAsync(targetDirectory, withCore);

        using var editor = Edit(session);
        await editor.StartupCheck;

        Assert.Empty(_checks.Requests);
        Assert.Equal(ReviewState.NotChecked, editor.Review.State);
        Assert.Null(editor.ReviewBanner);
    }

    [Fact]
    public async Task No_check_without_a_check_service()
    {
        var session = await OpenSessionAsync();

        using var editor = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, _runner);
        await editor.StartupCheck;

        Assert.Equal(ReviewState.NotChecked, editor.Review.State);
    }

    [Fact]
    public async Task The_editor_of_the_factory_checks_with_the_containers_service()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Path));
        services.AddSingleton<IDialogService>(_dialogs);
        services.AddSingleton<IFilePickerService>(_picker);
        services.AddSingleton<IWindowService>(_windows);
        services.AddSingleton<IUpdateCheckService>(_checks);
        services.AddPatcherApp();
        using var provider = services.BuildServiceProvider();
        var session = await OpenSessionAsync();

        using var editor = provider.GetRequiredService<IEditorViewModelFactory>().Create(session);
        await editor.StartupCheck;

        Assert.Single(_checks.Requests);
        Assert.Equal(ReviewState.Ready, editor.Review.State);
    }

    [Fact]
    public async Task A_failed_check_goes_to_the_log_and_the_review_message()
    {
        var session = await OpenSessionAsync();
        _checks.OnCheck = static (_, _) => Task.FromException<UpdateCheckResult>(new InvalidDataException("bad image"));

        using var editor = Edit(session);
        await editor.StartupCheck;

        Assert.Equal(ReviewState.Failed, editor.Review.State);
        Assert.Equal("bad image", editor.Review.Message);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidDataException>(entry.Exception);
        Assert.Empty(_dialogs.Errors);
        Assert.Empty(_dialogs.Confirmations);
    }

    [Fact]
    public async Task The_check_after_opening_leaves_what_the_last_command_said()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        _picker.Answer(_temp.Combine("export.opj"));
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        var notice = editor.Notice;
        Assert.NotNull(notice);

        held.SetResult(Result(_checks.Requests[0].Request));
        await editor.StartupCheck;

        Assert.True(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);
        Assert.Equal(notice, editor.Notice);
    }

    [Fact]
    public async Task The_banner_says_how_many_hooks_need_review_and_hides_on_the_review_tab()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        List<string?> changed = [];
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Null(editor.ReviewBanner);

        held.SetResult(Result(_checks.Requests[0].Request));
        await editor.StartupCheck;

        Assert.Equal("2 hooks no longer match the new game files.", editor.ReviewBanner);
        Assert.Contains(nameof(editor.ReviewBanner), changed);

        changed.Clear();
        editor.OpenUpdateReviewCommand.Execute(null);

        Assert.Equal(TabId.UpdateReview, editor.SelectedTab!.Id);
        Assert.Equal("Game update review", editor.SelectedTab.Title);
        Assert.Same(editor.Review, editor.SelectedTab.Content);
        Assert.Equal(["Game update review"], editor.Breadcrumb);
        Assert.Null(editor.ReviewBanner);
        Assert.Contains(nameof(editor.ReviewBanner), changed);

        editor.OpenSettingsCommand.Execute(null);
        Assert.Equal("2 hooks no longer match the new game files.", editor.ReviewBanner);

        editor.OpenUpdateReviewCommand.Execute(null);
        Assert.Single(editor.Tabs, static tab => tab.Id == TabId.UpdateReview);
    }

    [Fact]
    public async Task The_banner_of_one_hook_is_singular()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;

        Assert.Equal("1 hook no longer matches the new game files.", editor.ReviewBanner);
    }

    [Fact]
    public async Task No_banner_when_every_hook_matches()
    {
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;

        Assert.Null(editor.ReviewBanner);
    }

    [Fact]
    public async Task The_banner_says_that_the_game_files_have_changed()
    {
        _stale = [EditorCorpus.Main];
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;

        Assert.Equal("The game files have changed.", editor.ReviewBanner);
    }

    [Fact]
    public async Task Checking_for_a_game_update_opens_the_review_and_checks_again()
    {
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;
        _findings[Hurt.Id] = ReviewStatus.Moved;

        await editor.CheckForGameUpdateCommand.ExecuteAsync(null);

        Assert.Equal(TabId.UpdateReview, editor.SelectedTab!.Id);
        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal(Hurt.Id, Assert.Single(editor.Review.Rows).Id);
    }

    [Fact]
    public async Task Checking_for_a_game_update_while_files_are_prepared_only_opens_the_review()
    {
        var (editor, refresh, preparation) = await PrepareAsync();
        editor.OpenSettingsCommand.Execute(null);
        var checks = _checks.Requests.Count;

        await editor.CheckForGameUpdateCommand.ExecuteAsync(null);

        Assert.Equal(TabId.UpdateReview, editor.SelectedTab!.Id);
        Assert.Equal(checks, _checks.Requests.Count);
        refresh.SetResult([]);
        await preparation;
    }

    [Fact]
    public async Task Closing_the_review_tab_keeps_the_review()
    {
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;
        editor.OpenUpdateReviewCommand.Execute(null);

        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        await editor.Review.CheckCommand.ExecuteAsync(null);

        Assert.Empty(editor.Tabs);
        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal(ReviewState.Ready, editor.Review.State);
    }

    [Fact]
    public async Task The_review_opens_the_tab_of_a_hook()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;

        editor.Review.OpenHookCommand.Execute(null);

        Assert.Equal(TabId.ForHook(Spawned.Id), editor.SelectedTab!.Id);
    }

    [Fact]
    public async Task The_status_chip_counts_the_flagged_hooks()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var (session, editor) = await CreateAsync();

        await editor.StartupCheck;

        Assert.Equal("2 hooks need review", editor.Status.Text);
        Assert.True(session.IsDirty);

        editor.UndoCommand.Execute(null);
        Assert.Equal(EditorStatus.NotChecked, editor.Status);
    }

    [Fact]
    public async Task Closing_cancels_the_check()
    {
        var session = await OpenSessionAsync();
        _ = HoldChecks();
        var editor = Edit(session);

        editor.Dispose();
        await editor.StartupCheck;

        Assert.True(Assert.Single(_checks.Requests).Token.IsCancellationRequested);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task A_patch_run_waits_for_the_check_that_is_going_and_takes_the_project_with_its_flags()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        var request = _checks.Requests[0];
        _runner.Result = Written();

        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.False(run.IsCompleted);
        Assert.False(request.Token.IsCancellationRequested);
        Assert.Empty(_runner.Requests);
        Assert.Equal("Checking for a game update...", editor.PatchRun.Stage);

        held.SetResult(Result(request.Request));
        await run;

        Assert.Single(_checks.Requests);
        Assert.True(IsFlagged(Assert.Single(_runner.Requests).Project, Spawned));

        // The flagged hook is skipped, so there is nothing to ask beyond the folder.
        Assert.Equal(["Patch the game"], _dialogs.Confirmations.Select(static question => question.Title));
    }

    [Fact]
    public async Task A_patch_run_after_a_cancelled_check_checks_again()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        HoldChecks();
        using var editor = Edit(session);
        editor.Review.CancelCommand.Execute(null);
        await editor.StartupCheck;
        _checks.OnCheck = (request, _) => Task.FromResult(Result(request));
        _runner.Result = Written();

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal(2, _checks.Requests.Count);
        Assert.True(IsFlagged(Assert.Single(_runner.Requests).Project, Spawned));
    }

    [Theory]
    [InlineData("nothing", 1)]
    [InlineData("the flags were taken off", 2)]
    [InlineData("a game file", 2)]
    [InlineData("an original copy", 2)]
    public async Task A_patch_run_checks_again_when_the_project_or_the_game_files_changed(string changed, int checks)
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        switch (changed)
        {
            case "the flags were taken off":
                editor.UndoCommand.Execute(null);
                Assert.False(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);
                break;
            case "a game file":
                await File.WriteAllBytesAsync(Path.Combine(GameFolder, EditorCorpus.Main), [1], Token);
                break;
            case "an original copy":
                await File.WriteAllBytesAsync(Path.Combine(GameFolder, Path.GetFileNameWithoutExtension(EditorCorpus.Main) + "_Original.dll"), [1], Token);
                break;
        }

        _runner.Result = Written();

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal(checks, _checks.Requests.Count);
        Assert.True(IsFlagged(Assert.Single(_runner.Requests).Project, Spawned));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_patch_run_asks_before_it_writes_changed_hooks_that_could_not_be_flagged(bool confirmed)
    {
        // Nothing can be written into the lower layer, so a check cannot flag its hooks.
        _findings[Hurt.Id] = ReviewStatus.Moved;
        _findings[Spawned.Id] = ReviewStatus.MethodMissing;
        var session = await OpenSessionAsync(change: static project => project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) });
        using var editor = Edit(session);
        await editor.StartupCheck;
        _dialogs.OnConfirm = message => Task.FromResult(confirmed || message.StartsWith("Write the patched", StringComparison.Ordinal));
        _runner.Result = Written();

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        var question = _dialogs.Confirmations[^1];
        Assert.Equal("Hooks may be out of place", question.Title);
        Assert.Equal("2 hooks are in methods that changed or are gone since they were made. They would be patched at their old positions. Patch anyway?", question.Message);
        Assert.Equal(("Patch anyway", "Cancel"), (question.Accept, question.Cancel));
        Assert.Equal(ConfirmDefault.Cancel, _dialogs.ConfirmDefaults[^1]);
        Assert.Equal(confirmed ? 1 : 0, _runner.Requests.Count);
        Assert.False(editor.PatchRun.IsRunning);
        Assert.Equal(ReviewState.Ready, editor.Review.State);
        if (!confirmed)
        {
            Assert.Equal(PatchRunState.Cancelled, editor.PatchRun.State);
            Assert.Equal("Nothing was written: you chose not to patch hooks at their old positions", editor.PatchRun.ResultSummary);
        }
    }

    [Fact]
    public async Task The_run_no_longer_waits_for_an_answer_once_old_positions_are_accepted()
    {
        var session = await OpenSessionAsync();
        _checks.OnCheck = static (_, _) => Task.FromException<UpdateCheckResult>(new InvalidOperationException("no"));
        using var editor = Edit(session);
        await editor.StartupCheck;
        var engine = new TaskCompletionSource<PatchRunResult>();
        _runner.OnRun = (_, _, _) => engine.Task;

        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal("Hooks may be out of place", _dialogs.Confirmations[^1].Title);
        Assert.Equal("Starting...", editor.PatchRun.Stage);

        engine.SetResult(Written());
        await run;
    }

    [Fact]
    public async Task A_patch_run_asks_before_it_writes_hooks_that_could_not_be_checked()
    {
        var session = await OpenSessionAsync();
        _checks.OnCheck = static (_, _) => Task.FromException<UpdateCheckResult>(new InvalidOperationException("no"));
        using var editor = Edit(session);
        await editor.StartupCheck;
        _dialogs.OnConfirm = static message => Task.FromResult(message.StartsWith("Write the patched", StringComparison.Ordinal));
        var hooks = session.Resolved.Manifests.Sum(static manifest => manifest.Hooks.Count(static each => !each.Hook.Flagged));

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal($"{hooks} hooks could not be checked against the game files. They would be patched at their old positions. Patch anyway?",
            _dialogs.Confirmations[^1].Message);
        Assert.Empty(_runner.Requests);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("replaced by another, which is cancelled")]
    [InlineData("replaced by another, which ends")]
    public async Task A_patch_run_whose_check_gives_no_result_asks_about_every_hook(string check)
    {
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;

        // The game is updated after a check that found nothing.
        await File.WriteAllBytesAsync(Path.Combine(GameFolder, EditorCorpus.Main), [1], Token);
        var held = HoldChecks();
        _dialogs.OnConfirm = static message => Task.FromResult(message.StartsWith("Write the patched", StringComparison.Ordinal));
        _runner.Result = Written();
        var hooks = session.Resolved.Manifests.Sum(static manifest => manifest.Hooks.Count(static each => !each.Hook.Flagged));

        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        var other = check == "cancelled" ? Task.CompletedTask : editor.Review.CheckCommand.ExecuteAsync(null);
        if (check == "replaced by another, which ends")
        {
            held.SetResult(Result(_checks.Requests[^1].Request));
        }
        else
        {
            editor.Review.CancelCommand.Execute(null);
        }

        await other;
        await run;

        if (check == "replaced by another, which ends")
        {
            Assert.Equal(["Patch the game"], _dialogs.Confirmations.Select(static question => question.Title));
            Assert.Single(_runner.Requests);

            return;
        }

        Assert.Equal($"{hooks} hooks could not be checked against the game files. They would be patched at their old positions. Patch anyway?",
            _dialogs.Confirmations[^1].Message);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task A_verify_run_waits_for_the_check_and_asks_nothing()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync(change: static project => project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) });
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var held = HoldChecks();
        using var editor = Edit(session);
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.Zero);

        var run = editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.False(run.IsCompleted);
        held.SetResult(Result(_checks.Requests[0].Request));
        await run;

        Assert.Empty(_dialogs.Confirmations);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Cancelling_a_run_that_waits_for_the_check_leaves_the_check_going()
    {
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        var request = _checks.Requests[0];
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);

        editor.PatchRun.CancelCommand.Execute(null);
        await run;

        Assert.Equal(PatchRunState.Cancelled, editor.PatchRun.State);
        Assert.Empty(_runner.Requests);
        Assert.False(request.Token.IsCancellationRequested);
        held.SetResult(Result(request.Request));
        await editor.StartupCheck;
        Assert.Equal(ReviewState.Ready, editor.Review.State);
    }

    [Fact]
    public async Task A_patch_run_stops_when_the_game_folder_changed_during_the_check()
    {
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);
        var other = _temp.Combine("other");
        Directory.CreateDirectory(other);
        await File.WriteAllBytesAsync(Path.Combine(other, "Oxide.Core.dll"), [0], Token);
        session.Apply("Set the game folder", project => project with { TargetDirectory = other });
        _checks.OnCheck = (request, _) => Task.FromResult(Result(request));

        held.SetResult(Result(_checks.Requests[0].Request));
        await run;

        Assert.Empty(_runner.Requests);
        Assert.Equal(PatchRunState.Failed, editor.PatchRun.State);
        Assert.Equal("The game folder of the project changed while it was being checked. Run the patch again.", editor.PatchRun.ErrorMessage);
    }

    private PatchRunResult Written() => new(new PatchReport([], []) { WrittenFiles = [EditorCorpus.Main] }, TimeSpan.Zero, PatchWriteMode.InPlace, GameFolder);

    private static bool IsFlagged(ResolvedProject project, HookDefinition hook) =>
        project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(each => each.Hook.Id == hook.Id).Hook.Flagged;

    [Fact]
    public async Task A_refused_patch_run_says_to_check_for_a_game_update_first()
    {
        var (_, editor) = await CreateAsync();
        StaleOriginal suspect = new(EditorCorpus.Main, "Assembly-CSharp_Original.dll", "AA");
        _runner.OnRun = (request, _, _) => Task.FromResult(request.AllowedStaleOriginals.IsEmpty
            ? new PatchRunResult(new PatchReport([], []) { StaleOriginals = [suspect], WriteRefused = true }, TimeSpan.Zero, PatchWriteMode.InPlace, GameFolder)
            : new PatchRunResult(new PatchReport([], []) { WrittenFiles = [EditorCorpus.Main] }, TimeSpan.Zero, PatchWriteMode.InPlace, GameFolder));

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        var question = _dialogs.Confirmations[^1];
        Assert.Equal("The game may have been updated", question.Title);
        Assert.Contains("If the game was updated: choose Cancel and check for a game update first.", question.Message, StringComparison.Ordinal);
        Assert.Equal("Patch anyway", question.Accept);
        Assert.Equal([suspect], _runner.Requests[^1].AllowedStaleOriginals);
        Assert.True(editor.PatchRun.WroteFiles);
    }

    [Fact]
    public async Task A_patch_run_does_not_start_while_files_are_prepared()
    {
        var (editor, refresh, preparation) = await PrepareAsync();
        using var shell = editor;

        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        Assert.Empty(_runner.Requests);
        Assert.Equal("The new game files are being prepared. Run the patch again when that has finished.", editor.Error);
        Assert.True(editor.Review.IsPreparing);

        refresh.SetResult([]);
        await preparation;
    }

    [Fact]
    public async Task A_preparation_does_not_start_while_a_patch_run_is_going()
    {
        _stale = [EditorCorpus.Main];
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;
        var run = new TaskCompletionSource<PatchRunResult>();
        _runner.OnRun = (_, _, _) => run.Task;
        var running = editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        await editor.Review.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Empty(_refresher.Requests);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal("A patch run is in progress. Prepare the new build when it has finished.", editor.Error);

        run.SetResult(new PatchRunResult(new PatchReport([], []), TimeSpan.Zero));
        await running;
    }

    [Fact]
    public async Task Closing_waits_for_a_preparation_in_progress()
    {
        var (editor, refresh, preparation) = await PrepareAsync();
        using var shell = editor;

        var close = editor.CloseCommand.ExecuteAsync(null);
        var again = editor.CloseCommand.ExecuteAsync(null);

        Assert.False(close.IsCompleted);
        Assert.Empty(_windows.Closed);
        Assert.Equal("Closing once the new game files are prepared...", editor.Notice);
        Assert.True(editor.Review.IsPreparing);

        refresh.SetResult([FakeOriginalsRefresher.Refreshed(GameFolder, EditorCorpus.Main)]);
        await preparation;
        await close;
        await again;

        Assert.Single(_windows.Closed);
    }

    [Fact]
    public async Task Preparing_saves_the_project_before_it_replaces_a_file()
    {
        _stale = [EditorCorpus.Main];
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        Assert.True(session.IsDirty);
        var saved = new List<bool>();
        _refresher.OnRefresh = async (folder, assemblies, _) =>
        {
            var onDisk = (await ProjectSession.OpenAsync(session.FilePath!, Token)).Project;
            saved.Add(HookEdits.Find(onDisk, Spawned.Id)!.Value.Hook.Flagged);

            return [.. assemblies.Select(assembly => FakeOriginalsRefresher.Refreshed(folder, assembly))];
        };

        await editor.Review.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal([true], saved);
        Assert.False(session.IsDirty);
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task A_save_that_fails_keeps_a_preparation_from_replacing_anything()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file another program holds.");
        _stale = [EditorCorpus.Main];
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;

        // Every file of the project, so that whichever a save writes is held.
        var held = Directory.EnumerateFiles(Path.GetDirectoryName(session.FilePath!)!)
            .Select(static file => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            .ToList();
        try
        {
            await editor.Review.PrepareNewFilesCommand.ExecuteAsync(null);
        }
        finally
        {
            held.ForEach(static stream => stream.Dispose());
        }

        Assert.Empty(_refresher.Requests);
        Assert.StartsWith("The project was not saved, so no file was replaced. Could not save: ", editor.Review.Message, StringComparison.Ordinal);
        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);
        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);
    }

    [Fact]
    public async Task No_preparation_starts_while_the_editor_saves()
    {
        _stale = [EditorCorpus.Main];
        var (_, editor) = await CreateAsync();
        await editor.StartupCheck;
        var picking = new TaskCompletionSource();
        _picker.SaveGate = picking.Task;
        var save = editor.SaveAsCommand.ExecuteAsync(null);

        await editor.Review.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Empty(_refresher.Requests);
        Assert.Equal("A save is in progress.", editor.Error);
        picking.SetResult();
        await save;
    }

    [Fact]
    public async Task Typed_text_goes_in_before_a_check()
    {
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        _ = TypeDescription(editor, "typed");

        await editor.Review.CheckCommand.ExecuteAsync(null);

        Assert.Equal("typed", HurtOf(session.Project).Description);
        Assert.Equal("typed", _checks.Requests[^1].Request.Project.Manifests.SelectMany(static manifest => manifest.Hooks)
            .Single(static hook => hook.Hook.Id == Hurt.Id).Hook.Description);
    }

    [Fact]
    public async Task Typed_text_goes_in_before_a_decision_which_is_then_refused_for_that_hook()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        _ = TypeDescription(editor, "typed");

        await editor.Review.AcceptCommand.ExecuteAsync(null);

        Assert.Equal("typed", HurtOf(session.Project).Description);
        Assert.Equal(1, HurtOf(session.Project).InjectionIndex);
        Assert.Contains("The project changed since the last check", editor.Review.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opening_does_not_wait_for_a_network_game_folder(bool found)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");

        var session = await OpenSessionAsync(@"\\server\share\Managed");
        using var probe = new GatedProbe(found);

        using var editor = new EditorViewModel(probe, session, _dialogs, _picker, _windows, _assemblies, _runner, checks: _checks);

        Assert.False(editor.StartupCheck.IsCompleted);
        Assert.Empty(_checks.Requests);

        probe.Open();
        await editor.StartupCheck;

        Assert.Equal(found ? 1 : 0, _checks.Requests.Count);
        Assert.Equal(@"\\server\share\Managed\Oxide.Core.dll", Assert.Single(probe.Asked));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_patch_run_before_the_check_of_a_network_folder_has_started_checks_once(bool confirmed)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");

        var session = await OpenSessionAsync(@"\\server\share\Managed");
        using var probe = new GatedProbe(true);
        using var editor = new EditorViewModel(probe, session, _dialogs, _picker, _windows, _assemblies, _runner, checks: _checks);
        _dialogs.ConfirmAnswer = confirmed;
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.Zero);

        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        probe.Open();
        await editor.StartupCheck;

        Assert.Single(_checks.Requests);
        Assert.Equal(confirmed ? 1 : 0, _runner.Requests.Count);
    }

    [Fact]
    public async Task The_banner_does_not_count_a_flagged_hook_that_still_matches()
    {
        _findings[Hurt.Id] = ReviewStatus.Confirmed;
        _stillMatching.Add(Hurt.Id);
        var session = await OpenSessionAsync(change: project => HookEdits.SetFlag(project, Hurt.Id, true, "mine"));

        using var editor = Edit(session);
        await editor.StartupCheck;

        Assert.Equal(Hurt.Id, Assert.Single(editor.Review.Rows).Id);
        Assert.Null(editor.ReviewBanner);

        _findings[Spawned.Id] = ReviewStatus.MethodMissing;
        await editor.Review.CheckCommand.ExecuteAsync(null);

        Assert.Equal("1 hook no longer matches the new game files.", editor.ReviewBanner);
    }

    [Fact]
    public async Task The_banner_stops_counting_a_hook_that_was_accepted_deleted_or_fixed()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        _findings[EditorCorpus.PlayerInit.Id] = ReviewStatus.MethodMissing;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        Assert.Equal("3 hooks no longer match the new game files.", editor.ReviewBanner);
        List<string?> changed = [];
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        session.Apply("accept", project => HookEdits.ReplaceHook(project, Hurt.Id, HurtOf(project) with { MsilHash = _newHash }));

        Assert.Contains(nameof(editor.ReviewBanner), changed);
        Assert.Equal("2 hooks no longer match the new game files.", editor.ReviewBanner);

        session.Apply("delete", project => HookEdits.RemoveHook(project, Spawned.Id));
        Assert.Equal("1 hook no longer matches the new game files.", editor.ReviewBanner);

        session.Apply("fix", project => HookEdits.ReplaceHook(project, EditorCorpus.PlayerInit.Id,
            HookEdits.Find(project, EditorCorpus.PlayerInit.Id)!.Value.Hook with { TypeName = "BaseEntity" }));
        Assert.Null(editor.ReviewBanner);

        editor.UndoCommand.Execute(null);
        Assert.Equal("1 hook no longer matches the new game files.", editor.ReviewBanner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_banner_hides_when_the_game_folder_changed_since_the_check(bool stale)
    {
        _stale = stale ? [EditorCorpus.Main] : [];
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        var banner = editor.ReviewBanner;
        Assert.NotNull(banner);

        session.Apply("folder", project => project with { TargetDirectory = _temp.Combine("other") });
        Assert.Null(editor.ReviewBanner);

        editor.UndoCommand.Execute(null);
        Assert.Equal(banner, editor.ReviewBanner);
    }

    [Fact]
    public async Task Flags_of_a_check_that_ends_during_a_save_are_added_once_the_editor_is_free()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        var picking = new TaskCompletionSource();
        _picker.SaveGate = picking.Task;
        var save = editor.SaveAsCommand.ExecuteAsync(null);

        held.SetResult(Result(_checks.Requests[0].Request));
        await editor.StartupCheck;
        Assert.False(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);

        picking.SetResult();
        await save;

        Assert.True(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);
        Assert.Equal("Game update: why OnEntitySpawned", Assert.Single(editor.Review.Rows).FlagReason);
        Assert.Null(editor.Review.Message);
        Assert.Single(_checks.Requests);
    }

    [Fact]
    public async Task A_cancelled_close_does_not_leave_the_hooks_unflagged()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        session.Apply("rename", project => project with { Name = "Renamed" });
        var held = HoldChecks();
        using var editor = Edit(session);
        var question = new TaskCompletionSource<SaveChoice>();
        _dialogs.OpenSaveQuestion = question.Task;
        var close = editor.CloseCommand.ExecuteAsync(null);

        held.SetResult(Result(_checks.Requests[0].Request));
        await editor.StartupCheck;
        Assert.False(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);

        question.SetResult(SaveChoice.Cancel);
        await close;

        Assert.True(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);
        Assert.Empty(_windows.Closed);
    }

    [Fact]
    public async Task A_run_during_a_save_leaves_the_flags_to_be_added_once_the_editor_is_free()
    {
        _findings[Spawned.Id] = ReviewStatus.NotFound;
        var session = await OpenSessionAsync();
        var held = HoldChecks();
        using var editor = Edit(session);
        var picking = new TaskCompletionSource();
        _picker.SaveGate = picking.Task;
        var save = editor.SaveAsCommand.ExecuteAsync(null);
        held.SetResult(Result(_checks.Requests[0].Request));
        await editor.StartupCheck;
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.Zero);

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        picking.SetResult();
        await save;

        Assert.True(HookEdits.Find(session.Project, Spawned.Id)!.Value.Hook.Flagged);
    }

    [Fact]
    public async Task A_decision_while_the_editor_is_busy_says_so()
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        var picking = new TaskCompletionSource();
        _picker.SaveGate = picking.Task;
        var save = editor.SaveAsCommand.ExecuteAsync(null);

        await editor.Review.AcceptCommand.ExecuteAsync(null);

        Assert.Equal("A save is in progress.", editor.Error);
        Assert.Equal(1, HurtOf(session.Project).InjectionIndex);
        picking.SetResult();
        await save;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_decision_with_text_that_cannot_be_applied_is_refused_and_says_so(bool notANumber)
    {
        _findings[Hurt.Id] = ReviewStatus.Moved;
        var (session, editor) = await CreateAsync();
        await editor.StartupCheck;
        editor.OpenHookCommand.Execute(Hurt.Id);
        var hook = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        if (notANumber)
        {
            hook.InjectionIndexText = "abc";
        }
        else
        {
            hook.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
            hook.ArgumentString = "banana";
        }

        var before = HurtOf(session.Project);

        await editor.Review.AcceptCommand.ExecuteAsync(null);
        await editor.Review.AcceptConfidentCommand.ExecuteAsync(null);
        await editor.Review.KeepPositionCommand.ExecuteAsync(null);

        Assert.Equal(before, HurtOf(session.Project));
        Assert.Equal(notANumber ? "abc" : "banana", notANumber ? hook.InjectionIndexText : hook.ArgumentString);
        Assert.Equal(3, _dialogs.Errors.Count);
        Assert.All(_dialogs.Errors, static error => Assert.Equal(("Game update review", "Some fields hold a value that can't be applied yet. Fix or clear them first."), error));
    }

    [Fact]
    public async Task A_close_asked_during_a_preparation_goes_on_after_a_save_that_started_meanwhile()
    {
        var (editor, refresh, preparation) = await PrepareAsync();
        using var shell = editor;
        var close = editor.CloseCommand.ExecuteAsync(null);
        var picking = new TaskCompletionSource();
        _picker.SaveGate = picking.Task;
        var save = editor.SaveAsCommand.ExecuteAsync(null);

        refresh.SetResult([]);
        await preparation;

        Assert.False(close.IsCompleted);
        Assert.Empty(_windows.Closed);

        picking.SetResult();
        await save;
        await close.WaitAsync(TimeSpan.FromSeconds(10), Token);

        Assert.Single(_windows.Closed);
    }

    private sealed class GatedProbe(bool answer) : IFileSystemProbe, IDisposable
    {
        private readonly ManualResetEventSlim _open = new();

        public List<string> Asked { get; } = [];

        public void Open() => _open.Set();

        public bool FileExists(string path)
        {
            Asked.Add(path);

            // Bounded, so that a caller that asks on its own thread fails the test instead of hanging it.
            _ = _open.Wait(TimeSpan.FromSeconds(10));

            return answer;
        }

        public bool DirectoryExists(string path) => throw new InvalidOperationException("Not asked for.");

        public void Dispose() => _open.Dispose();
    }

    private sealed class ListLogger : ILogger<EditorViewModel>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception));
    }
}
