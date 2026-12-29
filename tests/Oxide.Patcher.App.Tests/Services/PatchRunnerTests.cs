using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class PatchRunnerTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static PatchRunner Runner() => new(NullLogger<PatchEngine>.Instance);

    private string GameFolder(bool withOxideCore = true)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder, withOxideCore);

        return folder;
    }

    private static ResolvedProject ValidProject(string? oxideCorePath = null) =>
        CorpusGame.Project(oxideCorePath, CorpusGame.Simple("OnUpdate", CorpusGame.Update), CorpusGame.Simple("OnHeal", CorpusGame.Heal, index: 1));

    [Fact]
    public async Task Runs_a_corpus_project_in_memory_with_verify_and_reports_applied_hooks()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var progress = new RecordingProgress();

        var result = await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, null, Verify: true), progress, ct);

        Assert.Equal(2, result.Report.Hooks.Length);
        Assert.All(result.Report.Hooks, hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
        Assert.Equal(0, result.Report.Problems);
        Assert.Empty(result.Report.WrittenFiles);
        Assert.True(result.Elapsed > TimeSpan.Zero);

        // The engine reported its stages, verification included.
        Assert.Contains(progress.Reports, p => p.Stage == PatchEngine.HooksStage && p.Done == p.Total);
        Assert.Contains(progress.Reports, p => p.Stage == PatchEngine.VerifyingStage);
    }

    [Fact]
    public async Task Takes_Oxide_Core_from_the_given_file_or_folder_when_the_game_folder_has_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder(withOxideCore: false);
        var oxideCoreFile = CorpusGame.WriteOxideCore(_temp.Combine("oxide"));

        foreach (var oxideCore in new[] { oxideCoreFile, _temp.Combine("oxide") })
        {
            var result = await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, oxideCore, Verify: true), null, ct);
            Assert.All(result.Report.Hooks, hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
            Assert.Equal(0, result.Report.Problems);
        }

        // Without it the Simple hooks cannot be applied; that is reported, not thrown.
        var without = await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, null, Verify: true), null, ct);
        Assert.Equal(2, without.Report.Problems);
        Assert.Contains(without.Report.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
    }

    [Fact]
    public async Task Takes_Oxide_Core_at_the_path_the_project_names()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder(withOxideCore: false);
        var oxideCore = CorpusGame.WriteOxideCore(_temp.Combine("oxide"));

        // The project's own relative path wins over the folder layout: the overlay answers for the path the engine asks for.
        var result = await Runner().RunAsync(new PatchRunRequest(ValidProject("Custom/Oxide.Core.dll"), folder, oxideCore, Verify: false), null, ct);

        Assert.All(result.Report.Hooks, hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
    }

    [Fact]
    public async Task A_missing_Oxide_Core_path_is_reported_and_does_not_throw()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder(withOxideCore: false);

        var result = await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, _temp.Combine("no", "Oxide.Core.dll"), Verify: false), null, ct);

        Assert.Equal(2, result.Report.Problems);
        Assert.Contains(result.Report.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
    }

    [Fact]
    public async Task Reports_progress_and_honours_cancellation()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var folder = GameFolder();
        var callbacks = 0;
        var progress = new RecordingProgress(_ =>
        {
            if (++callbacks == 1)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, null, Verify: true), progress, cts.Token));

        Assert.True(callbacks >= 1);
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_runs_nothing()
    {
        var folder = GameFolder();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var progress = new RecordingProgress();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, null, Verify: true), progress, cts.Token));

        Assert.Empty(progress.Reports);
    }

    [Fact]
    public async Task A_missing_game_folder_throws_DirectoryNotFoundException()
    {
        var request = new PatchRunRequest(ValidProject(), _temp.Combine("nowhere"), null, Verify: true);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await Runner().RunAsync(request, null, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(_temp.Combine("nowhere")));
    }

    [Fact]
    public async Task Writes_nothing_to_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var oxideCore = CorpusGame.WriteOxideCore(_temp.Combine("oxide"));
        var before = _temp.Snapshot();

        var result = await Runner().RunAsync(new PatchRunRequest(ValidProject(), folder, oxideCore, Verify: true), null, ct);

        // The run patched everything but wrote nothing: no file anywhere under the temp folder changed (no patched dll, no _Original copy, no new file), and none is reported as written.
        Assert.Empty(result.Report.WrittenFiles);
        Assert.All(result.Report.Hooks, hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
        Assert.Equal(before, _temp.Snapshot());
        Assert.False(File.Exists(System.IO.Path.Combine(folder, "Game_Original.dll")));
    }

    [Fact]
    public async Task Verify_off_does_not_run_ILVerify()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var project = CorpusGame.Project(null, CorpusGame.InvalidModify("PopFromNothing", CorpusGame.Update));
        var progress = new RecordingProgress();

        var result = await Runner().RunAsync(new PatchRunRequest(project, folder, null, Verify: false), progress, ct);

        // The invalid IL is written as it is, and no verification stage ran.
        Assert.Equal(HookOutcome.Applied, Assert.Single(result.Report.Hooks).Outcome);
        Assert.Equal(0, result.Report.Problems);
        Assert.DoesNotContain(progress.Reports, p => p.Stage == PatchEngine.VerifyingStage);
        Assert.DoesNotContain(result.Report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierRejectedMethod);
    }

    [Fact]
    public async Task Verify_on_rolls_back_a_method_that_fails_verification()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var project = CorpusGame.Project(
            null,
            CorpusGame.InvalidModify("PopFromNothing", CorpusGame.Update),
            CorpusGame.Simple("OnHeal", CorpusGame.Heal, index: 1));

        var result = await Runner().RunAsync(new PatchRunRequest(project, folder, null, Verify: true), null, ct);

        var failed = Assert.Single(result.Report.Hooks, hook => hook.Outcome == HookOutcome.Failed);
        Assert.Equal("PopFromNothing", failed.Name);
        Assert.StartsWith("This hook makes ", failed.Reason, StringComparison.Ordinal);
        Assert.Equal(1, result.Report.Problems);
        Assert.Contains(result.Report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierRejectedMethod);
    }

    [Fact]
    public async Task Runs_the_real_Rust_project_and_reports_7_failed_hooks()
    {
        var ct = TestContext.Current.CancellationToken;
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var (project, _) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(opj, ct));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);

        var result = await Runner().RunAsync(new PatchRunRequest(resolved, managed, patched, Verify: true), null, ct);

        // The numbers the Core real-data tests pin: 867 hooks, 7 of them not applied (6 Modify and 1 Simple, on the 4 methods ILVerify rejects).
        Assert.Equal(867, result.Report.Hooks.Length);
        Assert.Equal(7, result.Report.Hooks.Count(hook => hook.Outcome != HookOutcome.Applied));
        Assert.Equal(7, result.Report.Problems);
        TestContext.Current.TestOutputHelper?.WriteLine($"Patched and verified the real Rust project in {result.Elapsed.TotalSeconds:F1} s: {result.Report.Hooks.Length} hooks, {result.Report.Hooks.Count(hook => hook.Outcome != HookOutcome.Applied)} not applied, {result.Report.Problems} problems.");
    }

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs on the reporting thread at once (no synchronisation context), so a test can react to a report.
    /// </summary>
    private sealed class RecordingProgress(Action<PatchProgress>? onReport = null) : IProgress<PatchProgress>
    {
        private readonly Lock _gate = new();
        private readonly List<PatchProgress> _reports = [];

        public IReadOnlyList<PatchProgress> Reports
        {
            get
            {
                lock (_gate)
                {
                    return [.. _reports];
                }
            }
        }

        public void Report(PatchProgress value)
        {
            lock (_gate)
            {
                _reports.Add(value);
            }

            onReport?.Invoke(value);
        }
    }
}
