using System.Collections.Immutable;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services.Exceptions;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Review;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.App.ViewModels;

public sealed class UpdateReviewViewModelTests : IDisposable
{
    private const string _newHash = "new=";

    private readonly TempDirectory _temp = new();
    private readonly FakeUpdateCheckService _checks = new();
    private readonly FakeOriginalsRefresher _refresher = new();
    private readonly FakeReviewCodeService _code = new();
    private readonly FakeMethodPreviewService _previews = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakeGameCodeService _gameCode = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly List<string> _edits = [];
    private readonly List<HookId> _opened = [];

    // What the fake check finds for a hook that was not decided yet, by hook; every other hook is unchanged.
    private readonly Dictionary<HookId, (ReviewStatus Status, int[] Proposals)> _findings = [];
    private ImmutableArray<string> _stale = [];
    private ImmutableArray<Diagnostic> _diagnostics = [];
    private ImmutableArray<FlaggedItem> _others = [];
    private ImmutableArray<MethodCandidate> _candidates = [];

    // The indexes the fake check says the hooks do not fit.
    private ImmutableArray<IndexMisfit> _misfits = [];

    // The hooks the fake check gives a fingerprint.
    private ImmutableArray<HookDefinition> _stamped = [Spawned];

    // How sure the fake check is of its first proposal; each further one is half as sure as the one before.
    private double _confidence = 0.95;
    private ProjectSession _session = null!;

    // As the editor does while it saves.
    private bool _refuseEdits;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SimpleHook Hurt => EditorCorpus.PlayerHurt;

    private static ModifyHook PlayerInit => EditorCorpus.PlayerInit;

    // On the method of Hurt, applied after it, counting its index in the body Hurt leaves.
    private static SimpleHook Killed => EditorCorpus.PlayerKilled;

    private static SimpleHook Spawned => EditorCorpus.EntitySpawned;

    private string GameFolder => _temp.Combine("game");

    public void Dispose() => _temp.Dispose();

    private async Task<UpdateReviewViewModel> CreateAsync(Project? project = null)
    {
        Directory.CreateDirectory(GameFolder);
        _session = await EditorCorpus.OpenAsync(_temp, (project ?? EditorCorpus.Project()) with { TargetDirectory = GameFolder }, ct: Token);
        _checks.OnCheck ??= (request, _) => Task.FromResult(Check(request));

        return new UpdateReviewViewModel(_session, _checks, _refresher, _code, _previews, _assemblies, _gameCode, _dialogs, Apply, _opened.Add,
            static handler => new SynchronousProgress(handler));
    }

    private bool Apply(string description, Func<Project, Project> edit)
    {
        var next = edit(_session.Project);
        if (_refuseEdits || ReferenceEquals(next, _session.Project) || next.Equals(_session.Project))
        {
            return false;
        }

        _edits.Add(description);
        _session.Apply(description, _ => next);

        return true;
    }

    private UpdateCheckResult Check(UpdateCheckRequest request)
    {
        var reviews = new List<HookReview>();
        foreach (var hook in request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook))
        {
            var finding = _findings.TryGetValue(hook.Id, out var found) && (hook.MsilHash != _newHash || hook.Flagged)
                ? found
                : (Status: ReviewStatus.Unchanged, Proposals: Array.Empty<int>());
            reviews.Add(new HookReview(hook.Id, hook.Name, hook.AssemblyName, finding.Status, $"why {hook.Name}", HookEdits.PlaceOf(hook)?.Index,
                [.. finding.Proposals.Select((index, i) => new AnchorProposal(index, _confidence / (1 << i), "match"))],
                finding.Status == ReviewStatus.MethodMissing ? _candidates : [],
                finding.Status is ReviewStatus.NotReviewed or ReviewStatus.MethodMissing ? null : _newHash,
                finding.Proposals.Length > 0 ? "new context" : null)
            {
                Misfits = finding.Status == ReviewStatus.Unchanged ? [] : _misfits,
            });
        }

