using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// <see cref="DocsRunner"/>: the docs file it writes, how it counts hooks and problems, that the file is replaced atomically and that the game folder is only read.
/// Every test works in its own temp folder; the docs file goes to a folder of its own.
/// </summary>
public sealed class DocsRunnerTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private static DocsRunner Runner() => new(NullLogger<PatchEngine>.Instance);

    private string GameFolder(bool withOxideCore = true)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder, withOxideCore);

        return folder;
    }

    private string OutputFolder()
    {
        var folder = _temp.Combine("out");
        Directory.CreateDirectory(folder);

        return folder;
    }

    private static ResolvedProject TwoHooks() =>
        CorpusGame.Project(null, CorpusGame.Simple("OnUpdate", CorpusGame.Update), CorpusGame.Simple("OnHeal", CorpusGame.Heal));

    private static DocsRunRequest Request(ResolvedProject project, string game, string output, string? oxideCore = null) => new(project, game, oxideCore, output);

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static Dictionary<string, string> Hashes(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(folder, file), Hash);

    private static DocsData Read(string path) => DocsJson.Deserialize(File.ReadAllBytes(path)) ?? throw new InvalidOperationException("Not a docs file.");

    /// <summary>
    /// A generator that runs <paramref name="body"/> instead of documenting.
    /// </summary>
    private sealed class ScriptedGenerator(Func<CancellationToken, Task<DocsData>> body) : IDocsGenerator
    {
        public Task<DocsData> GenerateAsync(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, IProgress<PatchProgress>? progress, CancellationToken ct) => body(ct);
    }

    private static DocsRunner Scripted(Func<CancellationToken, Task<DocsData>> body) => new(NullLogger<PatchEngine>.Instance, _ => new ScriptedGenerator(body));

    [Fact]
    public async Task Docs_wait_for_a_run_on_the_same_game_folder_and_can_be_cancelled_meanwhile()
    {
        var game = GameFolder();
        var output = Path.Combine(OutputFolder(), "docs.json");
        var stages = new List<string>();
        var held = await GameFolderLock.EnterAsync(game, null, Token);

        using (var stop = new CancellationTokenSource())
        {
            var cancelled = Runner().RunAsync(Request(TwoHooks(), game, output), new Recorder(stages), stop.Token);
            Assert.False(cancelled.IsCompleted);
            Assert.Equal([GameFolderLock.WaitingStage], stages);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }

        var waiting = Runner().RunAsync(Request(TwoHooks(), game, output), null, Token);
        await Task.Delay(50, Token);
        Assert.False(File.Exists(output));
        held.Dispose();

        Assert.Equal(2, (await waiting).HookCount);
    }

    private sealed class Recorder(List<string> stages) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => stages.Add(value.Stage);
    }

    [Fact]
    public async Task Writes_a_docs_file_with_one_entry_per_hook()
    {
        var output = Path.Combine(OutputFolder(), "docs.json");

        var result = await Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token);

        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.Equal(2, result.HookCount);
        Assert.Equal(0, result.HooksWithErrors);
        Assert.Equal(0, result.Problems);
        var data = Read(output);
        Assert.Equal(["OnHeal", "OnUpdate"], data.Hooks.Select(static hook => hook.Name).Order(StringComparer.Ordinal));
        Assert.All(data.Hooks, static hook => Assert.Null(hook.Error));
        Assert.Equal(["docs.json"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(output)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_hook_that_cannot_be_applied_is_listed_with_its_error_and_the_run_goes_on()
    {
        var missing = new MethodSignature(MethodExposure.Public, "System.Void", "NoSuchMethod", []);
        var project = CorpusGame.Project(null, CorpusGame.Simple("OnUpdate", CorpusGame.Update), CorpusGame.Simple("OnMissing", missing));
        var output = Path.Combine(OutputFolder(), "docs.json");

        var result = await Runner().RunAsync(Request(project, GameFolder(), output), null, Token);

        Assert.Equal(2, result.HookCount);
        Assert.Equal(1, result.HooksWithErrors);
        Assert.True(result.Problems >= 1);
        var data = Read(output);
        Assert.Null(data.Hooks.Single(static hook => hook.Name == "OnUpdate").Error);
        Assert.Contains("NoSuchMethod", data.Hooks.Single(static hook => hook.Name == "OnMissing").Error);
    }

    [Fact]
    public async Task The_output_file_is_replaced_atomically_and_a_failed_run_leaves_an_existing_file_untouched()
    {
        var folder = OutputFolder();
        var output = Path.Combine(folder, "docs.json");
        await Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token);
        var first = File.ReadAllBytes(output);
        File.WriteAllText(output, "previous docs");
        var previous = File.ReadAllBytes(output);

        // A generator that fails midway: the document is never complete.
        var failing = Scripted(async ct =>
        {
            await Task.Yield();
            throw new InvalidOperationException("The generator broke.");
        });
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token));
        Assert.Equal("The generator broke.", failure.Message);
        Assert.Equal(previous, File.ReadAllBytes(output));
        Assert.Equal(["docs.json"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));

        // A good run replaces it with the whole document, whole at once.
        await Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token);
        Assert.Equal(first, File.ReadAllBytes(output));
        Assert.Equal(["docs.json"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_file_that_cannot_be_replaced_stays_as_it_was_and_no_temp_file_is_left()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file another program holds.");

        var folder = OutputFolder();
        var output = Path.Combine(folder, "docs.json");
        File.WriteAllText(output, "previous docs");
        var previous = File.ReadAllBytes(output);

        // Held open without sharing delete, like an editor or a sync client holding the file.
        using (new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token));
            Assert.Contains(output, failure.Message);
        }

        Assert.Equal(previous, File.ReadAllBytes(output));
        Assert.Equal(["docs.json"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_missing_output_folder_is_an_error_and_is_not_created()
    {
        var output = Path.Combine(_temp.Combine("not-there"), "docs.json");

        var failure = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token));

        Assert.Contains("not-there", failure.Message);
        Assert.False(Directory.Exists(_temp.Combine("not-there")));
    }

    [Fact]
    public async Task A_missing_game_folder_is_an_error_and_writes_nothing()
    {
        var output = Path.Combine(OutputFolder(), "docs.json");

        var failure = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Runner().RunAsync(Request(TwoHooks(), _temp.Combine("no-game"), output), null, Token));

        Assert.Contains("game folder", failure.Message);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task The_game_folder_is_never_written()
    {
        var game = GameFolder();
        var output = Path.Combine(OutputFolder(), "docs.json");
        var hashes = Hashes(game);
        var listing = Directory.EnumerateFileSystemEntries(game, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

        await Runner().RunAsync(Request(TwoHooks(), game, output), null, Token);

        Assert.Equal(hashes, Hashes(game));
        Assert.Equal(listing, Directory.EnumerateFileSystemEntries(game, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(Directory.EnumerateFiles(game), static file => file.Contains("_Original", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_leaves_no_file()
    {
        var folder = OutputFolder();
        var output = Path.Combine(folder, "docs.json");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, cancelled.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));

        // Cancelled while the generator works.
        using var source = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var waiting = Scripted(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);

            return new DocsData([]);
        });
        var run = waiting.RunAsync(Request(TwoHooks(), GameFolder(), output), null, source.Token);
        await started.Task;
        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task Cancelling_keeps_an_existing_file()
    {
        var folder = OutputFolder();
        var output = Path.Combine(folder, "docs.json");
        File.WriteAllText(output, "previous docs");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), null, cancelled.Token));

        Assert.Equal("previous docs", File.ReadAllText(output));
        Assert.Equal(["docs.json"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task The_output_is_deterministic()
    {
        var game = GameFolder();
        var folder = OutputFolder();
        var first = Path.Combine(folder, "a.json");
        var second = Path.Combine(folder, "b.json");

        await Runner().RunAsync(Request(TwoHooks(), game, first), null, Token);
        await Runner().RunAsync(Request(TwoHooks(), game, second), null, Token);

        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
        Assert.DoesNotContain((byte)'\r', File.ReadAllBytes(first));
    }

    [Fact]
    public async Task Oxide_Core_can_come_from_another_folder()
    {
        var game = GameFolder(withOxideCore: false);
        var core = CorpusGame.WriteOxideCore(_temp.Combine("core"));
        var output = Path.Combine(OutputFolder(), "docs.json");
        var seen = new List<bool>();
        var runner = new DocsRunner(NullLogger<PatchEngine>.Instance, _ => new InputProbe(seen));

        await runner.RunAsync(Request(TwoHooks(), game, output), null, Token);
        await runner.RunAsync(Request(TwoHooks(), game, output, core), null, Token);

        Assert.Equal([false, true], seen);
        Assert.False(File.Exists(Path.Combine(game, "Oxide.Core.dll")));
    }

    [Fact]
    public async Task Cancelling_after_the_document_is_made_writes_nothing()
    {
        var folder = OutputFolder();
        var output = Path.Combine(folder, "docs.json");
        using var source = new CancellationTokenSource();
        var runner = Scripted(async _ =>
        {
            await source.CancelAsync();

            return new DocsData([]);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request(TwoHooks(), GameFolder(), output), null, source.Token));

        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    /// <summary>
    /// A generator that records whether its input has Oxide.Core.
    /// </summary>
    private sealed class InputProbe(List<bool> seen) : IDocsGenerator
    {
        public Task<DocsData> GenerateAsync(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            seen.Add(input.Exists("Oxide.Core.dll"));

            return Task.FromResult(new DocsData([]));
        }
    }

    [Fact]
    public async Task Progress_is_reported()
    {
        var output = Path.Combine(OutputFolder(), "docs.json");
        var reports = new List<PatchProgress>();

        await Runner().RunAsync(Request(TwoHooks(), GameFolder(), output), new SynchronousProgress(reports.Add), Token);

        Assert.NotEmpty(reports);
    }

    [Fact]
    public async Task The_counts_come_from_the_generated_document_and_the_diagnostics()
    {
        var generated = new DocsData([new DocsHook { Name = "A" }, new DocsHook { Name = "B", Error = "broken" }, new DocsHook { Name = "C", Error = "worse" }]);
        var runner = new DocsRunner(NullLogger<PatchEngine>.Instance, _ => new CountingGenerator(generated));
        var output = Path.Combine(OutputFolder(), "docs.json");

        var result = await runner.RunAsync(Request(TwoHooks(), GameFolder(), output), null, Token);

        Assert.Equal(3, result.HookCount);
        Assert.Equal(2, result.HooksWithErrors);
        Assert.Equal(2, result.Problems);
        Assert.True(result.Elapsed >= TimeSpan.Zero);
    }

    private sealed class CountingGenerator(DocsData data) : IDocsGenerator
    {
        public Task<DocsData> GenerateAsync(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            diagnostics.Report(new Diagnostic("T1", Severity.Error, "one"));
            diagnostics.Report(new Diagnostic("T2", Severity.Warning, "warning"));
            diagnostics.Report(new Diagnostic("T3", Severity.Error, "two"));

            return Task.FromResult(data);
        }
    }

    private sealed class SynchronousProgress(Action<PatchProgress> report) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => report(value);
    }
}
