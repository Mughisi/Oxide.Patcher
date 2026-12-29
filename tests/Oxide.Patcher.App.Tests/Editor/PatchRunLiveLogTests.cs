using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The patch log while a run goes: the header at the start, a line for each outcome the engine reports, shown in batches, and what is kept of them when the run ends.
/// The runs go to a fake runner that the test holds open; the pause between two batches ends when the test fires the clock's timers.
/// </summary>
public sealed class PatchRunLiveLogTests : IDisposable
{
    private const string _started = "Started: 2026-12-21T10:30:05+00:00";

    private static readonly string[] _patchHeader = ["Oxide Patcher patch log", "Project: Corpus", _started, "Mode: Patch", "ILVerify: on"];

    // A run that ended without a report cannot say whether ILVerify ran.
    private static readonly string[] _stoppedHeader = [.. _patchHeader[..^1], "ILVerify: requested"];

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 21, 10, 30, 5, TimeSpan.Zero));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static HookResult Applied(HookDefinition hook) => new(hook.Id, hook.Name, HookOutcome.Applied, null, hook.AssemblyName);

    private static HookResult Failed(HookDefinition hook, string reason) => new(hook.Id, hook.Name, HookOutcome.Failed, reason, hook.AssemblyName);

    private static HookResult Skipped(HookDefinition hook, string reason) => new(hook.Id, hook.Name, HookOutcome.Skipped, reason, hook.AssemblyName);

    private static string[] Lines(string log) => log.Split('\n');

    private async Task<PatchRunViewModel> CreateAsync()
    {
        var folder = _temp.Combine("game");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Oxide.Core.dll"), [0]);
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = folder, OxideCorePath = null }, ct: Token);

        return new PatchRunViewModel(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler), null, _clipboard, _clock);
    }

    /// <summary>
    /// A run of the fake runner that the test ends: what it reports to, and its result.
    /// </summary>
    private sealed class HeldRun
    {
        public IProgress<PatchProgress> Progress { get; set; } = null!;

        public TaskCompletionSource<PatchRunResult> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private HeldRun Hold()
    {
        var held = new HeldRun();
        _runner.OnRun = (_, progress, _) =>
        {
            held.Progress = progress!;

            return held.End.Task;
        };

        return held;
    }

    // The engine reports from its own thread; the pause is waited for on the thread the handler runs on. Without a context here the pause ends inside FireTimers.
    private static void Unsynchronized(Action action)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private static void Report(HeldRun run, params HookResult[] hooks) => Unsynchronized(() =>
    {
        foreach (var hook in hooks)
        {
            run.Progress.Report(new PatchProgress(PatchEngine.HooksStage, 1, 3) { Hook = hook });
        }
    });

    private void Tick() => Unsynchronized(_clock.FireTimers);

    private static PatchRunResult InPlace(params HookResult[] hooks) => new(new PatchReport([.. hooks], []), TimeSpan.FromSeconds(2), PatchWriteMode.InPlace);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_header_is_in_the_log_as_soon_as_the_run_starts(bool verify)
    {
        using var vm = await CreateAsync();
        var held = Hold();

        var run = verify ? vm.VerifyCommand.ExecuteAsync(null) : vm.RunCommand.ExecuteAsync(null);

        string[] expected = verify ? ["Verify (nothing is written)", "Project: Corpus", _started, "ILVerify: on"] : _patchHeader;
        Assert.Equal(expected, Lines(vm.Log));
        Assert.Equal(Enumerable.Repeat(PatchLogKind.Information, expected.Length), vm.LogKinds);
        Assert.False(vm.CopyLogCommand.CanExecute(null));

        held.End.SetResult(InPlace());
        await run;
        Assert.True(vm.CopyLogCommand.CanExecute(null));
    }

    [Fact]
    public async Task Each_outcome_has_its_line_while_the_run_goes_worded_and_coloured_as_in_the_finished_log()
    {
        using var vm = await CreateAsync();
        var held = Hold();
        var run = vm.RunCommand.ExecuteAsync(null);
        HookResult[] hooks = [Applied(EditorCorpus.PlayerInit), Failed(EditorCorpus.PlayerHurt, "No instruction 9.\nTry 3."), Skipped(EditorCorpus.ServerInit, "it is flagged")];

        Report(held, hooks);
        Tick();

        var live = Lines(vm.Log);
        var kinds = vm.LogKinds.ToArray();
        Assert.Equal(PatchRunState.Running, vm.State);
        Assert.Equal(
            [.. _patchHeader, "[applied] OnPlayerInit (Assembly-CSharp.dll)", "[failed] OnPlayerHurt: No instruction 9. Try 3.", "[skipped] InitOxide: it is flagged"],
            live);
        Assert.Equal([PatchLogKind.Applied, PatchLogKind.Failed, PatchLogKind.Skipped], kinds[_patchHeader.Length..]);

        // The finished log has the same lines, coloured the same, and goes on with the totals.
        var done = InPlace(hooks);
        held.End.SetResult(done with { Report = done.Report with { Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true) } });
        await run;
        var finished = Lines(vm.Log);
        Assert.Equal(live, finished[..live.Length]);
        Assert.Equal(kinds, vm.LogKinds.Take(live.Length));
        Assert.Equal("Elapsed: 2.0 s", finished[^1]);
    }

    [Fact]
    public async Task The_finished_log_is_that_of_the_result_whatever_was_reported_and_in_which_order()
    {
        using var vm = await CreateAsync();
        var result = InPlace(Applied(EditorCorpus.PlayerInit), Failed(EditorCorpus.PlayerHurt, "no"));
        _runner.Result = result;
        await vm.RunCommand.ExecuteAsync(null);
        var silent = vm.Log;
        var held = Hold();
        var run = vm.RunCommand.ExecuteAsync(null);

        Report(held, result.Report.Hooks[1], result.Report.Hooks[0]);
        Tick();
        held.End.SetResult(result);
        await run;

        Assert.Equal(silent, vm.Log);
        Tick();
        Assert.Equal(silent, vm.Log);
    }

    [Fact]
    public async Task Lines_that_arrive_close_together_are_shown_together()
    {
        using var vm = await CreateAsync();
        var held = Hold();
        var run = vm.RunCommand.ExecuteAsync(null);
        var changes = 0;
        vm.PropertyChanged += (_, e) => changes += e.PropertyName == nameof(PatchRunViewModel.Log) ? 1 : 0;

        Report(held, Applied(EditorCorpus.PlayerInit), Applied(EditorCorpus.PlayerHurt), Applied(EditorCorpus.ServerInit));

        // The progress is that of the last report at once; the text follows when the pause ends.
        Assert.Equal(1, vm.ProgressDone);
        Assert.Equal(0, changes);
        Assert.Equal(_patchHeader, Lines(vm.Log));
        Tick();
        Assert.Equal(1, changes);
        Assert.Equal(_patchHeader.Length + 3, Lines(vm.Log).Length);

        // The next line starts a pause of its own.
        Report(held, Applied(EditorCorpus.EntitySpawned));
        Assert.Equal(1, changes);
        Tick();
        Assert.Equal(2, changes);
        Assert.Equal(_patchHeader.Length + 4, Lines(vm.Log).Length);

        held.End.SetResult(InPlace());
        await run;
    }

    [Fact]
    public async Task A_rolled_back_hook_gets_a_new_line_and_applied_is_not_the_last_word_about_it()
    {
        using var vm = await CreateAsync();
        var held = Hold();
        var run = vm.VerifyCommand.ExecuteAsync(null);

        Report(held, Applied(EditorCorpus.PlayerHurt));
        Tick();
        Report(held, Failed(EditorCorpus.PlayerHurt, "This hook makes BasePlayer::Hurt invalid."));
        Tick();

        Assert.Equal(
            ["[applied] OnPlayerHurt (Assembly-CSharp.dll)", "[failed] OnPlayerHurt: This hook makes BasePlayer::Hurt invalid."],
            Lines(vm.Log)[^2..]);
        Assert.Equal(PatchLogKind.Failed, vm.LogKinds[^1]);

        held.End.SetResult(InPlace());
        await run;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_run_keeps_the_lines_it_had_and_says_that_it_was_cancelled(bool shownBeforeTheCancel)
    {
        using var vm = await CreateAsync();
        var held = Hold();
        var run = vm.RunCommand.ExecuteAsync(null);
        Report(held, Applied(EditorCorpus.PlayerInit));
        if (shownBeforeTheCancel)
        {
            Tick();
        }

        vm.CancelCommand.Execute(null);
        Tick();

        // What the engine still reports is what it did: a rollback reported after the cancel is not left out.
        Report(held, Failed(EditorCorpus.PlayerInit, "rolled back"));
        held.End.SetResult(InPlace());
        await run;
        Tick();

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(
            [.. _stoppedHeader, "[applied] OnPlayerInit (Assembly-CSharp.dll)", "[failed] OnPlayerInit: rolled back", "Cancelled"],
            Lines(vm.Log));
        Assert.Equal([PatchLogKind.Applied, PatchLogKind.Failed, PatchLogKind.Warning], vm.LogKinds.TakeLast(3));
    }

    [Fact]
    public async Task A_failed_run_keeps_the_lines_it_had_and_says_why_it_failed()
    {
        using var vm = await CreateAsync();
        var held = Hold();
        var run = vm.RunCommand.ExecuteAsync(null);
        Report(held, Applied(EditorCorpus.PlayerInit));

        held.End.SetException(new InvalidOperationException("The engine broke."));
        await run;
        Tick();

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Equal([.. _stoppedHeader, "[applied] OnPlayerInit (Assembly-CSharp.dll)", "Failed: The engine broke."], Lines(vm.Log));
        Assert.Equal(PatchLogKind.Failed, vm.LogKinds[^1]);
        Assert.Equal(Lines(vm.Log).Length, vm.LogKinds.Count);
    }

    [Fact]
    public async Task A_newer_run_has_a_log_of_its_own_and_the_older_one_adds_nothing_to_it()
    {
        using var vm = await CreateAsync();
        var first = Hold();
        var older = vm.VerifyCommand.ExecuteAsync(null);
        Report(first, Applied(EditorCorpus.PlayerInit));
        var second = Hold();
        var newer = vm.VerifyCommand.ExecuteAsync(null);

        Report(first, Applied(EditorCorpus.PlayerHurt));
        Tick();
        Report(second, Applied(EditorCorpus.ServerInit));
        Tick();

        Assert.Equal(
            ["Verify (nothing is written)", "Project: Corpus", _started, "ILVerify: on", "[applied] InitOxide (Assembly-CSharp.dll)"],
            Lines(vm.Log));
        first.End.SetResult(InPlace());
        await older;
        second.End.SetResult(InPlace());
        await newer;
    }

    [Fact]
    public async Task A_run_again_after_the_question_about_a_newer_game_build_starts_the_lines_again()
    {
        using var vm = await CreateAsync();
        var refused = new PatchRunResult(
            new PatchReport([Applied(EditorCorpus.PlayerInit)], []) { WriteRefused = true, StaleOriginals = [new StaleOriginal(EditorCorpus.Main, "Assembly-CSharp_Original.dll", "hash")] },
            TimeSpan.FromSeconds(1), PatchWriteMode.InPlace);
        var again = new TaskCompletionSource<PatchRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var secondStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.OnRun = (_, progress, _) =>
        {
            if (runs++ == 0)
            {
                progress!.Report(new PatchProgress(PatchEngine.HooksStage, 1, 1) { Hook = refused.Report.Hooks[0] });

                return Task.FromResult(refused);
            }

            secondStart.SetResult();

            return again.Task;
        };

        var run = vm.RunCommand.ExecuteAsync(null);
        await secondStart.Task;

        Assert.Equal(_patchHeader, Lines(vm.Log));
        again.SetException(new InvalidOperationException("The engine broke."));
        await run;
        Assert.Equal([.. _stoppedHeader, "Failed: The engine broke."], Lines(vm.Log));
    }

    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