        return new UpdateCheckResult(new ReviewReport([.. reviews], _stale, _diagnostics), _others, [.. _stamped.Select(static hook => (hook.Id, "stamp"))]);
    }

    private void Find(HookDefinition hook, ReviewStatus status, params int[] proposals) => _findings[hook.Id] = (status, proposals);

    private HookDefinition Current(HookDefinition hook) => HookEdits.Find(_session.Project, hook.Id)!.Value.Hook;

    private static UpdateReviewRowViewModel Row(UpdateReviewViewModel vm, HookDefinition hook) => vm.Rows.Single(row => row.Id == hook.Id);

    private void Edit(Func<Project, Project> edit) => _session.Apply("user edit", edit);

    private static Project Describe(Project project, HookId id) =>
        HookEdits.ReplaceHook(project, id, HookEdits.Find(project, id)!.Value.Hook with { Description = "edited" });

    [Fact]
    public async Task A_check_lists_the_hooks_to_decide_and_flags_them_as_one_edit()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Find(Spawned, ReviewStatus.NotFound);
        Find(PlayerInit, ReviewStatus.NotApplicable);
        Assert.Equal(ReviewState.NotChecked, vm.State);

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.Equal([Hurt.Id, Spawned.Id], vm.Rows.Select(static row => row.Id));
        Assert.Equal(["Flag hooks changed by the game update"], _edits);
        Assert.Equal("Game update: why OnPlayerHurt", Current(Hurt).FlagReason);
        Assert.True(Current(Spawned).Flagged);
        Assert.False(Current(PlayerInit).Flagged);
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.Equal(9, vm.SelectedRow!.SelectedProposal!.Index);
        Assert.Equal("BasePlayer::Hurt(Single, String)", vm.SelectedRow.Method);
        Assert.Equal("2 of 2 still to review", vm.Summary);
        Assert.Equal(GameFolder, _checks.Requests[0].Request.GameFolder);
        Assert.Null(_checks.Requests[0].Request.OxideCorePath);
    }

    [Fact]
    public async Task A_check_records_the_context_fingerprints()
    {
        using var vm = await CreateAsync();

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal("stamp", HookEdits.Find(_session.Contexts.Apply(_session.Project), Spawned.Id)!.Value.Hook.ContextFingerprint);
        Assert.False(_session.IsDirty);
        Assert.Empty(_edits);
    }

    [Theory]
    [InlineData("flagged by the game update", false)]
    [InlineData("behind an undecided hook", false)]
    [InlineData("flagged by the user", true)]
    public async Task A_fingerprint_of_a_body_the_hook_may_not_be_applied_to_is_not_kept(string state, bool kept)
    {
        var project = state switch
        {
            "flagged by the game update" => HookEdits.SetFlag(EditorCorpus.Project(), Killed.Id, true, "Game update: a hook was moved ahead of it"),
            "flagged by the user" => HookEdits.SetFlag(EditorCorpus.Project(), Killed.Id, true, "mine"),
            _ => EditorCorpus.Project(),
        };
        using var vm = await CreateAsync(project);
        if (state == "behind an undecided hook")
        {
            Find(Hurt, ReviewStatus.Moved, 9);
        }

        _stamped = [Killed];

        await vm.CheckCommand.ExecuteAsync(null);

        var context = HookEdits.Find(_session.Contexts.Apply(_session.Project), Killed.Id)!.Value.Hook.ContextFingerprint;
        Assert.Equal(kept ? "stamp" : null, context);
    }

    [Fact]
    public async Task A_check_is_given_the_contexts_that_are_only_held()
    {
        using var vm = await CreateAsync();
        await vm.CheckCommand.ExecuteAsync(null);

        await vm.CheckCommand.ExecuteAsync(null);

        var given = _checks.Requests[1].Request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(each => each.Hook.Id == Spawned.Id);
        Assert.Equal("stamp", given.Hook.ContextFingerprint);
        Assert.False(_session.IsDirty);
        Assert.Null(Current(Spawned).ContextFingerprint);
    }

    [Fact]
    public async Task A_hook_that_needs_nothing_but_is_flagged_is_listed()
    {
        using var vm = await CreateAsync(HookEdits.SetFlag(EditorCorpus.Project(), PlayerInit.Id, true, "mine"));
        Find(PlayerInit, ReviewStatus.NotApplicable);

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(PlayerInit.Id, Assert.Single(vm.Rows).Id);
        Assert.Equal("mine", vm.Rows[0].FlagReason);
    }

    [Fact]
    public async Task A_clean_check_says_all_hooks_match()
    {
        using var vm = await CreateAsync();

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.Empty(vm.Rows);
        Assert.Null(vm.SelectedRow);
        Assert.Equal("All hooks match the game files", vm.Summary);
        Assert.Null(vm.Message);
        Assert.Empty(vm.Errors);
    }

    [Fact]
    public async Task Hooks_that_could_not_be_checked_are_never_reported_as_matching()
    {
        using var vm = await CreateAsync();
        Find(Spawned, ReviewStatus.NotReviewed);
        _diagnostics = [new Diagnostic("OXP1", Severity.Error, "'Rust.Global.dll' was not checked."), new Diagnostic("OXP2", Severity.Warning, "Only a warning.")];

        await vm.CheckCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.Rows);
        Assert.Equal("why OnEntitySpawned", row.Reason);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.False(vm.KeepPositionCommand.CanExecute(null));
        Assert.Equal("1 of 1 still to review, 1 hook could not be checked", vm.Summary);
        Assert.Equal(["'Rust.Global.dll' was not checked."], vm.Errors);

        _findings.Clear();
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Empty(vm.Rows);
        Assert.Equal("No hook needs review, but not everything could be checked", vm.Summary);
    }

    [Fact]
    public async Task Items_other_than_hooks_that_no_longer_match_are_listed_and_said()
    {
        using var vm = await CreateAsync();
        _others = [new FlaggedItem(FlaggedItemKinds.Field, "BasePlayer::Mine", EditorCorpus.Main, FlagKind.BodyChanged, "gone")];

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(_others, vm.OtherItems);
        Assert.Equal("All hooks match the game files, but 1 modifier or field does not", vm.Summary);
    }

    [Fact]
    public async Task No_game_folder_fails_without_a_check()
    {
        using var vm = await CreateAsync();
        Edit(project => project with { TargetDirectory = " " });

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.Failed, vm.State);
        Assert.Equal("Set the game folder in Project settings.", vm.Message);
        Assert.Empty(_checks.Requests);
    }

    [Fact]
    public async Task A_check_that_fails_says_why_and_lists_nothing()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        await vm.CheckCommand.ExecuteAsync(null);
        _checks.OnCheck = static (_, _) => throw new InvalidDataException("The file\r\nis damaged.");

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.Failed, vm.State);
        Assert.Equal("The file is damaged.", vm.Message);
        Assert.Empty(vm.Rows);
        Assert.Equal(0, vm.ConfidentCount);
        Assert.Equal(string.Empty, vm.Summary);
    }

    [Fact]
    public async Task The_stage_of_the_check_is_shown_until_it_ends()
    {
        using var vm = await CreateAsync();
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, _) => held.Task;
        var check = vm.CheckCommand.ExecuteAsync(null);

        _checks.Progress!.Report(new PatchProgress("Reviewing hooks", 2, 5));
        Assert.Equal("Reviewing hooks (2 of 5)", vm.Message);
        held.SetResult(Check(_checks.Requests[0].Request));
        await check;
        _checks.Progress.Report(new PatchProgress("Late", 1, 1));

        Assert.Null(vm.Message);
    }

    [Fact]
    public async Task The_result_stays_shown_and_cannot_be_decided_while_it_is_checked_again()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        await vm.CheckCommand.ExecuteAsync(null);
        await vm.CodeLoad;
        var code = vm.Code;
        Assert.NotNull(code);
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, _) => held.Task;
        List<string?> changed = [];
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var check = vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal((ReviewState.Checking, ReviewState.Ready), (vm.State, vm.ShownState));
        Assert.Contains(nameof(vm.ShownState), changed);
        Assert.Single(vm.Rows);
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.Same(code, vm.Code);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.False(vm.KeepPositionCommand.CanExecute(null));
        Assert.False(vm.RetargetCommand.CanExecute(null));
        Assert.False(vm.AcceptConfidentCommand.CanExecute(null));

        held.SetResult(Check(_checks.Requests[1].Request));
        await check;

        Assert.Equal((ReviewState.Ready, ReviewState.Ready), (vm.State, vm.ShownState));
        Assert.True(vm.AcceptCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_row_picked_while_the_check_runs_shows_its_code()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Find(Spawned, ReviewStatus.NotFound);
        _code.OnLoad = static (key, _, _) => ValueTask.FromResult(new ReviewCode([new DiffLine(DiffKind.Same, key.TypeName, 1)], null, null));
        await vm.CheckCommand.ExecuteAsync(null);
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, _) => held.Task;
        var check = vm.CheckCommand.ExecuteAsync(null);

        vm.SelectedRow = vm.Rows[1];
        await vm.CodeLoad;

        Assert.Equal(Spawned.TypeName, Assert.Single(vm.CodeLines).Text);
        held.SetResult(Check(_checks.Requests[1].Request));
        await check;
    }

    [Theory]
    [InlineData(false, ReviewState.Checking)]
    [InlineData(true, ReviewState.NeedsNewFiles)]
    public async Task A_check_shows_what_the_last_result_showed(bool stale, ReviewState shown)
    {
        using var vm = await CreateAsync();
        if (stale)
        {
            _stale = [EditorCorpus.Main];
            await vm.CheckCommand.ExecuteAsync(null);
        }

        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, _) => held.Task;

        var check = vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal((ReviewState.Checking, shown), (vm.State, vm.ShownState));
        held.SetResult(Check(_checks.Requests[^1].Request));
        await check;
    }

    [Fact]
    public async Task A_newer_check_cancels_the_older_one()
    {
        using var vm = await CreateAsync();
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, ct) => held.Task.WaitAsync(ct);
        var first = vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(ReviewState.Checking, vm.State);
        _checks.OnCheck = (request, _) => Task.FromResult(Check(request));

        await vm.CheckCommand.ExecuteAsync(null);
        await first;

        Assert.True(_checks.Requests[0].Token.IsCancellationRequested);
        Assert.Equal(ReviewState.Ready, vm.State);
    }

    [Fact]
    public async Task Cancel_stops_the_check_and_keeps_what_was_there()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Assert.False(vm.CancelCommand.CanExecute(null));
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await vm.CheckCommand.ExecuteAsync(null);
        _checks.OnCheck = (_, ct) => held.Task.WaitAsync(ct);
        var check = vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.AcceptCommand.CanExecute(null));

        vm.CancelCommand.Execute(null);
        await check;

        Assert.True(_checks.Requests[1].Token.IsCancellationRequested);
        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.Equal("The check was cancelled.", vm.Message);
        Assert.Single(vm.Rows);
        Assert.True(vm.AcceptCommand.CanExecute(null));
    }

    [Fact]
    public async Task Disposing_cancels_the_check()
    {
        var vm = await CreateAsync();
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, ct) => held.Task.WaitAsync(ct);
        var check = vm.CheckCommand.ExecuteAsync(null);

        vm.Dispose();
        vm.Dispose();
        await check;

        Assert.True(_checks.Requests[0].Token.IsCancellationRequested);
        Assert.Empty(vm.Rows);
    }

    [Fact]
    public async Task A_result_for_a_project_that_changed_is_dropped_and_the_check_rerun_once()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _checks.OnCheck = (request, _) =>
        {
            if (_checks.Requests.Count == 1)
            {
                Edit(project => Describe(project, PlayerInit.Id));
            }

            return Task.FromResult(Check(request));
        };

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.True(Current(Hurt).Flagged);
    }

    [Fact]
    public async Task A_project_that_keeps_changing_takes_no_result()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _checks.OnCheck = (request, _) =>
        {
            var result = Check(request);
            Edit(project => HookEdits.ReplaceHook(project, PlayerInit.Id, Current(PlayerInit) with { Description = $"edit {_checks.Requests.Count}" }));

            return Task.FromResult(result);
        };

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal(ReviewState.NotChecked, vm.State);
        Assert.Empty(vm.Rows);
        Assert.False(Current(Hurt).Flagged);
        Assert.Contains("changed", vm.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_takes_the_top_proposal_and_checks_again()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9, 12);
        Find(Spawned, ReviewStatus.Ambiguous, 3, 5);
        await vm.CheckCommand.ExecuteAsync(null);

        await vm.AcceptCommand.ExecuteAsync(null);

        var hook = (SimpleHook)Current(Hurt);
        Assert.Equal((9, _newHash, false, "new context"), (hook.InjectionIndex, hook.MsilHash, hook.Flagged, hook.ContextFingerprint));
        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal(Spawned.Id, Assert.Single(vm.Rows).Id);
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.Equal("1 of 2 still to review", vm.Summary);
    }

    [Fact]
    public async Task Accept_takes_the_selected_proposal()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Ambiguous, 9, 12);
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectedRow!.SelectedProposal = vm.SelectedRow.Proposals[1];

        await vm.AcceptCommand.ExecuteAsync(null);

        Assert.Equal(12, ((SimpleHook)Current(Hurt)).InjectionIndex);
    }

    [Fact]
    public async Task Keep_position_accepts_the_stored_index()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.NotFound);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.AcceptCommand.CanExecute(null));

        await vm.KeepPositionCommand.ExecuteAsync(null);

        var hook = (SimpleHook)Current(Hurt);
        Assert.Equal((Hurt.InjectionIndex, _newHash, false), (hook.InjectionIndex, hook.MsilHash, hook.Flagged));
        Assert.Empty(vm.Rows);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_position_the_hook_does_not_fit_is_not_accepted_and_says_why(bool keep)
    {
        using var vm = await CreateAsync();
        var stored = Hurt.InjectionIndex;
        _misfits = [new IndexMisfit(stored, "The injection index is outside the body."), new IndexMisfit(9, "The injection index is outside the body.")];
        Find(Hurt, ReviewStatus.LowConfidence, 9);
        await vm.CheckCommand.ExecuteAsync(null);
        _edits.Clear();
        var index = keep ? stored : 9;

        await (keep ? vm.KeepPositionCommand : vm.AcceptCommand).ExecuteAsync(null);

        Assert.Empty(_edits);
        Assert.Equal($"OnPlayerHurt cannot be applied at index {index}, so nothing was changed. The injection index is outside the body.", vm.Message);
        Assert.Single(_checks.Requests);
        Assert.True(Current(Hurt).Flagged);
    }

    [Fact]
    public async Task A_hook_that_does_not_fit_its_top_proposal_is_not_counted_as_confident()
    {
        using var vm = await CreateAsync();
        _misfits = [new IndexMisfit(9, "The injection index is outside the body.")];
        Find(Hurt, ReviewStatus.Moved, 9);

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(0, vm.ConfidentCount);
    }

    [Fact]
    public async Task Retarget_needs_a_chosen_candidate()
    {
        using var vm = await CreateAsync();
        _candidates = [new MethodCandidate("BaseEntity", new MethodSignature(MethodExposure.Private, "System.Void", "TakeDamage", ["System.Single"]), 0.8, "alike")];
        Find(Hurt, ReviewStatus.MethodMissing);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.RetargetCommand.CanExecute(null));
        Assert.Equal("BaseEntity::TakeDamage(Single)", vm.SelectedRow!.Candidates[0].Method);

        vm.SelectedRow.SelectedCandidate = vm.SelectedRow.Candidates[0];
        Assert.True(vm.RetargetCommand.CanExecute(null));
        await vm.RetargetCommand.ExecuteAsync(null);

        Assert.Equal("BaseEntity", Current(Hurt).TypeName);
        Assert.Equal("TakeDamage", Current(Hurt).Signature.Name);
        Assert.Equal(2, _checks.Requests.Count);
    }

    [Fact]
    public async Task A_hook_behind_an_undecided_one_cannot_be_accepted_and_says_why()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Find(Killed, ReviewStatus.Moved, 5);
        await vm.CheckCommand.ExecuteAsync(null);

        vm.SelectedRow = Row(vm, Killed);

        Assert.Equal("Decide the earlier hook on this method first", vm.SelectedRow.BlockedReason);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.False(vm.KeepPositionCommand.CanExecute(null));
        Assert.Equal(1, vm.ConfidentCount);
        Assert.Null(Row(vm, Hurt).BlockedReason);
    }

    [Fact]
    public async Task A_hook_of_a_read_only_layer_cannot_be_decided()
    {
        var project = EditorCorpus.Project();
        using var vm = await CreateAsync(project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { ReadOnly = true }) });
        _candidates = [new MethodCandidate("BaseEntity", EditorCorpus.Hurt, 0.8)];
        Find(Killed, ReviewStatus.Moved, 5);

        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectedRow!.SelectedCandidate = vm.SelectedRow.Candidates.FirstOrDefault();

        Assert.Equal("This hook is in a read-only layer file", vm.SelectedRow.BlockedReason);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.False(vm.RetargetCommand.CanExecute(null));
        Assert.Equal(0, vm.ConfidentCount);
    }

    [Theory]
    [InlineData("the hook")]
    [InlineData("another hook of the method")]
    [InlineData("a removed hook of the method")]
    [InlineData("the game folder")]
    public async Task A_decision_for_a_hook_edited_since_the_check_changes_nothing(string edited)
    {
        using var vm = await CreateAsync();
        Find(Killed, ReviewStatus.Moved, 5);
        await vm.CheckCommand.ExecuteAsync(null);
        Edit(edited switch
        {
            "the hook" => project => Describe(project, Killed.Id),
            "another hook of the method" => project => Describe(project, Hurt.Id),
            "a removed hook of the method" => EditorCorpus.Remove(Hurt.Id),
            _ => project => project with { TargetDirectory = _temp.Path },
        });

        await vm.AcceptCommand.ExecuteAsync(null);

        Assert.Equal(1, ((SimpleHook)Current(Killed)).InjectionIndex);
        Assert.Equal(2, _checks.Requests.Count);
        Assert.Equal("The project changed since the last check, so nothing was done. It was checked again.", vm.Message);
        Assert.DoesNotContain(_edits, static edit => edit.StartsWith("Accept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_save_that_adds_a_context_does_not_refuse_a_decision()
    {
        using var vm = await CreateAsync(HookEdits.SetFlag(EditorCorpus.Project(), Spawned.Id, true, "mine"));
        Find(Spawned, ReviewStatus.Confirmed, 1);
        await vm.CheckCommand.ExecuteAsync(null);
        await _session.SaveAsync(Token);
        Assert.Equal("stamp", Current(Spawned).ContextFingerprint);

        await vm.AcceptCommand.ExecuteAsync(null);

        Assert.False(Current(Spawned).Flagged);
    }

    [Fact]
    public async Task Accept_confident_leaves_out_the_hooks_the_user_flagged()
    {
        using var vm = await CreateAsync(HookEdits.SetFlag(EditorCorpus.Project(), Spawned.Id, true, "mine"));
        Find(Hurt, ReviewStatus.Moved, 9);
        Find(PlayerInit, ReviewStatus.LowConfidence, 4);
        Find(Spawned, ReviewStatus.Confirmed, 1);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(1, vm.ConfidentCount);

        await vm.AcceptConfidentCommand.ExecuteAsync(null);

        Assert.Equal(9, ((SimpleHook)Current(Hurt)).InjectionIndex);
        Assert.Equal("mine", Current(Spawned).FlagReason);
        Assert.True(Current(PlayerInit).Flagged);
        Assert.Equal(0, vm.ConfidentCount);
        Assert.False(vm.AcceptConfidentCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_hook_flagged_after_the_check_leaves_the_confident_count()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        await vm.CheckCommand.ExecuteAsync(null);

        Edit(project => HookEdits.SetFlag(project, Hurt.Id, true, "mine"));

        Assert.Equal(0, vm.ConfidentCount);
        Assert.False(vm.AcceptConfidentCommand.CanExecute(null));
    }

    [Fact]
    public async Task Accept_confident_is_refused_when_a_hook_was_edited_since_the_check()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Find(Spawned, ReviewStatus.Moved, 3);
        await vm.CheckCommand.ExecuteAsync(null);
        Edit(project => Describe(project, Spawned.Id));

        await vm.AcceptConfidentCommand.ExecuteAsync(null);

        Assert.Equal(1, ((SimpleHook)Current(Hurt)).InjectionIndex);
        Assert.Equal(2, _checks.Requests.Count);
    }

    [Fact]
    public async Task Skip_selects_the_next_row_and_open_opens_the_selected_hook()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        Assert.False(vm.OpenHookCommand.CanExecute(null));
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(vm.SkipCommand.CanExecute(null));
        Find(Spawned, ReviewStatus.NotFound);
        await vm.CheckCommand.ExecuteAsync(null);

        vm.SkipCommand.Execute(null);
        vm.OpenHookCommand.Execute(null);
        var second = vm.SelectedRow!.Id;
        vm.SkipCommand.Execute(null);

        Assert.Equal(Spawned.Id, second);
        Assert.Equal([Spawned.Id], _opened);
        Assert.Equal(Hurt.Id, vm.SelectedRow.Id);
    }

    [Fact]
    public async Task The_code_of_the_selected_hook_is_loaded_with_its_proposal()
    {
        // An index of the untouched method needs no translation.
        using var vm = await CreateAsync(HookEdits.UpdateSimple(EditorCorpus.Project(), Hurt.Id, static hook => hook with { IndexBase = IndexBase.Original }));
        Find(Hurt, ReviewStatus.Ambiguous, 9, 12);
        _code.OnLoad = static (_, index, _) => ValueTask.FromResult(new ReviewCode([], index, null));

        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(9, vm.Code!.ProposedLine);
        vm.SelectedRow!.SelectedProposal = vm.SelectedRow.Proposals[1];

        Assert.Equal(12, vm.Code!.ProposedLine);
        var request = _code.Requests[^1];
        Assert.Equal((GameFolder, null, "Hurt", 12), (request.GameFolder, request.OldOriginalPath, request.Key.Signature.Name, request.ProposedIndex));
        Assert.Empty(_previews.Weaves);
    }

    [Fact]
    public async Task A_proposal_of_a_hook_behind_an_earlier_hook_marks_the_right_line()
    {
        using var vm = await CreateAsync();
        Find(Killed, ReviewStatus.Moved, 1);
        _previews.OnWeave = static (_, _, _, _, _) => ValueTask.FromResult(Woven(0, null, 7));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(7, Assert.Single(_code.Requests).ProposedIndex);
        Assert.Equal(Killed.Id, Assert.Single(_previews.Weaves).Before);
    }

    [Theory]
    [InlineData("no preview")]
    [InlineData("outside")]
    [InlineData("undecided")]
    public async Task Without_a_translation_no_line_is_marked(string why)
    {
        using var vm = await CreateAsync();
        Find(Killed, ReviewStatus.Moved, why == "outside" ? 40 : 1);
        if (why == "undecided")
        {
            Find(Hurt, ReviewStatus.NotFound);
        }

        if (why != "no preview")
        {
            _previews.OnWeave = static (_, _, _, _, _) => ValueTask.FromResult(Woven(0, 1, 2));
        }

        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectedRow = Row(vm, Killed);

        Assert.Null(_code.Requests[^1].ProposedIndex);
        Assert.False(string.IsNullOrWhiteSpace(vm.Code!.Note));
    }

    [Fact]
    public async Task An_incomplete_preview_marks_no_line()
    {
        using var vm = await CreateAsync();
        Find(Killed, ReviewStatus.Moved, 0);
        _previews.OnWeave = static (_, _, _, _, _) =>
        {
            var woven = Woven(0, 1);

            return ValueTask.FromResult(woven with { Preview = woven.Preview! with { IsIncomplete = true } });
        };

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Null(Assert.Single(_code.Requests).ProposedIndex);
        Assert.Contains("could not be applied", vm.Code!.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Code_that_cannot_be_read_says_why_and_the_hook_can_still_be_decided()
    {
        using var vm = await CreateAsync();
        Find(Spawned, ReviewStatus.NotFound);
        _code.OnLoad = static (_, _, _) => throw new InvalidDataException("Damaged.");

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal("Damaged.", vm.Code!.Note);
        Assert.True(vm.KeepPositionCommand.CanExecute(null));
    }

    private static PreviewedMethod Woven(params int?[] originalIndexes) =>
        new(new MethodPreview(
            [.. originalIndexes.Select(static (original, i) => new PreviewRow(new ListedInstruction(i, i, "nop", string.Empty, false, null), original, null))],
            originalIndexes.Count(static index => index is not null), [], null, true, null), null, null);

    [Fact]
    public async Task Stale_originals_ask_for_the_new_files_first()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _stale = [EditorCorpus.Main];

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.Contains(EditorCorpus.Main, vm.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("match", vm.Summary, StringComparison.Ordinal);
        Assert.False(vm.AcceptCommand.CanExecute(null));
        Assert.Equal(0, vm.ConfidentCount);
        Assert.Empty(_code.Requests);
        Assert.True(vm.PrepareNewFilesCommand.CanExecute(null));
    }

    [Fact]
    public async Task Declining_the_confirmation_changes_no_file()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main, EditorCorpus.Other];
        await vm.CheckCommand.ExecuteAsync(null);
        _dialogs.ConfirmAnswer = false;

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        var confirmation = Assert.Single(_dialogs.Confirmations);
        Assert.Equal(("Save and prepare", "Cancel"), (confirmation.Accept, confirmation.Cancel));
        var question = confirmation.Message;
        Assert.Contains("The project is saved first, with any unsaved changes", question, StringComparison.Ordinal);
        Assert.Contains(EditorCorpus.Main, question, StringComparison.Ordinal);
        Assert.Contains(EditorCorpus.Other, question, StringComparison.Ordinal);
        Assert.Contains(".bak", question, StringComparison.Ordinal);
        Assert.Empty(_refresher.Requests);
        Assert.Empty(_edits);
        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.Single(_checks.Requests);
    }

    [Fact]
    public async Task Preparing_keeps_the_contexts_then_refreshes_and_checks_again()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        string? contextAtRefresh = null;
        _refresher.OnRefresh = (folder, assemblies, _) =>
        {
            contextAtRefresh = Current(Spawned).ContextFingerprint;
            _stale = [];

            return Task.FromResult(assemblies.Select(assembly => FakeOriginalsRefresher.Refreshed(folder, assembly)).ToImmutableArray());
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal("stamp", contextAtRefresh);
        Assert.Contains("Keep the hook contexts of the old build", _edits);
        var request = Assert.Single(_refresher.Requests);
        Assert.Equal((GameFolder, EditorCorpus.Main), (request.GameFolder, Assert.Single(request.Assemblies)));
        Assert.Equal([GameFolder], _assemblies.Invalidations);
        Assert.Equal([GameFolder], _gameCode.Invalidations);
        Assert.Equal(3, _checks.Requests.Count);
        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.Equal(FakeOriginalsRefresher.Refreshed(GameFolder, EditorCorpus.Main).BackupPath, _code.Requests[^1].OldOriginalPath);
    }

    [Fact]
    public async Task A_project_with_unsaved_changes_is_saved_before_any_file_is_replaced()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        var steps = new List<string>();
        vm.SaveBeforePreparation = async () =>
        {
            steps.Add($"save with the context {Current(Spawned).ContextFingerprint}");
            await _session.SaveAsync(Token);

            return new SaveOutcome(true);
        };
        _refresher.OnRefresh = (folder, assemblies, _) =>
        {
            steps.Add("refresh");

            return Task.FromResult(assemblies.Select(assembly => FakeOriginalsRefresher.Refreshed(folder, assembly)).ToImmutableArray());
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal(["save with the context stamp", "refresh"], steps);
    }

    [Theory]
    [InlineData("Could not save: the disk is full.", "The project was not saved, so no file was replaced. Could not save: the disk is full.")]
    [InlineData(null, "Saving the project was cancelled, so no file was replaced.")]
    public async Task Nothing_is_replaced_when_the_project_is_not_saved(string? error, string message)
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SaveBeforePreparation = () => Task.FromResult(new SaveOutcome(false, error));

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Empty(_refresher.Requests);
        Assert.Equal(message, vm.Message);
        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.False(vm.IsPreparing);
    }

    [Fact]
    public async Task A_file_no_longer_stale_after_the_confirmation_is_not_refreshed()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main, EditorCorpus.Other];
        await vm.CheckCommand.ExecuteAsync(null);
        _dialogs.OnConfirm = _ =>
        {
            _stale = [EditorCorpus.Other];

            return Task.FromResult(true);
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal([EditorCorpus.Other], Assert.Single(_refresher.Requests).Assemblies);
    }

    [Fact]
    public async Task Nothing_is_refreshed_when_no_file_is_stale_any_more()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        _dialogs.OnConfirm = _ =>
        {
            _stale = [];

            return Task.FromResult(true);
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Empty(_refresher.Requests);
        Assert.Equal(ReviewState.Ready, vm.State);
        Assert.Contains("nothing was changed", vm.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_refresh_reports_the_error_and_stays_in_NeedsNewFiles()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        var failures = 0;
        _refresher.OnRefresh = (_, _, _) => throw new OriginalsRefreshException($"Failure {++failures}.", EditorCorpus.Main, [], new IOException());

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.Equal(["Failure 1."], vm.Errors);
        Assert.Equal("Failure 1.", Assert.Single(_dialogs.Errors).Message);
        Assert.Equal([GameFolder], _assemblies.Invalidations);

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(["Failure 1.", "Failure 2."], vm.Errors);
    }

    [Fact]
    public async Task A_partly_failed_refresh_keeps_the_backups_of_what_was_refreshed()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _stale = [EditorCorpus.Main, EditorCorpus.Other];
        await vm.CheckCommand.ExecuteAsync(null);
        _refresher.OnRefresh = (folder, _, _) =>
        {
            _stale = [EditorCorpus.Other];

            throw new OriginalsRefreshException("Locked.", EditorCorpus.Other, [FakeOriginalsRefresher.Refreshed(folder, EditorCorpus.Main)], new IOException());
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.Equal([GameFolder], _assemblies.Invalidations);
        Assert.Equal([GameFolder], _gameCode.Invalidations);
        _stale = [];
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(FakeOriginalsRefresher.Refreshed(GameFolder, EditorCorpus.Main).BackupPath, _code.Requests[^1].OldOriginalPath);
    }

    [Fact]
    public async Task Cancelling_the_preparation_changes_no_file()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        _refresher.OnRefresh = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);

            return [];
        };

        var preparing = vm.PrepareNewFilesCommand.ExecuteAsync(null);
        Assert.True(vm.IsPreparing);
        Assert.False(vm.CheckCommand.CanExecute(null));
        Assert.True(vm.CancelCommand.CanExecute(null));
        vm.CancelCommand.Execute(null);
        await preparing;

        Assert.False(vm.IsPreparing);
        Assert.Equal(ReviewState.NeedsNewFiles, vm.State);
        Assert.Equal("Preparing the new game files was cancelled; nothing was changed.", vm.Message);
        Assert.Empty(vm.Errors);
    }

    [Theory]
    [InlineData("superseded")]
    [InlineData("disposed")]
    [InlineData("cancelled")]
    public async Task A_failure_of_a_check_that_is_over_goes_nowhere(string how)
    {
        using var vm = await CreateAsync();
        var held = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _checks.OnCheck = (_, _) => held.Task;
        var check = vm.CheckCommand.ExecuteAsync(null);
        switch (how)
        {
            case "superseded":
                _checks.OnCheck = (request, _) => Task.FromResult(Check(request));
                await vm.CheckCommand.ExecuteAsync(null);
                break;
            case "disposed":
                vm.Dispose();
                break;
            default:
                vm.CancelCommand.Execute(null);
                break;
        }

        var state = vm.State;
        var message = vm.Message;
        held.SetException(new InvalidDataException("Too late."));
        await check;

        Assert.Equal((state, message), (vm.State, vm.Message));
    }

    [Fact]
    public async Task A_refresh_that_fails_after_disposing_is_still_shown()
    {
        var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        var held = new TaskCompletionSource<ImmutableArray<RefreshedOriginal>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _refresher.OnRefresh = (_, _, _) => held.Task;
        var preparing = vm.PrepareNewFilesCommand.ExecuteAsync(null);

        vm.Dispose();
        held.SetException(new OriginalsRefreshException("The old copy is kept as 'x.bak'.", EditorCorpus.Main, [], new IOException()));
        await preparing;

        Assert.Equal("The old copy is kept as 'x.bak'.", Assert.Single(_dialogs.Errors).Message);
        Assert.Equal([GameFolder], _assemblies.Invalidations);
    }

    [Fact]
    public async Task The_game_folder_is_read_again_before_a_failure_is_shown()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        _refresher.OnRefresh = (_, _, _) => throw new OriginalsRefreshException("Locked.", EditorCorpus.Main, [], new IOException());
        var invalidated = (Assemblies: 0, Code: 0);
        _dialogs.OnError = _ => invalidated = (_assemblies.Invalidations.Count, _gameCode.Invalidations.Count);

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal((1, 1), invalidated);
    }

    // The check does not list an assembly it cannot read as stale: it reports an error for it.
    private void BecomesUnreadableOnConfirm(params string[] stillStale) =>
        _dialogs.OnConfirm = _ =>
        {
            _stale = [.. stillStale];
            _diagnostics = [new Diagnostic("OXP1", Severity.Error, "'Assembly-CSharp.dll' was not checked: it is in use.", Assembly: EditorCorpus.Main)];

            return Task.FromResult(true);
        };

    [Fact]
    public async Task A_confirmed_file_that_cannot_be_read_is_said()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main];
        await vm.CheckCommand.ExecuteAsync(null);
        BecomesUnreadableOnConfirm();

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Empty(_refresher.Requests);
        Assert.Equal("Not prepared because the game file could not be read: Assembly-CSharp.dll. Nothing was changed.", vm.Message);
        Assert.Single(vm.Errors);
    }

    [Fact]
    public async Task A_confirmed_file_that_cannot_be_read_is_said_when_others_are_prepared()
    {
        using var vm = await CreateAsync();
        _stale = [EditorCorpus.Main, EditorCorpus.Other];
        await vm.CheckCommand.ExecuteAsync(null);
        BecomesUnreadableOnConfirm(EditorCorpus.Other);
        _refresher.OnRefresh = (folder, assemblies, _) =>
        {
            _stale = [];

            return Task.FromResult(assemblies.Select(assembly => FakeOriginalsRefresher.Refreshed(folder, assembly)).ToImmutableArray());
        };

        await vm.PrepareNewFilesCommand.ExecuteAsync(null);

        Assert.Equal([EditorCorpus.Other], Assert.Single(_refresher.Requests).Assemblies);
        Assert.Equal("Not prepared because the game file could not be read: Assembly-CSharp.dll.", vm.Message);
    }

    [Fact]
    public async Task A_proposal_is_not_translated_once_the_hooks_of_the_method_changed()
    {
        using var vm = await CreateAsync();
        Find(Killed, ReviewStatus.Ambiguous, 0, 1);
        _previews.OnWeave = static (_, _, _, _, _) => ValueTask.FromResult(Woven(0, 1, 2));
        await vm.CheckCommand.ExecuteAsync(null);
        Edit(project => Describe(project, Hurt.Id));

        vm.SelectedRow!.SelectedProposal = vm.SelectedRow.Proposals[1];

        Assert.Null(_code.Requests[^1].ProposedIndex);
        Assert.Contains("changed since the check", vm.Code!.Note, StringComparison.Ordinal);
        Assert.Single(_previews.Weaves);
    }

    [Fact]
    public async Task Hooks_that_could_not_be_flagged_are_said()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);
        _refuseEdits = true;

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.False(Current(Hurt).Flagged);
        Assert.Equal("The hooks that no longer match could not be flagged. Check again once the project can be edited.", vm.Message);
    }

    [Theory]
    [InlineData(ReviewStatus.Confirmed, 0.95, "Confirmed", "95%", StatusTone.Success, StatusTone.Success)]
    [InlineData(ReviewStatus.Moved, 0.9, "Moved", "90%", StatusTone.Success, StatusTone.Success)]
    [InlineData(ReviewStatus.LowConfidence, 0.899, "Low confidence", "89%", StatusTone.Warning, StatusTone.Warning)]
    [InlineData(ReviewStatus.Ambiguous, 0.4, "Ambiguous", "40%", StatusTone.Warning, StatusTone.Danger)]
    [InlineData(ReviewStatus.BaseUnresolved, 0.29, "Base undecided", "29%", StatusTone.Warning, StatusTone.Danger)]
    [InlineData(ReviewStatus.CannotApply, 0.95, "Does not apply", "95%", StatusTone.Success, StatusTone.Success)]
    public async Task A_row_says_in_a_word_what_was_found_and_how_sure(ReviewStatus status, double confidence, string label, string percent, StatusTone tone, StatusTone meter)
    {
        using var vm = await CreateAsync();
        _confidence = confidence;
        Find(Hurt, status, 9);

        await vm.CheckCommand.ExecuteAsync(null);

        var row = vm.SelectedRow!;
        Assert.Equal((label, confidence, percent, tone), (row.StatusLabel, row.Confidence, row.ConfidenceText, row.Tone));
        Assert.Equal((confidence, percent, meter), (row.SelectedConfidence, row.SelectedConfidenceText, row.MeterTone));
    }

    [Theory]
    [InlineData(ReviewStatus.NotFound, "Not found")]
    [InlineData(ReviewStatus.NoFingerprint, "No context")]
    [InlineData(ReviewStatus.NotReviewed, "Not checked")]
    [InlineData(ReviewStatus.MethodMissing, "Method gone")]
    public async Task A_row_without_a_proposal_or_a_candidate_has_no_confidence(ReviewStatus status, string label)
    {
        using var vm = await CreateAsync();
        Find(Spawned, status);

        await vm.CheckCommand.ExecuteAsync(null);

        var row = vm.SelectedRow!;
        Assert.Equal((label, 0d, "0%", StatusTone.Danger, StatusTone.Danger), (row.StatusLabel, row.Confidence, row.ConfidenceText, row.Tone, row.MeterTone));
    }

    [Fact]
    public async Task A_flagged_hook_that_matches_is_labelled_as_flagged()
    {
        using var vm = await CreateAsync(HookEdits.SetFlag(EditorCorpus.Project(), PlayerInit.Id, true, "mine"));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal("Flagged", vm.SelectedRow!.StatusLabel);
        Assert.Equal("Flagged for review: mine", vm.SelectedRow.FlagNote);
    }

    [Fact]
    public async Task The_flag_of_the_game_update_is_not_said_beside_its_reason()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Moved, 9);

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Null(vm.SelectedRow!.FlagNote);
    }

    [Fact]
    public async Task The_shown_confidence_follows_the_chosen_proposal()
    {
        using var vm = await CreateAsync();
        Find(Hurt, ReviewStatus.Ambiguous, 9, 12);
        await vm.CheckCommand.ExecuteAsync(null);
        var row = vm.SelectedRow!;
        List<string?> changed = [];
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.SelectedProposal = row.Proposals[1];

        Assert.Equal(("47%", StatusTone.Warning, "95%"), (row.SelectedConfidenceText, row.MeterTone, row.ConfidenceText));
        Assert.Equal("47%", row.Proposals[1].ConfidenceText);
        Assert.Contains(nameof(row.SelectedConfidence), changed);
        Assert.Contains(nameof(row.SelectedConfidenceText), changed);
        Assert.Contains(nameof(row.MeterTone), changed);
    }

    [Fact]
    public async Task The_shown_confidence_follows_the_chosen_candidate()
    {
        using var vm = await CreateAsync();
        _candidates = [new MethodCandidate("BaseEntity", EditorCorpus.Hurt, 0.95), new MethodCandidate("BasePlayer", EditorCorpus.Init, 0.3)];
        Find(Spawned, ReviewStatus.MethodMissing);
        await vm.CheckCommand.ExecuteAsync(null);
        var row = vm.SelectedRow!;
        Assert.Equal(("95%", "95%", StatusTone.Success), (row.ConfidenceText, row.SelectedConfidenceText, row.MeterTone));
        List<string?> changed = [];
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.SelectedCandidate = row.Candidates[1];

        Assert.Equal(("30%", StatusTone.Danger), (row.SelectedConfidenceText, row.MeterTone));
        Assert.Equal("30%", row.Candidates[1].ConfidenceText);
        Assert.Contains(nameof(row.SelectedConfidenceText), changed);
    }

    [Fact]
    public async Task The_compared_code_is_given_as_lines_of_the_code_view()
    {
        using var vm = await CreateAsync();
        Find(Spawned, ReviewStatus.NotFound);
        _code.OnLoad = static (_, _, _) => ValueTask.FromResult(new ReviewCode(
            [new DiffLine(DiffKind.Same, "a", 1), new DiffLine(DiffKind.Removed, "b", null), new DiffLine(DiffKind.Added, "c", 2), new DiffLine(DiffKind.Same, "d", 3)],
            3, null));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(
            [(CodeLineKind.Game, "a", 1, 1), (CodeLineKind.Removed, "b", null, null), (CodeLineKind.Added, "c", 2, null), (CodeLineKind.Game, "d", 3, 3)],
            vm.CodeLines.Select(static line => (line.Kind, line.Text, line.SourceLine, line.Number)));
        Assert.Equal(3, vm.CodeFocusLine);
    }

    [Theory]
    [InlineData("an added line", 2)]
    [InlineData("a removed line", 2)]
    [InlineData("nothing changed", null)]
    [InlineData("no new code", null)]
    public async Task Without_a_proposed_line_the_first_change_is_the_line_to_show(string what, int? line)
    {
        using var vm = await CreateAsync();
        Find(Spawned, ReviewStatus.NotFound);
        ImmutableArray<DiffLine> lines = what switch
        {
            "an added line" => [new(DiffKind.Same, "a", 1), new(DiffKind.Added, "b", 2)],
            "a removed line" => [new(DiffKind.Same, "a", 1), new(DiffKind.Removed, "b", null), new(DiffKind.Same, "c", 2)],
            "no new code" => [new(DiffKind.Removed, "a", null)],
            _ => [new(DiffKind.Same, "a", 1)],
        };
        _code.OnLoad = (_, _, _) => ValueTask.FromResult(new ReviewCode(lines, null, null));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(line, vm.CodeFocusLine);
    }

    [Fact]
    public async Task The_lines_go_with_the_code()
    {
        using var vm = await CreateAsync();
        Find(Spawned, ReviewStatus.NotFound);
        _code.OnLoad = static (_, _, _) => ValueTask.FromResult(new ReviewCode([new DiffLine(DiffKind.Same, "a", 1)], null, null));
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Single(vm.CodeLines);

        vm.SelectedRow = null;

        Assert.Empty(vm.CodeLines);
        Assert.Null(vm.CodeFocusLine);
    }

    [Theory]
    [InlineData("all match", true)]
    [InlineData("a hook to decide", false)]
    [InlineData("an error", false)]
    [InlineData("a modifier", false)]
    public async Task A_result_is_clean_when_nothing_is_left_to_look_at(string what, bool clean)
    {
        using var vm = await CreateAsync();
        Assert.False(vm.IsClean);
        switch (what)
        {
            case "a hook to decide":
                Find(Hurt, ReviewStatus.NotFound);
                break;
            case "an error":
                _diagnostics = [new Diagnostic("OXP0001", Severity.Error, "Damaged.")];
                break;
            case "a modifier":
                _others = [new FlaggedItem(FlaggedItemKinds.Modifier, "BasePlayer::health", EditorCorpus.Main, FlagKind.MethodRemoved, "Gone.")];
                break;
            default:
                break;
        }

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(clean, vm.IsClean);
    }

    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
