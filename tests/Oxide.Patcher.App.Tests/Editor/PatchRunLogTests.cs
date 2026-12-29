using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The patch log of <see cref="PatchRunViewModel"/>: built from the run's result, kept for the user to copy. Every run goes to a fake runner.
/// </summary>
public sealed class PatchRunLogTests : IDisposable
{
    private static readonly DateTimeOffset _now = new(2026, 12, 21, 10, 30, 5, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeClock _clock = new(_now);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<(ProjectSession Session, string Folder)> OpenAsync()
    {
        var folder = _temp.Combine("game");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Oxide.Core.dll"), [0]);
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = folder, OxideCorePath = null }, ct: Token);

        return (session, folder);
    }

    private PatchRunViewModel Create(ProjectSession session) =>
        new(session, _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler), null, _clipboard, _clock);

    private static HookResult Failed(HookDefinition hook, string reason) => new(hook.Id, hook.Name, HookOutcome.Failed, reason, hook.AssemblyName);

    private static HookResult Applied(HookDefinition hook) => new(hook.Id, hook.Name, HookOutcome.Applied, null, hook.AssemblyName);

    private static PatchRunResult Dry() =>
        new(
            new PatchReport([Applied(EditorCorpus.PlayerInit), Failed(EditorCorpus.PlayerHurt, "ILVerify found 1 error")], [new Diagnostic("OXP2201", Severity.Error, "Method rejected.", EditorCorpus.PlayerHurt.Id, EditorCorpus.Main)])
            {
                Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true),
            },
            TimeSpan.FromSeconds(2));

    private static PatchRunResult Wrote(string folder, params string[] written) =>
        new(new PatchReport([Applied(EditorCorpus.PlayerInit)], []) { WrittenFiles = [.. written] }, TimeSpan.FromSeconds(2), PatchWriteMode.InPlace, folder);

    private static PatchRunResult WriteFailed(string folder, params string[] written) =>
        new(
            new PatchReport(
                [Applied(EditorCorpus.PlayerInit), Failed(EditorCorpus.PlayerHurt, "ILVerify found 1 error")],
                [new Diagnostic(DiagnosticCodes.OutputWriteFailed, Severity.Error, "'Assembly-CSharp.dll' could not be written (The file is locked.);\nthe assemblies after it were not written.", null, "Assembly-CSharp.dll")])
            {
                WrittenFiles = [.. written],
                OtherProblems = 1,
            },
            TimeSpan.FromSeconds(2),
            PatchWriteMode.InPlace,
            folder);

    private static string[] Lines(string log) => log.Split('\n');

    [Fact]
    public async Task Log_is_empty_before_a_run_starts_again_with_its_header_and_is_set_when_published()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        Assert.Equal(string.Empty, vm.Log);
        Assert.False(vm.CopyLogCommand.CanExecute(null));
        _runner.Result = Dry();

        await vm.VerifyCommand.ExecuteAsync(null);

        var first = vm.Log;
        Assert.True(vm.CopyLogCommand.CanExecute(null));
        var lines = Lines(first);
        Assert.Equal("Verify (nothing is written)", lines[0]);
        Assert.Equal("Project: Corpus", lines[1]);
        Assert.Equal("Started: 2026-12-21T10:30:05+00:00", lines[2]);
        Assert.Equal("ILVerify: on", lines[3]);
        Assert.Contains("[failed] OnPlayerHurt: ILVerify found 1 error", lines);
        Assert.Contains("Verify done, nothing written: 1 failed", lines);
        Assert.Equal("Elapsed: 2.0 s", lines[^1]);

        // The next run replaces it at its start with its own header, and then with its own log.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? atStart = null;
        _runner.OnRun = async (_, _, ct) =>
        {
            atStart = vm.Log;
            await gate.Task.WaitAsync(ct);

            return Dry();
        };
        _clock.Advance(TimeSpan.FromMinutes(5));
        var second = vm.VerifyCommand.ExecuteAsync(null);
        string[] header = ["Verify (nothing is written)", "Project: Corpus", "Started: 2026-12-21T10:35:05+00:00", "ILVerify: on"];
        Assert.Equal(header, Lines(vm.Log));
        Assert.False(vm.CopyLogCommand.CanExecute(null));
        gate.SetResult();
        await second;
        Assert.Equal(header, Lines(atStart!));
        Assert.Contains("Started: 2026-12-21T10:35:05+00:00", Lines(vm.Log));
    }

    [Fact]
    public async Task The_kinds_of_the_log_lines_come_and_go_with_the_log()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        Assert.Empty(vm.LogKinds);
        _runner.Result = Dry();
        var seen = new List<(int Lines, int Kinds)>();
        vm.PropertyChanged += (_, e) =>
        {
            // The view reads the kinds when the log changes: they are set by then.
            if (e.PropertyName == nameof(PatchRunViewModel.Log))
            {
                seen.Add((vm.Log.Length == 0 ? 0 : Lines(vm.Log).Length, vm.LogKinds.Count));
            }
        };

        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.All(seen, static pair => Assert.Equal(pair.Lines, pair.Kinds));
        var lines = Lines(vm.Log);
        Assert.Equal(PatchLogKind.Failed, vm.LogKinds[Array.FindIndex(lines, static line => line.StartsWith("[failed]", StringComparison.Ordinal))]);

        _runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(Lines(vm.Log).Length, vm.LogKinds.Count);
        Assert.Equal(PatchLogKind.Failed, vm.LogKinds[^1]);
    }

    [Theory]
    [InlineData(0, 0, "Verify done, nothing written")]
    [InlineData(2, 7, "Verify done, nothing written: 2 failed, 7 skipped")]
    [InlineData(2, 0, "Verify done, nothing written: 2 failed")]
    [InlineData(0, 7, "Verify done, nothing written: 7 skipped")]
    public async Task The_result_line_of_a_verify_run_counts_what_was_not_applied(int failed, int skipped, string expected)
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        var hooks = Enumerable.Range(0, failed + skipped)
            .Select(n => new HookResult(EditorCorpus.PlayerHurt.Id, $"H{n}", n < failed ? HookOutcome.Failed : HookOutcome.Skipped, "why"));
        _runner.Result = new PatchRunResult(new PatchReport([Applied(EditorCorpus.PlayerInit), .. hooks], []), TimeSpan.FromSeconds(1));

        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal(expected, vm.ResultSummary);
        Assert.Contains(expected, Lines(vm.Log));
    }

    [Fact]
    public async Task The_result_line_of_a_verify_run_counts_modifiers_and_fields_too()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = new PatchRunResult(
            new PatchReport([Applied(EditorCorpus.PlayerInit)], [])
            {
                Modifiers = [new ModifierResult("M", HookOutcome.Failed, "why")],
                Fields = [new FieldResult("F", HookOutcome.Skipped, "why")],
            },
            TimeSpan.FromSeconds(1));

        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal("Verify done, nothing written: 1 failed, 1 skipped", vm.ResultSummary);
    }

    [Fact]
    public async Task A_real_run_log_says_patch_lists_the_summary_and_each_written_file_and_the_verify_switch()
    {
        var (session, folder) = await OpenAsync();
        session.Apply("Do not verify", static project => project with { VerifyWhenPatching = false });
        using var vm = Create(session);
        _runner.Result = Wrote(folder, "Assembly-CSharp_Original.dll", "Assembly-CSharp.dll");

        await vm.RunCommand.ExecuteAsync(null);

        var lines = Lines(vm.Log);
        Assert.Equal("Mode: Patch", lines[3]);
        Assert.Equal("ILVerify: off", lines[4]);
        var summary = Array.IndexOf(lines, vm.ResultSummary);
        Assert.True(summary > 0);
        Assert.Equal("Written: Assembly-CSharp_Original.dll", lines[summary + 1]);
        Assert.Equal("Written: Assembly-CSharp.dll", lines[summary + 2]);
        Assert.Equal("1 of 1 hook applied, 0 skipped, 0 failed, 0 warnings", lines[summary + 3]);
    }

    [Fact]
    public async Task CopyLog_copies_the_log_and_reports_a_failed_copy_in_CopyError()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Dry();
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Null(vm.CopyError);

        vm.CopyLogCommand.Execute(null);

        Assert.Equal([vm.Log], _clipboard.Texts);
        Assert.Null(vm.CopyError);

        _clipboard.Succeeds = false;
        vm.CopyLogCommand.Execute(null);

        Assert.Equal(2, _clipboard.Texts.Count);
        Assert.Equal("The log could not be copied.", vm.CopyError);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(PatchRunState.Completed, vm.State);

        // A later successful copy takes the message back.
        _clipboard.Succeeds = true;
        vm.CopyLogCommand.Execute(null);
        Assert.Null(vm.CopyError);
    }

    [Fact]
    public async Task A_failed_copy_after_a_failed_run_leaves_the_run_error_and_the_state_alone()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll");
        await vm.RunCommand.ExecuteAsync(null);
        var error = vm.ErrorMessage;
        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.NotNull(error);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        _clipboard.Succeeds = false;

        vm.CopyLogCommand.Execute(null);

        Assert.Equal("The log could not be copied.", vm.CopyError);
        Assert.Equal(error, vm.ErrorMessage);
        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Equal([nameof(PatchRunViewModel.CopyError)], changed);

        // A copy that works clears only the copy error.
        _clipboard.Succeeds = true;
        vm.CopyLogCommand.Execute(null);
        Assert.Null(vm.CopyError);
        Assert.Equal(error, vm.ErrorMessage);
        Assert.Equal(PatchRunState.Failed, vm.State);
    }

    [Fact]
    public async Task The_next_run_clears_the_copy_error()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = Dry();
        await vm.VerifyCommand.ExecuteAsync(null);
        _clipboard.Succeeds = false;
        vm.CopyLogCommand.Execute(null);
        Assert.NotNull(vm.CopyError);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? atStart = "unset";
        _runner.OnRun = async (_, _, ct) =>
        {
            atStart = vm.CopyError;
            await gate.Task.WaitAsync(ct);

            return Dry();
        };
        var run = vm.VerifyCommand.ExecuteAsync(null);
        Assert.Null(vm.CopyError);
        gate.SetResult();
        await run;

        Assert.Null(atStart);
        Assert.Null(vm.CopyError);
    }

    [Fact]
    public async Task A_superseded_run_leaves_no_log_of_its_own()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);
        var olderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _runner.OnRun = async (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                // The older run ignores its cancellation and returns a report of its own after the newer run has ended.
                olderStarted.SetResult();
                await olderGate.Task;

                return new PatchRunResult(new PatchReport([Failed(EditorCorpus.PlayerHurt, "from the older run")], []), TimeSpan.FromSeconds(9));
            }

            return Dry();
        };

        var older = vm.VerifyCommand.ExecuteAsync(null);
        await olderStarted.Task;
        await vm.VerifyCommand.ExecuteAsync(null);
        var newerLog = vm.Log;
        Assert.Contains("[failed] OnPlayerHurt: ILVerify found 1 error", Lines(newerLog));

        olderGate.SetResult();
        await older;

        Assert.Equal(newerLog, vm.Log);
        Assert.DoesNotContain("from the older run", vm.Log, StringComparison.Ordinal);
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task A_cancelled_or_failed_run_has_a_log_that_says_so()
    {
        var (session, _) = await OpenAsync();
        using var vm = Create(session);

        // A runner exception: header and the message, no hook lines.
        _runner.OnRun = static (_, _, _) => throw new InvalidOperationException("the engine broke\r\non two lines");
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Failed, vm.State);
        var lines = Lines(vm.Log);
        Assert.Equal(["Verify (nothing is written)", "Project: Corpus", "Started: 2026-12-21T10:30:05+00:00", "ILVerify: requested", "Failed: the engine broke on two lines"], lines);
        Assert.True(vm.CopyLogCommand.CanExecute(null));

        // A cancel without a result: header and Cancelled.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.OnRun = async (_, _, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);

            return Dry();
        };
        var run = vm.VerifyCommand.ExecuteAsync(null);
        await started.Task;
        vm.CancelCommand.Execute(null);
        await run;
        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(["Verify (nothing is written)", "Project: Corpus", "Started: 2026-12-21T10:30:05+00:00", "ILVerify: requested", "Cancelled"], Lines(vm.Log));
    }

    [Fact]
    public async Task A_cancelled_run_that_wrote_before_it_stopped_lists_what_it_wrote_and_no_hooks()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runner.OnRun = async (_, _, _) =>
        {
            started.SetResult();
            await gate.Task;

            return Wrote(folder, "Assembly-CSharp_Original.dll", "Assembly-CSharp.dll");
        };
        var run = vm.RunCommand.ExecuteAsync(null);
        await started.Task;
        vm.CancelCommand.Execute(null);
        gate.SetResult();
        await run;

        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.Equal(
            [
                "Oxide Patcher patch log",
                "Project: Corpus",
                "Started: 2026-12-21T10:30:05+00:00",
                "Mode: Patch",
                "ILVerify: requested",
                "Cancelled after writing 1 file",
                "Written: Assembly-CSharp_Original.dll",
                "Written: Assembly-CSharp.dll",
            ],
            Lines(vm.Log));
    }

    [Fact]
    public async Task A_failed_write_keeps_the_full_log_but_publishes_no_rows()
    {
        var (session, folder) = await OpenAsync();
        using var vm = Create(session);
        _runner.Result = WriteFailed(folder, "Assembly-CSharp_Original.dll");

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Failed, vm.State);
        Assert.Empty(vm.FailedHooks);
        Assert.Empty(vm.Diagnostics);
        var lines = Lines(vm.Log);
        Assert.Contains("[applied] OnPlayerInit (Assembly-CSharp.dll)", lines);
        Assert.Contains("[failed] OnPlayerHurt: ILVerify found 1 error", lines);
        Assert.Contains("[error] OXP3028 'Assembly-CSharp.dll' could not be written (The file is locked.); the assemblies after it were not written.", lines);
        Assert.Contains($"Failed: {vm.ErrorMessage}", lines);
        Assert.Contains(vm.ResultSummary, lines);
        Assert.Contains("Written: Assembly-CSharp_Original.dll", lines);
        Assert.Equal("Elapsed: 2.0 s", lines[^1]);
        Assert.True(vm.CopyLogCommand.CanExecute(null));
    }

    [Fact]
    public async Task The_public_constructors_check_the_clipboard_and_the_one_without_it_reports_a_failed_copy()
    {
        var (session, _) = await OpenAsync();
        using var withClipboard = new PatchRunViewModel(session, _runner, _dialogs, _assemblies, _clipboard, _clock);
        Assert.Equal(string.Empty, withClipboard.Log);
        Assert.Throws<ArgumentNullException>(() => new PatchRunViewModel(session, _runner, _dialogs, _assemblies, (IClipboardService)null!, TimeProvider.System));

        // A host without a clipboard: the log is built, the copy reports its failure instead of throwing.
        using var without = new PatchRunViewModel(session, _runner, _dialogs, _assemblies);
        _runner.Result = Dry();
        await without.VerifyCommand.ExecuteAsync(null);
        without.CopyLogCommand.Execute(null);
        Assert.Equal("The log could not be copied.", without.CopyError);
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs the handler at once on the reporting thread.
    /// </summary>
    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
