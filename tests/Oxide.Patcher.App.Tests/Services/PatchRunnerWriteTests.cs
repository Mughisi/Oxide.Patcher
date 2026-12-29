using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The write mode of <see cref="PatchRunner"/>: what reaches the game folder, and what never does. Every test works in its own temp folder.
/// </summary>
public sealed class PatchRunnerWriteTests : IDisposable
{
    private const string _otherAssembly = "Other.dll";
    private const string _otherType = "Other.Thing";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static PatchRunner Runner() => new(NullLogger<PatchEngine>.Instance);

    private string GameFolder(bool withOxideCore = true)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder, withOxideCore);

        return folder;
    }

    private static ResolvedProject UpdateProject() => CorpusGame.Project(null, CorpusGame.Simple("OnUpdate", CorpusGame.Update));

    private static PatchRunRequest InPlace(ResolvedProject project, string folder, string? oxideCore = null, bool verify = false) =>
        new(project, folder, oxideCore, verify, PatchWriteMode.InPlace);

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>
    /// The number of calls to <c>Interface.CallHook</c> in <paramref name="method"/> of the assembly file at <paramref name="path"/>.
    /// </summary>
    private static int CallHookCount(string path, string type, string method)
    {
        // Read from memory so the file is not held open.
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        using var assembly = AssemblyDefinition.ReadAssembly(stream);
        var body = assembly.MainModule.GetType(type).Methods.Single(m => m.Name == method).Body;

        return body.Instructions.Count(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "CallHook" });
    }

    /// <summary>
    /// Every file under <paramref name="folder"/> with its bytes' hash, to tell what changed.
    /// </summary>
    private static Dictionary<string, string> Hashes(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(folder, file), Hash);

    [Fact]
    public async Task Dry_run_writes_nothing_to_the_folder_and_reports_no_written_files()
    {
        var folder = GameFolder();
        var before = Hashes(folder);
        var snapshot = _temp.Snapshot();

        var result = await Runner().RunAsync(new PatchRunRequest(UpdateProject(), folder, null, Verify: true, PatchWriteMode.DryRun), null, TestContext.Current.CancellationToken);

        Assert.Equal(PatchWriteMode.DryRun, result.WriteMode);
        Assert.Null(result.OutputFolder);
        Assert.Empty(result.WrittenFiles);
        Assert.Equal(HookOutcome.Applied, Assert.Single(result.Report.Hooks).Outcome);
        Assert.Equal(before, Hashes(folder));
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.False(File.Exists(Path.Combine(folder, "Game_Original.dll")));
    }

    [Fact]
    public async Task Default_request_is_a_dry_run()
    {
        var folder = GameFolder();
        var request = new PatchRunRequest(UpdateProject(), folder, null, Verify: false);
        var before = Hashes(folder);

        var result = await Runner().RunAsync(request, null, TestContext.Current.CancellationToken);

        Assert.Equal(PatchWriteMode.DryRun, request.WriteMode);
        Assert.Equal(PatchWriteMode.DryRun, default(PatchWriteMode));
        Assert.Equal(PatchWriteMode.DryRun, result.WriteMode);
        Assert.Empty(result.WrittenFiles);
        Assert.Equal(before, Hashes(folder));
    }

    [Fact]
    public async Task In_place_writes_the_patched_assembly_and_a_pristine_Original_copy()
    {
        var folder = GameFolder();
        var game = Path.Combine(folder, CorpusGame.AssemblyFile);
        var input = File.ReadAllBytes(game);

        var result = await Runner().RunAsync(InPlace(UpdateProject(), folder, verify: true), null, TestContext.Current.CancellationToken);

        Assert.Equal(PatchWriteMode.InPlace, result.WriteMode);
        Assert.Equal(Path.GetFullPath(folder), Path.GetFullPath(result.OutputFolder!));
        Assert.Equal(HookOutcome.Applied, Assert.Single(result.Report.Hooks).Outcome);
        Assert.Equal(0, result.Report.Problems);
        Assert.Contains("Game_Original.dll", result.WrittenFiles);
        Assert.Contains(CorpusGame.AssemblyFile, result.WrittenFiles);
        Assert.Equal(result.Report.WrittenFiles, result.WrittenFiles);

        Assert.Equal(input, File.ReadAllBytes(Path.Combine(folder, "Game_Original.dll")));
        Assert.NotEqual(input, File.ReadAllBytes(game));
        Assert.Equal(1, CallHookCount(game, CorpusGame.TypeName, "Update"));
        Assert.Equal(0, CallHookCount(Path.Combine(folder, "Game_Original.dll"), CorpusGame.TypeName, "Update"));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_second_in_place_run_reads_the_Original_and_produces_identical_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var game = Path.Combine(folder, CorpusGame.AssemblyFile);

        await Runner().RunAsync(InPlace(UpdateProject(), folder), null, ct);
        var afterFirst = Hashes(folder);
        var second = await Runner().RunAsync(InPlace(UpdateProject(), folder), null, ct);
        var afterSecond = Hashes(folder);
        await Runner().RunAsync(InPlace(UpdateProject(), folder), null, ct);

        // R8: the same input (the _Original) gives the same bytes, and the hook is not injected twice.
        Assert.Equal(afterFirst, afterSecond);
        Assert.Equal(afterFirst, Hashes(folder));
        Assert.Equal(HookOutcome.Applied, Assert.Single(second.Report.Hooks).Outcome);
        Assert.Equal(0, second.Report.Problems);
        Assert.Equal(1, CallHookCount(game, CorpusGame.TypeName, "Update"));
        Assert.Contains(CorpusGame.AssemblyFile, second.WrittenFiles);
        Assert.DoesNotContain("Game_Original.dll", second.WrittenFiles);
    }

    [Fact]
    public async Task A_locked_target_ends_the_run_with_an_error_and_leaves_every_file_as_it_was()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Locking a file against replacement by a share mode is a Windows behaviour.");
        var folder = GameFolder();
        var oxideCore = File.ReadAllBytes(Path.Combine(folder, "Oxide.Core.dll"));
        File.WriteAllBytes(Path.Combine(folder, _otherAssembly), CorpusCompiler.Compile("namespace Other { public class Thing { public void Tick() { } } }", "Other", oxideCore));
        var project = TwoAssemblyProject();
        var before = Hashes(folder);

        PatchRunResult result;
        // The second assembly is held open the way a running server holds it: readable, but it cannot be replaced.
        using (new FileStream(Path.Combine(folder, _otherAssembly), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await Runner().RunAsync(InPlace(project, folder), null, TestContext.Current.CancellationToken);
        }

        var error = Assert.Single(result.Report.Diagnostics, d => d.Code == DiagnosticCodes.OutputWriteFailed);
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Contains(_otherAssembly, error.Message, StringComparison.Ordinal);
        Assert.True(result.Report.Problems > 0);

        // Game.dll (first in manifest order) was written and then taken back; the engine says so. Only the new pristine copies are still reported
        // as written, in write order: the patched assemblies are not.
        Assert.Contains("Took back Game.dll", error.Message, StringComparison.Ordinal);
        Assert.Equal(["Game_Original.dll", "Other_Original.dll"], result.WrittenFiles);

        // Every file that existed has its previous bytes.
        var after = Hashes(folder);
        foreach (var (file, hash) in before)
        {
            Assert.Equal(hash, after[file]);
        }

        // The only new files are the complete pristine copies (the engine keeps them, so none is half-written); no temporary file is left.
        var added = after.Keys.Except(before.Keys).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["Game_Original.dll", "Other_Original.dll"], added);
        Assert.All(added, file => Assert.EndsWith("_Original.dll", file, StringComparison.Ordinal));
        Assert.All(added, file => Assert.Equal(before[file.Replace("_Original", string.Empty, StringComparison.Ordinal)], after[file]));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Cancelling_before_the_write_leaves_the_folder_untouched()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var folder = GameFolder();
        var before = Hashes(folder);
        var snapshot = _temp.Snapshot();
        var progress = new ImmediateProgress(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Runner().RunAsync(InPlace(UpdateProject(), folder), progress, cts.Token));

        Assert.Equal(before, Hashes(folder));
        Assert.Equal(snapshot, _temp.Snapshot());
    }

    [Fact]
    public async Task A_missing_game_folder_still_throws_DirectoryNotFoundException()
    {
        var request = InPlace(UpdateProject(), _temp.Combine("nowhere"));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(async () => await Runner().RunAsync(request, null, TestContext.Current.CancellationToken));

        // A disk store creates its folder on the first write; the runner must not get that far.
        Assert.False(Directory.Exists(_temp.Combine("nowhere")));
    }

    [Fact]
    public async Task The_Oxide_Core_overlay_still_works_in_place()
    {
        var folder = GameFolder(withOxideCore: false);
        var oxideCore = CorpusGame.WriteOxideCore(_temp.Combine("oxide"));
        var oxideBefore = Hashes(_temp.Combine("oxide"));

        var result = await Runner().RunAsync(InPlace(UpdateProject(), folder, oxideCore, verify: true), null, TestContext.Current.CancellationToken);

        Assert.Equal(HookOutcome.Applied, Assert.Single(result.Report.Hooks).Outcome);
        Assert.Equal(0, result.Report.Problems);
        Assert.Equal(["Game.dll", "Game_Original.dll"], result.WrittenFiles.Order(StringComparer.Ordinal));

        // Nothing is written for Oxide.Core: not into the game folder, not into its own folder.
        Assert.Equal(["Game.dll", "Game_Original.dll", "System.Runtime.dll"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(oxideBefore, Hashes(_temp.Combine("oxide")));
    }

    /// <summary>
    /// A folder that was patched once and then updated: Game.dll is a newer vanilla build, Game_Original.dll is still the old one.
    /// </summary>
    private async Task<string> UpdatedGameFolder()
    {
        var folder = GameFolder();
        await Runner().RunAsync(InPlace(UpdateProject(), folder), null, TestContext.Current.CancellationToken);
        CorpusGame.WriteNewerBuild(folder);

        return folder;
    }

    [Fact]
    public async Task A_newer_vanilla_file_beside_an_old_Original_is_not_written_over_until_it_is_allowed()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = await UpdatedGameFolder();
        var game = Path.Combine(folder, CorpusGame.AssemblyFile);
        var before = Hashes(folder);
        var snapshot = _temp.Snapshot();

        // Not allowed: the folder is byte-identical, and the report names the file.
        var refused = await Runner().RunAsync(InPlace(UpdateProject(), folder), null, ct);

        Assert.True(refused.Report.WriteRefused);
        Assert.Empty(refused.WrittenFiles);
        var suspect = Assert.Single(refused.Report.StaleOriginals);
        Assert.Equal(CorpusGame.AssemblyFile, suspect.AssemblyName);
        Assert.Equal("Game_Original.dll", suspect.OriginalName);
        Assert.Equal(before[CorpusGame.AssemblyFile], suspect.CurrentHash);
        Assert.Equal(before, Hashes(folder));
        Assert.Equal(snapshot, _temp.Snapshot());

        // A dry run is never refused, and says it.
        var dry = await Runner().RunAsync(new PatchRunRequest(UpdateProject(), folder, null, Verify: false), null, ct);
        Assert.False(dry.Report.WriteRefused);
        Assert.Single(dry.Report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Equal(snapshot, _temp.Snapshot());

        // Allowed: written from the old pristine copy, which stays.
        var written = await Runner().RunAsync(InPlace(UpdateProject(), folder) with { AllowedStaleOriginals = refused.Report.StaleOriginals }, null, ct);

        Assert.False(written.Report.WriteRefused);
        Assert.Equal([CorpusGame.AssemblyFile], written.WrittenFiles);
        Assert.Equal(before["Game_Original.dll"], Hash(Path.Combine(folder, "Game_Original.dll")));
        Assert.Equal(1, CallHookCount(game, CorpusGame.TypeName, "Update"));

        // The file is this tool's output again: the next patch asks nothing.
        Assert.Empty((await Runner().RunAsync(InPlace(UpdateProject(), folder), null, ct)).Report.StaleOriginals);
    }

    [Fact]
    public async Task Two_runners_on_one_folder_take_turns_and_the_second_says_it_waits()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        using var go = new ManualResetEventSlim();
        var inFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDone = false;
        var first = Runner().RunAsync(
            InPlace(UpdateProject(), folder),
            new ImmediateProgress(_ =>
            {
                inFirst.TrySetResult();
                go.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }),
            ct);
        await inFirst.Task.WaitAsync(ct);

        var stages = new List<string>();
        var second = Runner().RunAsync(
            InPlace(UpdateProject(), folder + Path.DirectorySeparatorChar),
            new ImmediateProgress(report =>
            {
                if (report.Stage == PatchEngine.LoadingStage)
                {
                    Assert.True(Volatile.Read(ref firstDone), "The second run read the folder while the first one had it.");
                }

                stages.Add(report.Stage);
            }),
            ct);
        Assert.Equal([GameFolderLock.WaitingStage], stages);

        // A waiting run can be cancelled, and never reaches the folder.
        using (var stop = new CancellationTokenSource())
        {
            var third = Runner().RunAsync(InPlace(UpdateProject(), folder), null, stop.Token);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        }

        Assert.False(File.Exists(Path.Combine(folder, "Game_Original.dll")));
        Volatile.Write(ref firstDone, true);
        go.Set();
        await first;
        var result = await second;

        // The second read what the first wrote: it made no pristine copy of its own.
        Assert.Equal(0, result.Report.Problems);
        Assert.Equal([CorpusGame.AssemblyFile], result.WrittenFiles);
        Assert.Equal(1, CallHookCount(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusGame.TypeName, "Update"));
    }

    private static ResolvedProject TwoAssemblyProject()
    {
        var tick = new MethodSignature(MethodExposure.Public, "System.Void", "Tick", []);
        var hook = new SimpleHook(HookId.From(_otherAssembly, _otherType, tick, "OnTick"), "OnTick", "OnTick", null, null, _otherAssembly, _otherType, tick, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            ReturnBehavior = ReturnBehavior.Continue,
        };
        var manifests = new[]
        {
            new Manifest(CorpusGame.AssemblyFile, [CorpusGame.Simple("OnUpdate", CorpusGame.Update)], [], []),
            new Manifest(_otherAssembly, [hook], [], []),
        };

        return new LayerMerger().Merge(new Project("Test", "unused", null, [new Layer("base", LayerRole.Base, false, null, [.. manifests])]));
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs on the reporting thread at once, so a test can react to the first report.
    /// </summary>
    private sealed class ImmediateProgress(Action<PatchProgress> onReport) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => onReport(value);
    }
}
