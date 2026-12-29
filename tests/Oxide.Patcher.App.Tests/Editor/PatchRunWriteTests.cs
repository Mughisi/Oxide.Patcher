using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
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

/// <summary>
/// The write side of <see cref="PatchRunViewModel"/>: Patch writes in place after a confirmation, Dry run writes nothing, the result says what was written, the caches are
/// invalidated after a write and a cancel during the write is all or nothing. Every run goes to a fake runner: nothing here touches a game folder.
/// </summary>
public sealed class PatchRunWriteTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";
    private const string _finishing = "Cancelling... (a write that has already started is finished first)";

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeGameAssemblyService _assemblies = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private string GameFolder(string name = "game")
    {
        var folder = _temp.Combine(name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);

        return folder;
    }

    private async Task<(ProjectSession Session, string Folder)> OpenAsync(string? folder = null)
    {
        folder ??= GameFolder();
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = folder, OxideCorePath = null }, ct: Token);

        return (session, folder);
    }

    private PatchRunViewModel Create(ProjectSession session) => new(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler));

    private static string Question(string folder) => $"Write the patched assemblies into {folder}? The original files are kept as *_Original.dll next to them.";

    private static HookResult Failed(HookDefinition hook, string reason) => new(hook.Id, hook.Name, HookOutcome.Failed, reason, hook.AssemblyName);

    /// <summary>
    /// What the runner returns for an in-place run that wrote <paramref name="written"/> into <paramref name="folder"/>.
    /// </summary>
    private static PatchRunResult Wrote(string folder, params string[] written) =>
        new(
            new PatchReport([Failed(EditorCorpus.PlayerHurt, "ILVerify found 1 error")], [new Diagnostic("OXP2201", Severity.Error, "Method rejected.", EditorCorpus.PlayerHurt.Id, EditorCorpus.Main)])
            {
                WrittenFiles = [.. written],
            },
            TimeSpan.FromSeconds(2),
            PatchWriteMode.InPlace,
            folder);

    /// <summary>
    /// Two new pristine copies and the two patched assemblies, in the engine's write order.
    /// </summary>
    private static string[] FourFiles => ["Assembly-CSharp_Original.dll", "Rust.Global_Original.dll", "Assembly-CSharp.dll", "Rust.Global.dll"];

    private static PatchRunResult DryResult() => new(new PatchReport([Failed(EditorCorpus.PlayerHurt, "x")], []), TimeSpan.FromSeconds(1));

    private static PatchRunResult WriteFailed(string folder, params string[] written) =>
        new(
            new PatchReport(
                [],
                [new Diagnostic(DiagnosticCodes.OutputWriteFailed, Severity.Error, "'Assembly-CSharp.dll' could not be written (The file is locked.);\nthe assemblies after it were not written.", null, "Assembly-CSharp.dll")])
            {
                WrittenFiles = [.. written],
                OtherProblems = 1,
            },
            TimeSpan.FromSeconds(2),
            PatchWriteMode.InPlace,
            folder);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ------------------------------------------------------------------------------------------------------------------------ confirmation

    [Fact]
    public async Task Patch_asks_once_names_the_folder_and_passes_InPlace()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Wrote(folder, FourFiles);
        Assert.Equal(PatchWriteMode.DryRun, vm.WriteMode);

        await vm.RunCommand.ExecuteAsync(null);

        var (title, message, accept, cancel) = Assert.Single(_dialogs.Confirmations);
        Assert.Equal("Patch the game", title);
        Assert.Equal(Question(folder), message);
        Assert.Equal("Patch", accept);
        Assert.Equal("Cancel", cancel);
        var request = Assert.Single(_runner.Requests);
        Assert.Equal(PatchWriteMode.InPlace, request.WriteMode);
        Assert.Equal(folder, request.GameFolder);
        Assert.Equal(PatchWriteMode.InPlace, vm.WriteMode);
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task The_confirmation_names_the_trimmed_folder_and_a_network_folder_too()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");

        const string unc = @"\\nowhere.invalid\share\Managed";
        var (session, _) = await OpenAsync(unc);
        session.Apply("pad", static project => project with { TargetDirectory = "  " + unc + " " });
        using var vm = Create(session);
        _dialogs.ConfirmAnswer = false;

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(Question(unc), Assert.Single(_dialogs.Confirmations).Message);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Declining_the_confirmation_runs_nothing_and_leaves_the_state()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);

        // A dry run is going when the user asks to patch and then declines: it goes on as if nothing had happened.
        var gate = NewGate();
        CancellationToken dryToken = default;
        _runner.OnRun = async (_, progress, ct) =>
        {
            dryToken = ct;
            progress!.Report(new PatchProgress(PatchEngine.HooksStage, 2, 5));
            await gate.Task.WaitAsync(ct);

            return DryResult();
        };
        var dry = vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Running, vm.State);
        _dialogs.ConfirmAnswer = false;
        // The last look at the disk before the question republishes the reason (unchanged); nothing else may change.
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(PatchRunViewModel.DisabledReason))
            {
                changed.Add(e.PropertyName);
            }
        };

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Confirmations);
        Assert.Single(_runner.Requests);
        Assert.Empty(changed);
        Assert.False(dryToken.IsCancellationRequested);
        Assert.True(vm.IsRunning);
        Assert.Equal(PatchRunState.Running, vm.State);
        Assert.Equal(PatchEngine.HooksStage, vm.Stage);
        Assert.Equal(PatchWriteMode.DryRun, vm.WriteMode);

        gate.SetResult();
        await dry;
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal("Verify done, nothing written: 1 failed", vm.ResultSummary);

        // Declining is not remembered: the next Patch asks again, and accepting runs it.
        _dialogs.ConfirmAnswer = true;
        _runner.OnRun = null;
        _runner.Result = Wrote(folder, FourFiles);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Equal(PatchWriteMode.InPlace, _runner.Requests[^1].WriteMode);
    }

    [Fact]
    public async Task The_second_patch_in_the_same_window_does_not_ask()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Wrote(folder, FourFiles);

        await vm.RunCommand.ExecuteAsync(null);
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Confirmations);
        Assert.Equal([PatchWriteMode.InPlace, PatchWriteMode.InPlace], _runner.Requests.Select(static request => request.WriteMode));

        // A new window (a new view-model) asks again.
        using var other = Create(session);
        await other.RunCommand.ExecuteAsync(null);
        Assert.Equal(2, _dialogs.Confirmations.Count);
    }

    [Fact]
    public async Task Dry_run_never_asks_and_passes_DryRun_and_the_summary_says_nothing_was_written()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = DryResult();

        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(PatchWriteMode.DryRun, Assert.Single(_runner.Requests).WriteMode);
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal(PatchWriteMode.DryRun, vm.WriteMode);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Null(vm.OutputFolder);
        Assert.Equal("Verify done, nothing written: 1 failed", vm.ResultSummary);
        Assert.Single(vm.FailedHooks);
        Assert.Empty(_assemblies.Invalidations);

        // A dry run does not stand in for the confirmation: the first Patch still asks.
        _runner.Result = Wrote(folder, FourFiles);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Single(_dialogs.Confirmations);

        // And after a write a dry run says it wrote nothing (the earlier write is not its result).
        _runner.Result = DryResult();
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Verify done, nothing written: 1 failed", vm.ResultSummary);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Null(vm.OutputFolder);
    }

    // ------------------------------------------------------------------------------------------------------------------------ results

    [Fact]
    public async Task A_run_that_wrote_files_publishes_them_the_summary_and_invalidates_the_caches_once()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Wrote(folder, FourFiles);
        var invalidationsWhenDone = -1;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PatchRunViewModel.State) && vm.State == PatchRunState.Completed)
            {
                invalidationsWhenDone = _assemblies.Invalidations.Count;
            }
        };

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.True(vm.WroteFiles);
        Assert.Equal(FourFiles, vm.WrittenFiles);
        Assert.Equal(folder, vm.OutputFolder);
        Assert.Equal($"Wrote 2 files to {folder} (originals kept as *_Original.dll)", vm.ResultSummary);
        Assert.Equal([folder], _assemblies.Invalidations);
        Assert.Equal(1, invalidationsWhenDone);

        // The rest of the result is published as for any run.
        Assert.Single(vm.FailedHooks);
        Assert.Single(vm.Diagnostics);
        Assert.Equal(TimeSpan.FromSeconds(2), vm.Elapsed);

        // The next run starts clean, and a second write (the _Original copies exist now: only the patched assemblies) counts what it wrote.
        var gate = NewGate();
        _runner.OnRun = async (_, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);

            return Wrote(folder, "Assembly-CSharp.dll");
        };
        var run = vm.RunCommand.ExecuteAsync(null);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Null(vm.OutputFolder);
        Assert.Equal(string.Empty, vm.ResultSummary);
        gate.SetResult();
        await run;
        Assert.Equal($"Wrote 1 file to {folder} (originals kept as *_Original.dll)", vm.ResultSummary);
        Assert.Equal([folder, folder], _assemblies.Invalidations);
    }

    [Fact]
    public async Task A_failed_write_publishes_Failed_with_the_runner_message_no_written_files_and_does_not_invalidate()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Equal("'Assembly-CSharp.dll' could not be written (The file is locked.); the assemblies after it were not written.", vm.ErrorMessage);
        Assert.False(vm.IsRunning);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Equal("The patched assemblies were not written", vm.ResultSummary);
        Assert.Empty(_assemblies.Invalidations);
        Assert.Empty(vm.FailedHooks);

        // A runner that throws: nothing is claimed about the disk, but it may have written before it threw, so the game files are read again.
        _runner.Result = null;
        _runner.OnRun = static (_, _, _) => throw new IOException("Disk gone.");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Equal("Disk gone.", vm.ErrorMessage);
        Assert.False(vm.WroteFiles);
        Assert.Equal(string.Empty, vm.ResultSummary);
        Assert.Equal([folder], _assemblies.Invalidations);
    }

    [Fact]
    public async Task A_failed_write_that_left_pristine_copies_does_not_say_nothing_was_written_and_invalidates()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll", "Rust.Global_ORIGINAL.dll");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.False(vm.WroteFiles);
        Assert.Equal(["Assembly-CSharp_Original.dll", "Rust.Global_ORIGINAL.dll"], vm.WrittenFiles);
        Assert.Equal(folder, vm.OutputFolder);
        Assert.Equal("The patched assemblies were not written (2 pristine *_Original.dll copies were made)", vm.ResultSummary);
        Assert.DoesNotContain("nothing", vm.ResultSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([folder], _assemblies.Invalidations);

        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("The patched assemblies were not written (1 pristine *_Original.dll copy was made)", vm.ResultSummary);
    }

    [Fact]
    public async Task A_write_failure_that_kept_patched_files_it_could_not_take_back_is_still_a_failure_and_says_what_remains()
    {
        // The engine leaves a file it cannot take back and names it in the error: the run failed, and the summary says which patched assemblies are in the folder.
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll", "Assembly-CSharp.dll");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.False(vm.WroteFiles);
        Assert.Equal("'Assembly-CSharp.dll' could not be written (The file is locked.); the assemblies after it were not written.", vm.ErrorMessage);
        Assert.Equal($"The write failed part-way and could not be fully undone: 1 patched assembly remains in {folder} (Assembly-CSharp.dll)", vm.ResultSummary);
        Assert.Equal(["Assembly-CSharp_Original.dll", "Assembly-CSharp.dll"], vm.WrittenFiles);
        Assert.Equal([folder], _assemblies.Invalidations);
    }

    [Fact]
    public async Task A_write_failure_that_kept_two_patched_files_names_both()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp.dll", "rust.global.DLL");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.False(vm.WroteFiles);
        Assert.Equal($"The write failed part-way and could not be fully undone: 2 patched assemblies remain in {folder} (Assembly-CSharp.dll, rust.global.DLL)", vm.ResultSummary);
        Assert.Equal([folder], _assemblies.Invalidations);
    }

    [Fact]
    public async Task A_project_assembly_whose_own_name_ends_in_Original_counts_as_a_patched_assembly()
    {
        // The classification is by the project's assemblies, not by the suffix: Foo_Original.dll is a game assembly here, and Foo_Original_Original.dll its pristine copy.
        const string foo = "Foo_Original.dll";
        var folder = GameFolder();
        var project = new Project("Odd", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(foo, [EditorCorpus.Simple("OnFoo", foo, "Foo", EditorCorpus.Hurt)], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        using var vm = Create(session);
        _runner.Result = Wrote(folder, "Foo_Original_Original.dll", foo);

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.True(vm.WroteFiles);
        Assert.Equal($"Wrote 1 file to {folder} (originals kept as *_Original.dll)", vm.ResultSummary);

        // Only the pristine copy written, and the write failed: a copy, not a patched assembly.
        _runner.Result = WriteFailed(folder, "Foo_Original_Original.dll");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal("The patched assemblies were not written (1 pristine *_Original.dll copy was made)", vm.ResultSummary);
    }

    [Fact]
    public async Task The_patched_file_count_follows_what_the_run_left_written_and_starts_over_with_the_next_run()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Equal(0, vm.PatchedFileCount);

        // A write: the patched assemblies, not the pristine copies.
        _runner.Result = Wrote(folder, FourFiles);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.PatchedFileCount);
        Assert.Contains(nameof(PatchRunViewModel.PatchedFileCount), changed);

        // The next run starts at nothing, and a dry run writes nothing.
        var gate = NewGate();
        _runner.OnRun = async (_, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);

            return DryResult();
        };
        var dry = vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.PatchedFileCount);
        gate.SetResult();
        await dry;
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal(0, vm.PatchedFileCount);

        // A failed write that took everything back, and one that failed part-way: what remains in the folder.
        _runner.OnRun = null;
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.PatchedFileCount);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll", "Assembly-CSharp.dll");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Equal(1, vm.PatchedFileCount);

        // A runner that throws claims nothing.
        _runner.Result = null;
        _runner.OnRun = static (_, _, _) => throw new IOException("Disk gone.");
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(0, vm.PatchedFileCount);

        // Cancelled after the engine had written: the files are written all the same.
        var written = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await written.Task;

            return Wrote(folder, FourFiles);
        };
        var run = vm.RunCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        written.SetResult();
        await run;
        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(2, vm.PatchedFileCount);
    }

    // ------------------------------------------------------------------------------------------------------------------------ cancel

    [Fact]
    public async Task Cancel_while_the_writing_stage_is_reported_shows_the_finishing_text_and_the_result_is_published_whole_or_not_at_all()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var gate = NewGate();
        IProgress<PatchProgress>? reporter = null;
        _runner.OnRun = async (_, progress, _) =>
        {
            reporter = progress;
            progress!.Report(new PatchProgress(PatchEngine.WritingStage, 1, 2));
            await gate.Task; // The engine does not stop once it writes.

            return Wrote(folder, FourFiles);
        };
        var run = vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchEngine.WritingStage, vm.Stage);

        vm.CancelCommand.Execute(null);
        Assert.Equal(_finishing, vm.Stage);
        reporter!.Report(new PatchProgress(PatchEngine.WritingStage, 2, 2));
        Assert.Equal(_finishing, vm.Stage);
        Assert.True(vm.IsRunning);

        gate.SetResult();
        await run;

        // The run is cancelled: its rows, diagnostics and counts are dropped; but the disk changed, and that is said and the caches are invalidated.
        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.False(vm.IsRunning);
        Assert.Equal(string.Empty, vm.Stage);
        Assert.Empty(vm.FailedHooks);
        Assert.Empty(vm.Diagnostics);
        Assert.Equal(0, vm.Problems);
        Assert.Null(vm.Elapsed);
        Assert.True(vm.WroteFiles);
        Assert.Equal(FourFiles, vm.WrittenFiles);
        Assert.Equal(folder, vm.OutputFolder);
        Assert.Equal("Cancelled after writing 2 files", vm.ResultSummary);
        Assert.Equal([folder], _assemblies.Invalidations);

        // A cancel that stopped the engine before it wrote: nothing about the disk, nothing invalidated.
        var second = NewGate();
        _runner.OnRun = async (_, progress, _) =>
        {
            progress!.Report(new PatchProgress(PatchEngine.HooksStage, 1, 9));
            await second.Task;

            return new PatchRunResult(new PatchReport([], []), TimeSpan.Zero, PatchWriteMode.InPlace, folder);
        };
        run = vm.RunCommand.ExecuteAsync(null);
        vm.CancelCommand.Execute(null);
        Assert.Equal("Cancelling...", vm.Stage);
        second.SetResult();
        await run;
        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Null(vm.OutputFolder);
        Assert.Equal(string.Empty, vm.ResultSummary);
        Assert.Single(_assemblies.Invalidations);
    }

    [Fact]
    public async Task A_dry_run_cancelled_in_its_writing_stage_just_cancels()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = async (_, progress, ct) =>
        {
            progress!.Report(new PatchProgress(PatchEngine.WritingStage, 1, 2));
            await Task.Delay(Timeout.Infinite, ct);

            return DryResult();
        };
        var run = vm.VerifyCommand.ExecuteAsync(null);

        vm.CancelCommand.Execute(null);
        Assert.Equal("Cancelling...", vm.Stage);
        await run;

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(string.Empty, vm.ResultSummary);
    }

    [Fact]
    public async Task Cancel_of_a_patch_while_verifying_says_a_started_write_is_finished_first_and_the_engine_may_still_stop()
    {
        // With Verify on, the real write follows the Verifying reports and the engine may still stop there, so the text promises neither.
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        _runner.OnRun = async (_, progress, ct) =>
        {
            progress!.Report(new PatchProgress(PatchEngine.VerifyingStage, 1, 2));
            await Task.Delay(Timeout.Infinite, ct);

            return DryResult();
        };
        var run = vm.RunCommand.ExecuteAsync(null);

        vm.CancelCommand.Execute(null);
        Assert.Equal(_finishing, vm.Stage);
        await run;

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(string.Empty, vm.Stage);
        Assert.Equal(string.Empty, vm.ResultSummary);
        Assert.False(vm.WroteFiles);
        Assert.Empty(_assemblies.Invalidations);
    }

    [Fact]
    public async Task The_waiting_text_goes_when_the_wait_ends()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var writing = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await writing.Task;

            return Wrote(folder, "Assembly-CSharp.dll");
        };
        var first = vm.RunCommand.ExecuteAsync(null);

        // The second run's engine reports nothing at first: the stage must not keep saying it waits.
        var engine = NewGate();
        var started = NewGate();
        _runner.OnRun = async (_, _, ct) =>
        {
            started.SetResult();
            await engine.Task.WaitAsync(ct);

            return DryResult();
        };
        var second = vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Waiting for the previous patch to finish writing...", vm.Stage);

        writing.SetResult();
        await first;
        await started.Task.WaitAsync(Token);
        Assert.Equal("Starting...", vm.Stage);
        Assert.True(vm.IsRunning);

        engine.SetResult();
        await second;
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task A_run_started_while_a_patch_is_still_writing_waits_for_that_write_to_end()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var writing = NewGate();
        _runner.OnRun = async (_, progress, _) =>
        {
            progress!.Report(new PatchProgress(PatchEngine.WritingStage, 1, 1));
            await writing.Task; // Past the point where the engine stops for a cancel.

            return Wrote(folder, "Assembly-CSharp.dll");
        };
        var first = vm.RunCommand.ExecuteAsync(null);

        _runner.OnRun = null;
        _runner.Result = DryResult();
        var second = vm.VerifyCommand.ExecuteAsync(null);

        // The second run does not reach the engine while the first one writes the folder.
        Assert.Single(_runner.Requests);
        Assert.Equal(PatchRunState.Running, vm.State);
        Assert.Equal("Waiting for the previous patch to finish writing...", vm.Stage);

        writing.SetResult();
        await first;
        await second;

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal($"Verify done, nothing written: 1 failed. The previous patch had already written 1 file to {folder}", vm.ResultSummary);

        // The superseded write changed the disk all the same: the caches are invalidated, though its rows are not shown.
        Assert.Equal([folder], _assemblies.Invalidations);
    }

    // ------------------------------------------------------------------------------------------------------------------------ rules

    [Fact]
    public async Task The_busy_and_BeforeRun_rules_are_unchanged_for_both_commands()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var asked = new List<int>();
        vm.BeforeRun = () =>
        {
            asked.Add(_dialogs.Confirmations.Count);

            return false;
        };

        // BeforeRun refuses: no question, no run, no state.
        await vm.RunCommand.ExecuteAsync(null);
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal([0, 0], asked);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Empty(_runner.Requests);
        Assert.Equal(PatchRunState.None, vm.State);

        // BeforeRun lets it run: the question comes after it.
        vm.BeforeRun = () =>
        {
            asked.Add(_dialogs.Confirmations.Count);

            return true;
        };
        _runner.Result = Wrote(folder, FourFiles);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(0, asked[^1]);
        Assert.Single(_dialogs.Confirmations);

        // Without Oxide.Core both are disabled with the same reason, and executing them anyway asks nothing.
        File.Delete(Path.Combine(folder, _coreName));
        vm.Refresh();
        Assert.NotNull(vm.DisabledReason);
        Assert.False(vm.RunCommand.CanExecute(null));
        Assert.False(vm.VerifyCommand.CanExecute(null));
        var notified = 0;
        vm.VerifyCommand.CanExecuteChanged += (_, _) => notified++;
        File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);
        vm.Refresh();
        Assert.True(notified >= 1);
        Assert.True(vm.VerifyCommand.CanExecute(null));
        File.Delete(Path.Combine(folder, _coreName));
        vm.Refresh();

        var requests = _runner.Requests.Count;
        await vm.VerifyCommand.ExecuteAsync(null);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(requests, _runner.Requests.Count);
        Assert.Single(_dialogs.Confirmations);
    }

    [Fact]
    public async Task A_dry_run_while_a_save_runs_refuses_to_start_and_keeps_the_pending_text_like_Patch()
    {
        var game = GameFolder();
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = game, OxideCorePath = null }, ct: Token);
        var picker = new FakeFilePickerService();
        using var editor = new EditorViewModel(session, _dialogs, picker, new FakeWindowService(), _assemblies, _runner);
        _runner.Result = DryResult();
        editor.OpenHookCommand.Execute(editor.HookList.Items.Single(static item => item.Name == "OnPlayerHurt").Id);
        var hurt = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        var gate = new TaskCompletionSource();
        picker.SaveGate = gate.Task;
        picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);
        hurt.Category = "Players";

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Empty(_runner.Requests);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(PatchRunState.None, editor.PatchRun.State);
        Assert.Equal("A save is in progress. Run the patch again when it has finished.", editor.Error);
        Assert.True(hurt.HasPendingEdits);

        gate.SetResult();
        await saving;
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal(PatchWriteMode.DryRun, request.WriteMode);
        Assert.Equal("Players", request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(static resolved => resolved.Hook.Name == "OnPlayerHurt").Hook.Category);
        Assert.False(hurt.HasPendingEdits);
    }

    [Fact]
    public async Task Editing_the_project_after_a_write_marks_the_result_stale_as_before()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Wrote(folder, FourFiles);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, vm.State);
        var summary = vm.ResultSummary;

        session.Apply("edit", EditorCorpus.SetIndex(EditorCorpus.PlayerHurt.Id, 7));

        // Stale like any run; what was written stays said, and the edit invalidates nothing.
        Assert.Equal(PatchRunState.Stale, vm.State);
        Assert.True(vm.WroteFiles);
        Assert.Equal(summary, vm.ResultSummary);
        Assert.Equal(FourFiles, vm.WrittenFiles);
        Assert.Single(_assemblies.Invalidations);

        session.Undo();
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task Constructor_rejects_null_services()
    {
        var (session, _) = await OpenAsync();

        Assert.Throws<ArgumentNullException>(() => new PatchRunViewModel(session, _runner, null!, _assemblies));
        Assert.Throws<ArgumentNullException>(() => new PatchRunViewModel(session, _runner, _dialogs, null!));
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs the handler at once on the reporting thread.
    /// </summary>
    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
