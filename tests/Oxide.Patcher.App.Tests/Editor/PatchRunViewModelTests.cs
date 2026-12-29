using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class PatchRunViewModelTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeGameAssemblyService _assemblies = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// A game folder under the temp folder; <paramref name="withOxideCore"/> puts the default <c>Oxide.Core.dll</c> in it.
    /// </summary>
    private string GameFolder(bool withOxideCore = true, string name = "game")
    {
        var folder = _temp.Combine(name);
        Directory.CreateDirectory(folder);
        if (withOxideCore)
        {
            File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);
        }

        return folder;
    }

    /// <summary>
    /// A project whose game folder holds the default Oxide.Core.dll (unless told otherwise), so the run is enabled.
    /// </summary>
    private Project Runnable(string? folder = null, string? core = null) => EditorCorpus.Project() with { TargetDirectory = folder ?? GameFolder(), OxideCorePath = core };

    private async Task<ProjectSession> OpenAsync(Project? project = null) => await EditorCorpus.OpenAsync(_temp, project ?? Runnable(), ct: Token);

    /// <summary>
    /// A view-model whose progress is delivered at once on the reporting thread, so a test is deterministic.
    /// </summary>
    private PatchRunViewModel Create(ProjectSession session) => new(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler));

    private static PatchRunResult Result(int elapsedSeconds = 3, params HookResult[] hooks) =>
        new(new PatchReport([.. hooks], []), TimeSpan.FromSeconds(elapsedSeconds));

    private static HookResult Applied(HookDefinition hook) => new(hook.Id, hook.Name, HookOutcome.Applied, null, hook.AssemblyName);

    private static HookResult Failed(HookDefinition hook, string reason) => new(hook.Id, hook.Name, HookOutcome.Failed, reason, hook.AssemblyName);

    private static HookResult Skipped(HookDefinition hook, string? reason = null) => new(hook.Id, hook.Name, HookOutcome.Skipped, reason, hook.AssemblyName);

    private static PatchRunResult Mixed() =>
        new(
            new PatchReport(
                [Applied(EditorCorpus.PlayerInit), Failed(EditorCorpus.PlayerHurt, "ILVerify found 1 error"), Skipped(EditorCorpus.EntitySpawned)],
                [
                    new Diagnostic("OXP2201", Severity.Error, "Method rejected.", EditorCorpus.PlayerHurt.Id, EditorCorpus.Main),
                    new Diagnostic("OXP0001", Severity.Warning, "Something is off."),
                    new Diagnostic("OXP0002", Severity.Info, "FYI.", new HookId("0123456789abcdef")),
                ]),
            TimeSpan.FromSeconds(71.5));

    /// <summary>
    /// A runner that waits for <paramref name="gate"/> (honouring cancellation) and then returns <paramref name="result"/>.
    /// </summary>
    private static Func<PatchRunRequest, IProgress<PatchProgress>?, CancellationToken, Task<PatchRunResult>> Waiting(TaskCompletionSource gate, PatchRunResult result) =>
        async (_, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);

            return result;
        };

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ------------------------------------------------------------------------------------------------------------------------ results

    [Fact]
    public async Task Run_publishes_failed_hooks_and_diagnostics()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        Assert.Equal(PatchRunState.None, vm.State);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.False(vm.IsRunning);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(TimeSpan.FromSeconds(71.5), vm.Elapsed);
        Assert.Equal(2, vm.Problems);
        Assert.Equal(1, vm.Warnings);

        // Skipped and Failed both, in report order, with the outcome visible.
        Assert.Collection(
            vm.FailedHooks,
            hurt =>
            {
                Assert.Equal("OnPlayerHurt", hurt.HookName);
                Assert.Equal("BasePlayer::Hurt(Single, String)", hurt.TypeMethod);
                Assert.Equal("ILVerify found 1 error", hurt.Reason);
                Assert.Equal(EditorCorpus.PlayerHurt.Id, hurt.HookId);
                Assert.Equal(HookOutcome.Failed, hurt.Outcome);
                Assert.Equal(EditorCorpus.Main, hurt.AssemblyName);
            },
            spawned =>
            {
                Assert.Equal("OnEntitySpawned", spawned.HookName);
                Assert.Equal("BaseNetworkable::Spawn(List`1<String>, BasePlayer/Inner&)", spawned.TypeMethod);
                Assert.Equal("Skipped", spawned.Reason);
                Assert.Equal(HookOutcome.Skipped, spawned.Outcome);
            });

        Assert.Collection(
            vm.Diagnostics,
            error =>
            {
                Assert.Equal("OXP2201", error.Code);
                Assert.Equal(Severity.Error, error.Severity);
                Assert.Equal("Method rejected.", error.Message);
                Assert.Equal("OnPlayerHurt", error.HookName);
                Assert.Equal(EditorCorpus.PlayerHurt.Id, error.Hook);
            },
            warning =>
            {
                Assert.Equal(Severity.Warning, warning.Severity);
                Assert.Null(warning.HookName);
                Assert.Null(warning.Hook);
            },
            info =>
            {
                // A hook the report does not list has no name to show.
                Assert.Equal(new HookId("0123456789abcdef"), info.Hook);
                Assert.Null(info.HookName);
            });
    }

    [Fact]
    public async Task The_run_uses_the_resolved_project_and_game_folder_of_the_moment_it_started()
    {
        var folder = GameFolder();
        var session = await OpenAsync(Runnable(folder));
        using var vm = Create(session);
        var resolved = session.Resolved;
        _runner.Result = Mixed();

        await vm.RunCommand.ExecuteAsync(null);

        // The resolved project goes to the runner unchanged, and Oxide.Core is the one the engine finds in the game folder: no override.
        var request = Assert.Single(_runner.Requests);
        Assert.Same(resolved, request.Project);
        Assert.Equal(folder, request.GameFolder);
        Assert.Null(request.OxideCorePath);
        Assert.Null(request.Project.Project.OxideCorePath);
    }

    [Fact]
    public async Task A_relative_Oxide_Core_path_is_read_from_the_game_folder_and_passed_on_as_the_project_has_it()
    {
        var folder = GameFolder(withOxideCore: false);
        var relative = Path.Combine("lib", _coreName);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, relative), [0]);
        var session = await OpenAsync(Runnable(folder, relative));
        using var vm = Create(session);
        _runner.Result = Mixed();

        Assert.Null(vm.DisabledReason);
        await vm.RunCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        Assert.Null(request.OxideCorePath);
        Assert.Equal(relative, request.Project.Project.OxideCorePath);
    }

    [Fact]
    public async Task Starting_a_run_clears_the_previous_results()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);
        Assert.NotEmpty(vm.FailedHooks);

        var gate = NewGate();
        _runner.OnRun = Waiting(gate, Result());
        var run = vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Running, vm.State);
        Assert.True(vm.IsRunning);
        Assert.Empty(vm.FailedHooks);
        Assert.Empty(vm.Diagnostics);
        Assert.Equal(0, vm.Problems);
        Assert.Null(vm.Elapsed);

        gate.SetResult();
        await run;
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    // ------------------------------------------------------------------------------------------------------------------------ progress

    [Fact]
    public async Task Progress_is_reported()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var gate = NewGate();
        _runner.OnRun = async (_, progress, ct) =>
        {
            progress!.Report(new PatchProgress("Applying hooks", 3, 10));
            await gate.Task.WaitAsync(ct);

            return Result();
        };

        var run = vm.RunCommand.ExecuteAsync(null);

        Assert.True(vm.IsRunning);
        Assert.Equal("Applying hooks", vm.Stage);
        Assert.Equal(3, vm.ProgressDone);
        Assert.Equal(10, vm.ProgressTotal);

        gate.SetResult();
        await run;
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Progress_is_marshalled_to_the_synchronization_context_of_the_caller()
    {
        var session = await OpenAsync();
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            using var vm = new PatchRunViewModel(session, _runner, _dialogs, _assemblies);
            using var reported = new ManualResetEventSlim();
            var gate = NewGate();
            _runner.OnRun = async (_, progress, ct) =>
            {
                // From another thread, like the engine: the view-model must not take it on that thread.
                await Task.Run(
                    () =>
                    {
                        progress!.Report(new PatchProgress("Verifying", 4, 9));
                        reported.Set();
                    },
                    ct).ConfigureAwait(false);
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);

                return Result();
            };

            var run = vm.RunCommand.ExecuteAsync(null);
            Assert.True(reported.Wait(TimeSpan.FromSeconds(30), Token));
            Assert.NotEqual("Verifying", vm.Stage);

            context.RunPending();
            Assert.Equal("Verifying", vm.Stage);
            Assert.Equal(4, vm.ProgressDone);
            Assert.Equal(9, vm.ProgressTotal);

            gate.SetResult();
            Assert.True(SpinWait.SpinUntil(() => { context.RunPending(); return run.IsCompleted; }, TimeSpan.FromSeconds(30)));
            Assert.Equal(PatchRunState.Completed, vm.State);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Progress_of_a_cancelled_or_superseded_run_is_ignored()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        IProgress<PatchProgress>? first = null;
        var gate1 = NewGate();
        _runner.OnRun = async (_, progress, _) =>
        {
            first = progress;
            await gate1.Task;

            return Result();
        };
        var run1 = vm.VerifyCommand.ExecuteAsync(null);

        var gate2 = NewGate();
        _runner.OnRun = async (_, progress, ct) =>
        {
            progress!.Report(new PatchProgress("Second", 1, 2));
            await gate2.Task.WaitAsync(ct);

            return Result();
        };
        var run2 = vm.VerifyCommand.ExecuteAsync(null);

        first!.Report(new PatchProgress("First, late", 9, 9));

        Assert.Equal("Second", vm.Stage);
        Assert.Equal(1, vm.ProgressDone);

        gate1.SetResult();
        gate2.SetResult();
        await run1;
        await run2;
    }

    // ------------------------------------------------------------------------------------------------------------------------ cancel

    [Fact]
    public async Task Cancel_stops_and_publishes_nothing()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var gate = NewGate();
        CancellationToken seen = default;
        _runner.OnRun = async (_, _, ct) =>
        {
            seen = ct;
            await gate.Task.WaitAsync(ct);

            return Mixed();
        };
        Assert.False(vm.CancelCommand.CanExecute(null));

        var run = vm.RunCommand.ExecuteAsync(null);
        Assert.True(vm.CancelCommand.CanExecute(null));
        vm.CancelCommand.Execute(null);

        Assert.True(seen.IsCancellationRequested);
        await run;

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.False(vm.IsRunning);
        Assert.Empty(vm.FailedHooks);
        Assert.Empty(vm.Diagnostics);
        Assert.Equal(0, vm.Problems);
        Assert.Null(vm.Elapsed);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.CancelCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_cancelled_run_whose_runner_returns_a_result_anyway_publishes_nothing()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var gate = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await gate.Task;

            return Mixed();
        };

        var run = vm.RunCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        gate.SetResult();
        await run;

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Empty(vm.FailedHooks);
        Assert.Empty(vm.Diagnostics);
    }

    [Fact]
    public async Task A_second_run_cancels_the_first_and_only_the_second_publishes()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var tokens = new List<CancellationToken>();
        var gates = new List<TaskCompletionSource>();
        PatchRunResult[] results = [Result(1, Failed(EditorCorpus.PlayerHurt, "first")), Result(2, Failed(EditorCorpus.PlayerKilled, "second"))];
        _runner.OnRun = async (_, _, ct) =>
        {
            var index = tokens.Count;
            tokens.Add(ct);
            var gate = NewGate();
            gates.Add(gate);
            await gate.Task; // Ignores the token on purpose: a late result of a cancelled run must not get through either.

            return results[index];
        };

        // Dry runs: an in-place run that is superseded may already be writing, and the next one waits for it (PatchRunWriteTests).
        var run1 = vm.VerifyCommand.ExecuteAsync(null);
        var run2 = vm.VerifyCommand.ExecuteAsync(null);

        Assert.True(tokens[0].IsCancellationRequested);
        Assert.False(tokens[1].IsCancellationRequested);
        Assert.Equal(PatchRunState.Running, vm.State);

        // The second finishes first and publishes; the first finishes late and changes nothing.
        gates[1].SetResult();
        await run2;
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal("OnPlayerKilled", Assert.Single(vm.FailedHooks).HookName);
        Assert.Equal(TimeSpan.FromSeconds(2), vm.Elapsed);

        gates[0].SetResult();
        await run1;
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal("OnPlayerKilled", Assert.Single(vm.FailedHooks).HookName);
        Assert.Equal(TimeSpan.FromSeconds(2), vm.Elapsed);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task A_superseded_run_ends_without_touching_the_state()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var gate1 = NewGate();
        _runner.OnRun = async (_, _, ct) =>
        {
            await gate1.Task.WaitAsync(ct);

            return Result();
        };
        var run1 = vm.RunCommand.ExecuteAsync(null);

        var gate2 = NewGate();
        _runner.OnRun = Waiting(gate2, Result(5, Failed(EditorCorpus.PlayerHurt, "x")));
        var run2 = vm.RunCommand.ExecuteAsync(null);
        await run1; // Cancelled by the second run: it ends without touching the state.
        Assert.Equal(PatchRunState.Running, vm.State);
        Assert.True(vm.IsRunning);

        gate2.SetResult();
        await run2;
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Single(vm.FailedHooks);
    }

    // ------------------------------------------------------------------------------------------------------------------------ stale

    [Fact]
    public async Task An_edit_after_a_run_marks_it_stale()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, vm.State);

        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));

        // The results stay, marked out of date.
        Assert.Equal(PatchRunState.Stale, vm.State);
        Assert.Equal(2, vm.FailedHooks.Count);
        Assert.Equal(3, vm.Diagnostics.Count);
        Assert.Equal(2, vm.Problems);

        // Back to the project that was run, the results are current again.
        session.Undo();
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task Saving_does_not_mark_a_run_stale()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);

        await session.SaveAsync(Token);

        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task Saving_recorded_contexts_does_not_mark_a_run_stale()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);
        session.Contexts.Record(session.Project, [(EditorCorpus.PlayerHurt.Id, "c1")]);

        await session.SaveAsync(Token);

        Assert.Equal(PatchRunState.Completed, vm.State);

        // An edit still marks it, and undoing it still brings it back.
        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));
        Assert.Equal(PatchRunState.Stale, vm.State);
        session.Undo();
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task A_context_recorded_again_after_a_save_does_not_mark_a_run_stale()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);
        session.Contexts.Record(session.Project, [(EditorCorpus.PlayerHurt.Id, "c1")]);
        await session.SaveAsync(Token);

        session.Contexts.Record(session.Project, [(EditorCorpus.PlayerHurt.Id, "c2")]);
        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));
        session.Undo();

        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task An_edit_during_a_run_does_not_change_its_inputs_and_marks_the_result_stale_when_it_completes()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var started = session.Resolved;
        var gate = NewGate();
        _runner.OnRun = Waiting(gate, Mixed());
        var run = vm.RunCommand.ExecuteAsync(null);

        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));
        Assert.Equal(PatchRunState.Running, vm.State);
        gate.SetResult();
        await run;

        Assert.True(started.Manifests == Assert.Single(_runner.Requests).Project.Manifests);
        Assert.Equal(PatchRunState.Stale, vm.State);
        Assert.Equal(2, vm.FailedHooks.Count);
    }

    [Fact]
    public async Task A_failed_run_is_not_made_stale_by_an_edit()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = (_, _, _) => throw new InvalidOperationException("boom");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Failed, vm.State);

        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));

        Assert.Equal(PatchRunState.Failed, vm.State);
    }

    // ------------------------------------------------------------------------------------------------------------------------ can run

    [Fact]
    public async Task Run_is_disabled_without_a_game_folder_with_a_reason()
    {
        var session = await OpenAsync(Runnable(folder: string.Empty));
        using var vm = Create(session);

        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.Equal("Set the game folder in Project settings.", vm.DisabledReason);

        // Executing it anyway does nothing.
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Empty(_runner.Requests);
        Assert.Equal(PatchRunState.None, vm.State);
    }

    [Fact]
    public async Task Run_is_disabled_without_Oxide_Core_in_the_game_folder_with_a_reason()
    {
        var session = await OpenAsync(Runnable(GameFolder(withOxideCore: false)));
        using var vm = Create(session);

        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);

        await vm.RunCommand.ExecuteAsync(null);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task A_path_to_a_file_that_is_not_there_disables_the_run_too()
    {
        var session = await OpenAsync(Runnable(GameFolder(), Path.Combine("lib", _coreName)));
        using var vm = Create(session);

        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
    }

    [Fact]
    public async Task The_game_folder_is_named_first_when_both_are_missing_and_blanks_count_as_missing()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        Assert.Null(vm.DisabledReason);

        session.Apply("blank", project => project with { TargetDirectory = "  ", OxideCorePath = "  " });

        Assert.Equal("Set the game folder in Project settings.", vm.DisabledReason);
    }

    [Fact]
    public async Task Run_becomes_enabled_when_the_settings_are_set()
    {
        var folder = GameFolder(withOxideCore: false);
        Directory.CreateDirectory(Path.Combine(folder, "lib"));
        File.WriteAllBytes(Path.Combine(folder, "lib", _coreName), [0]);
        var session = await OpenAsync(Runnable(string.Empty));
        using var vm = Create(session);
        var canChanged = 0;
        var reasons = 0;
        vm.RunCommand.CanExecuteChanged += (_, _) => canChanged++;
        vm.PropertyChanged += (_, e) => reasons += e.PropertyName == nameof(PatchRunViewModel.DisabledReason) ? 1 : 0;

        session.Apply("folder", project => project with { TargetDirectory = folder });
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
        session.Apply("core", project => project with { OxideCorePath = Path.Combine("lib", _coreName) });

        Assert.Null(vm.DisabledReason);
        Assert.True(vm.RunCommand.CanExecute(null));
        Assert.True(canChanged >= 2);
        Assert.True(reasons >= 2);
    }

    [Fact]
    public async Task A_network_game_folder_counts_as_set_and_its_Oxide_Core_as_present_without_probing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");

        var session = await OpenAsync(Runnable(folder: @"\\nowhere.invalid\share\Managed"));
        using var vm = Create(session);
        _runner.Result = Mixed();

        Assert.Null(vm.DisabledReason);
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(@"\\nowhere.invalid\share\Managed", Assert.Single(_runner.Requests).GameFolder);
    }

    [Fact]
    public async Task Reading_the_reason_and_the_command_state_does_not_ask_the_disk()
    {
        var probe = new CountingFileSystemProbe();
        var session = await OpenAsync();
        using var vm = new PatchRunViewModel(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler), probe);
        var afterConstruction = probe.Calls;
        Assert.True(afterConstruction >= 1);

        for (var i = 0; i < 5; i++)
        {
            Assert.Null(vm.DisabledReason);
            Assert.True(vm.RunCommand.CanExecute(null));
        }

        Assert.Equal(afterConstruction, probe.Calls);
    }

    [Fact]
    public async Task A_hook_edit_does_not_ask_the_disk_but_a_change_of_the_settings_does()
    {
        var probe = new CountingFileSystemProbe();
        var session = await OpenAsync();
        using var vm = new PatchRunViewModel(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler), probe);
        var before = probe.Calls;

        session.Apply("hook", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));
        session.Apply("rename", project => project with { Name = "Elsewhere" });
        session.Undo();
        Assert.Equal(before, probe.Calls);

        var other = GameFolder(name: "other");
        session.Apply("folder", project => project with { TargetDirectory = other });
        Assert.True(probe.Calls > before);
        Assert.Null(vm.DisabledReason);

        var afterFolder = probe.Calls;
        session.Apply("core", project => project with { OxideCorePath = Path.Combine("lib", _coreName) });
        Assert.True(probe.Calls > afterFolder);
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
    }

    [Fact]
    public async Task Refresh_asks_the_disk_again_without_any_change_of_the_project()
    {
        var folder = GameFolder(withOxideCore: false);
        var session = await OpenAsync(Runnable(folder));
        using var vm = Create(session);
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
        var canChanged = 0;
        var reasons = 0;
        vm.RunCommand.CanExecuteChanged += (_, _) => canChanged++;
        vm.PropertyChanged += (_, e) => reasons += e.PropertyName == nameof(PatchRunViewModel.DisabledReason) ? 1 : 0;

        // The user copies Oxide.Core.dll into the game folder: the project did not change, so nothing happens until the view asks.
        File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);
        Assert.NotNull(vm.DisabledReason);
        Assert.False(vm.RunCommand.CanExecute(null));
        vm.Refresh();

        Assert.Null(vm.DisabledReason);
        Assert.True(vm.RunCommand.CanExecute(null));
        Assert.True(canChanged >= 1);
        Assert.True(reasons >= 1);

        File.Delete(Path.Combine(folder, _coreName));
        vm.Refresh();
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
        Assert.False(vm.RunCommand.CanExecute(null));
    }

    [Fact]
    public async Task Running_checks_the_disk_one_last_time()
    {
        var folder = GameFolder();
        var session = await OpenAsync(Runnable(folder));
        using var vm = Create(session);
        Assert.Null(vm.DisabledReason);

        File.Delete(Path.Combine(folder, _coreName));
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Empty(_runner.Requests);
        Assert.Equal(PatchRunState.None, vm.State);
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", vm.DisabledReason);
    }

    // ------------------------------------------------------------------------------------------------------------------------ verify

    [Fact]
    public async Task Verify_runs_without_writing_and_always_verifies()
    {
        var session = await OpenAsync(Runnable() with { VerifyWhenPatching = false });
        using var vm = Create(session);
        _runner.Result = Mixed();
        Assert.False(vm.IsVerifyRun);

        await vm.VerifyCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal(PatchWriteMode.DryRun, request.WriteMode);
        Assert.True(request.Verify);
        Assert.True(vm.IsVerifyRun);
        Assert.Empty(_dialogs.Confirmations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Patch_verifies_only_when_the_project_says_so(bool setting)
    {
        var session = await OpenAsync(Runnable() with { VerifyWhenPatching = setting });
        using var vm = Create(session);
        _runner.Result = Mixed();
        await vm.VerifyCommand.ExecuteAsync(null);

        await vm.RunCommand.ExecuteAsync(null);

        var request = _runner.Requests[^1];
        Assert.Equal(PatchWriteMode.InPlace, request.WriteMode);
        Assert.Equal(setting, request.Verify);
        Assert.False(vm.IsVerifyRun);
    }

    [Fact]
    public async Task A_field_with_unapplied_text_is_committed_before_a_verify_run()
    {
        var session = await OpenAsync();
        using var editor = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), _assemblies, _runner);
        _runner.Result = Mixed();
        editor.OpenHookCommand.Execute(editor.HookList.Items.Single(static item => item.Name == "OnPlayerHurt").Id);
        var hurt = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        hurt.Category = "Players";
        editor.Settings.Name = "Typed, not committed";

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal("Typed, not committed", request.Project.Project.Name);
        Assert.Equal("Players", request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(static resolved => resolved.Hook.Name == "OnPlayerHurt").Hook.Category);
        Assert.False(hurt.HasPendingEdits);
    }

    // ------------------------------------------------------------------------------------------------------------------------ go to hook

    [Fact]
    public async Task GoToHook_raises_the_event_with_the_hook_id()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        var raised = new List<(object? Sender, HookId Id)>();
        vm.GoToHookRequested += (sender, id) => raised.Add((sender, id));

        vm.GoToHookCommand.Execute(EditorCorpus.PlayerHurt.Id);

        var (sender, requested) = Assert.Single(raised);
        Assert.Same(vm, sender);
        Assert.Equal(EditorCorpus.PlayerHurt.Id, requested);
    }

    // ------------------------------------------------------------------------------------------------------------------------ failures

    [Fact]
    public async Task A_runner_exception_becomes_State_Failed_with_a_message()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = (_, _, _) => throw new InvalidDataException("The assembly is damaged.");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.False(vm.IsRunning);
        Assert.Contains("The assembly is damaged.", vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(vm.FailedHooks);
        Assert.Null(vm.Elapsed);
    }

    [Fact]
    public async Task A_runner_that_fails_asynchronously_is_caught_too()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = async (_, _, _) =>
        {
            await Task.Yield();
            throw new IOException("Disk gone.");
        };

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Contains("Disk gone.", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_game_folder_names_the_folder()
    {
        var folder = GameFolder();
        var session = await OpenAsync(Runnable(folder));
        using var vm = Create(session);
        _runner.OnRun = (_, _, _) => throw new DirectoryNotFoundException("The game folder does not exist.");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Contains(folder, vm.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("Project settings", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_runner_cancellation_that_nobody_asked_for_is_a_failure_not_a_cancel()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = (_, _, _) => throw new OperationCanceledException("The engine timed out.");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Contains("The engine timed out.", vm.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_can_follow_a_failed_one()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = (_, _, _) => throw new InvalidDataException("bad");
        await vm.RunCommand.ExecuteAsync(null);

        _runner.OnRun = null;
        _runner.Result = Mixed();
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Null(vm.ErrorMessage);
    }

    // ------------------------------------------------------------------------------------------------------------------------ rows

    [Fact]
    public async Task A_hook_the_project_does_not_have_still_gets_a_row_without_a_method()
    {
        var session = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = new PatchRunResult(new PatchReport([new HookResult(new HookId("ffffffffffffffff"), "Ghost", HookOutcome.Failed, "gone")], []), TimeSpan.Zero);

        await vm.RunCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.FailedHooks);
        Assert.Equal("Ghost", row.HookName);
        Assert.Equal(string.Empty, row.TypeMethod);
        Assert.Equal("gone", row.Reason);
        Assert.Null(row.AssemblyName);
    }

    [Fact]
    public async Task A_result_looks_its_method_up_in_the_assembly_the_report_names()
    {
        var session = await OpenAsync();
        using var vm = Create(session);

        // A hook id is only unique within one assembly's manifest: the same id reported for the other assembly is not the hook of Assembly-CSharp.
        _runner.Result = new PatchRunResult(
            new PatchReport([Failed(EditorCorpus.PlayerHurt, "a"), new HookResult(EditorCorpus.PlayerHurt.Id, "Twin", HookOutcome.Failed, "b", EditorCorpus.Other)], []),
            TimeSpan.Zero);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(["BasePlayer::Hurt(Single, String)", string.Empty], vm.FailedHooks.Select(row => row.TypeMethod));
    }

    // ------------------------------------------------------------------------------------------------------------------------ lifetime

    [Fact]
    public async Task Dispose_cancels_a_run_in_progress_and_publishes_nothing()
    {
        var session = await OpenAsync();
        var vm = Create(session);
        var gate = NewGate();
        CancellationToken seen = default;
        _runner.OnRun = async (_, _, ct) =>
        {
            seen = ct;
            await gate.Task;

            return Mixed();
        };
        var run = vm.RunCommand.ExecuteAsync(null);

        vm.Dispose();
        Assert.True(seen.IsCancellationRequested);
        gate.SetResult();
        await run;

        Assert.Empty(vm.FailedHooks);
        Assert.NotEqual(PatchRunState.Completed, vm.State);
        vm.Dispose();
    }

    [Fact]
    public async Task Dispose_stops_following_the_session()
    {
        var session = await OpenAsync();
        var vm = Create(session);
        vm.Dispose();
        var notified = 0;
        vm.PropertyChanged += (_, _) => notified++;

        session.Apply("rename", project => project with { Name = "Elsewhere" });

        Assert.Equal(0, notified);
    }

    [Fact]
    public async Task Run_does_nothing_after_dispose()
    {
        var session = await OpenAsync();
        var vm = Create(session);
        vm.Dispose();

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Constructor_rejects_null_arguments()
    {
        var session = await OpenAsync();

        Assert.Throws<ArgumentNullException>(() => new PatchRunViewModel(null!, _runner, _dialogs, _assemblies));
        Assert.Throws<ArgumentNullException>(() => new PatchRunViewModel(session, null!, _dialogs, _assemblies));
    }

    // ------------------------------------------------------------------------------------------------------------------------ real data

    [Fact]
    public async Task Runs_the_real_Rust_project_through_the_real_runner_with_Verify_on()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var coreFile = Path.Combine(patched, _coreName);
        Assert.SkipUnless(File.Exists(coreFile), coreFile + " does not exist");

        // The engine reads Oxide.Core.dll from the game folder and the Rust Managed folder has none: use a temp copy of it with the patched folder's Oxide.Core.dll added.
        // The real folders are only read.
        var game = _temp.Combine("rust-managed");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(managed))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        File.Copy(coreFile, Path.Combine(game, _coreName), overwrite: true);

        // The .opj is opened on its own and only read; the edit that points it at the game is in memory only.
        var session = await ProjectSession.OpenAsync(opj, Token);
        session.Apply("Point at the game", project => project with { TargetDirectory = game });
        var runner = new CapturingRunner(new PatchRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<PatchEngine>.Instance));
        using var vm = new PatchRunViewModel(session, runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler));

        // A verify run: the rows are what this test compares (writing is the write tests' to check).
        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Null(vm.ErrorMessage);
        Assert.True(runner.Request!.Verify);
        Assert.Null(runner.Request.OxideCorePath);
        var report = runner.Result!.Report;

        // The rows are exactly the hooks of the report that were not applied (Skipped and Failed), in report order.
        var notApplied = report.Hooks.Where(static hook => hook.Outcome != HookOutcome.Applied).ToList();
        Assert.Equal(notApplied.Select(static hook => (hook.Id, hook.Name, hook.Outcome)), vm.FailedHooks.Select(static row => (row.HookId, row.HookName, row.Outcome)));
        Assert.All(vm.FailedHooks, row => Assert.NotEqual(string.Empty, row.TypeMethod));
        Assert.Equal(report.Problems, vm.Problems);
        Assert.Equal(report.Warnings, vm.Warnings);
        Assert.Equal(report.Diagnostics.Length, vm.Diagnostics.Count);
        Assert.Equal(runner.Result.Elapsed, vm.Elapsed);
        foreach (var group in vm.FailedHooks.GroupBy(static row => row.Reason).OrderByDescending(static group => group.Count()).Take(5))
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"  {group.Count()} x {(group.Key.Length > 140 ? group.Key[..140] + "..." : group.Key)}");
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Real Rust verify run: {report.Hooks.Length} hooks, {notApplied.Count} not applied ({notApplied.Count(static h => h.Outcome == HookOutcome.Failed)} failed, "
            + $"{notApplied.Count(static h => h.Outcome == HookOutcome.Skipped)} skipped), {vm.Problems} problems, {vm.Warnings} warnings, {vm.Diagnostics.Count} diagnostics, {vm.Elapsed?.TotalSeconds:F1} s.");
    }

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    /// <summary>
    /// Runs another runner and keeps the request and the result, to compare the view-model with what the runner reported.
    /// </summary>
    private sealed class CapturingRunner(IPatchRunner inner) : IPatchRunner
    {
        public PatchRunRequest? Request { get; private set; }

        public PatchRunResult? Result { get; private set; }

        public async Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            Request = request;
            Result = await inner.RunAsync(request, progress, ct);

            return Result;
        }
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs the handler on the reporting thread at once: no thread hop, so a test can look at the result right away.
    /// </summary>
    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }

    /// <summary>
    /// A synchronization context that queues what is posted to it, so a test decides when "the UI thread" runs it.
    /// </summary>
    private sealed class PumpContext : SynchronizationContext
    {
        private readonly Lock _gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate)
            {
                _queue.Enqueue((d, state));
            }
        }

        public void RunPending()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) next;
                lock (_gate)
                {
                    if (!_queue.TryDequeue(out next))
                    {
                        return;
                    }
                }

                next.Callback(next.State);
            }
        }
    }
}
