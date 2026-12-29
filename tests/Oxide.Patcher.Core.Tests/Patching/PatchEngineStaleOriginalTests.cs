using System.Security.Cryptography;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

/// <summary>
/// A newer game build beside an old <c>X_Original.dll</c>: when the engine warns (<c>OXP2202</c>, decided once the output is known), when it refuses to write
/// (<see cref="PatchOptions.RefuseStaleOriginals"/>), and that an existing pristine copy is never overwritten.
/// </summary>
public sealed class PatchEngineStaleOriginalTests
{
    private const string _gameDll = "Game.dll";
    private const string _gameOriginal = "Game_Original.dll";
    private const string _secondDll = "Second.dll";
    private const string _oldGame = "public class Holder { private int Secret; public void Run() { Secret++; } }";
    private const string _newGame = "public class Holder { private int Secret; public void Run() { Secret++; } public void Added() { } }";
    private const string _newerGame = "public class Holder { private int Secret; public void Run() { Secret++; } public void Added() { } public void AddedLater() { } }";
    private const string _oldSecond = "public class Other { public void Go() { } }";
    private const string _newSecond = "public class Other { public void Go() { } public void Added() { } }";

    private static readonly PatchOptions _refuse = new(RefuseStaleOriginals: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] Compiled(string file, string source) => Store((file, source)).Read(file);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static ResolvedProject HookProject() => Project(
        Manifest(_gameDll, [Simple(_gameDll, "Holder", Signature("Run"), "OnRun")]),
        Manifest(_secondDll, [Simple(_secondDll, "Other", Signature("Go"), "OnGo")]));

    private static ResolvedProject ModifierProject(params string[] fields) => Project(Manifest(
        _gameDll,
        modifiers: [Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public)],
        fields: fields.Select(name => Field(_gameDll, "Holder", name, "System.Runtime|System.Int32"))));

    private static Task<PatchReport> Run(ResolvedProject project, EngineStore store, PatchOptions options) =>
        Engine().PatchAsync(project, options, store, store, null, Token);

    private static void AssertUnchanged(Dictionary<string, byte[]> before, EngineStore store)
    {
        var after = store.Files();
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.All(before, file => Assert.Equal(file.Value, after[file.Key]));
    }

    /// <summary>
    /// Both assemblies patched once, then the game update replaced Game.dll with a newer vanilla build; the old pristine copy stayed.
    /// </summary>
    private static async Task<EngineStore> UpdatedAfterPatch()
    {
        var store = Store((_gameDll, _oldGame), (_secondDll, _oldSecond));
        await Run(HookProject(), store, _refuse);
        store.Seed(_gameDll, Compiled(_gameDll, _newGame));
        store.Writes.Clear();

        return store;
    }

    [Fact]
    public async Task A_re_patch_of_a_project_without_Oxide_calls_does_not_warn_because_the_file_is_this_runs_output()
    {
        var store = Store((_gameDll, _oldGame));

        await Run(ModifierProject(), store, _refuse);
        var output = store.Read(_gameDll);
        var second = await Run(ModifierProject(), store, _refuse);

        Assert.DoesNotContain(second.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Empty(second.StaleOriginals);
        Assert.False(second.WriteRefused);
        Assert.Equal([_gameDll], second.WrittenFiles);
        Assert.Equal(output, store.Read(_gameDll));
    }

    [Fact]
    public async Task A_changed_project_without_Oxide_calls_is_a_suspect_once_because_the_file_differs_from_this_runs_output()
    {
        var store = Store((_gameDll, _oldGame));
        await Run(ModifierProject(), store, _refuse);

        var changed = await Run(ModifierProject("Extra"), store, _refuse);

        Assert.True(changed.WriteRefused);
        Assert.Equal(_gameDll, Assert.Single(changed.StaleOriginals).AssemblyName);

        var allowed = await Run(ModifierProject("Extra"), store, _refuse with { AllowedStaleOriginals = changed.StaleOriginals });
        Assert.False(allowed.WriteRefused);
        Assert.Empty((await Run(ModifierProject("Extra"), store, _refuse)).StaleOriginals);
    }

    [Fact]
    public async Task By_default_a_newer_build_is_only_warned_about_and_listed_and_the_run_writes_as_before()
    {
        var store = await UpdatedAfterPatch();
        var current = store.Read(_gameDll);

        var report = await Run(HookProject(), store, new PatchOptions());

        var warning = Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal(_gameDll, warning.Assembly);
        Assert.Contains("If this is a newer game build", warning.Message, StringComparison.Ordinal);
        Assert.Equal([new StaleOriginal(_gameDll, _gameOriginal, Hash(current))], report.StaleOriginals);
        Assert.False(report.WriteRefused);
        Assert.Equal(0, report.Problems);
        Assert.Equal([_gameDll, _secondDll], report.WrittenFiles);
    }

    [Fact]
    public async Task With_the_option_a_newer_build_refuses_the_whole_commit_and_the_report_lists_it()
    {
        var store = await UpdatedAfterPatch();
        var before = store.Files();

        var report = await Run(HookProject(), store, _refuse);

        Assert.True(report.WriteRefused);
        Assert.Equal([new StaleOriginal(_gameDll, _gameOriginal, Hash(before[_gameDll]))], report.StaleOriginals);
        Assert.Empty(report.WrittenFiles);
        Assert.Empty(store.Writes);
        Assert.Empty(store.Deletes);
        AssertUnchanged(before, store);
        Assert.Equal(1, report.Problems);
        Assert.Equal(1, report.OtherProblems);
        var error = Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.StaleOriginalWriteRefused);
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Contains(_gameDll, error.Message, StringComparison.Ordinal);
        Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
    }

    [Fact]
    public async Task A_refused_commit_makes_no_pristine_copy_of_another_assembly_either()
    {
        // Second.dll was never patched: a run that writes would make its _Original copy.
        var store = Store((_gameDll, _newGame), (_secondDll, _oldSecond));
        store.Seed(_gameOriginal, Compiled(_gameDll, _oldGame));
        var before = store.Files();

        var report = await Run(HookProject(), store, _refuse);

        Assert.True(report.WriteRefused);
        AssertUnchanged(before, store);
        Assert.False(store.Exists("Second_Original.dll"));
    }

    [Fact]
    public async Task The_allowed_suspects_are_written_and_a_new_one_or_another_file_in_its_place_is_refused_again()
    {
        var store = await UpdatedAfterPatch();
        var shown = (await Run(HookProject(), store, _refuse)).StaleOriginals;
        var allowed = _refuse with { AllowedStaleOriginals = shown };

        // The second assembly is updated after the question: not allowed, so nothing is written, and the report lists both.
        store.Seed(_secondDll, Compiled(_secondDll, _newSecond));
        var before = store.Files();
        var second = await Run(HookProject(), store, allowed);
        Assert.True(second.WriteRefused);
        Assert.Equal([_gameDll, _secondDll], second.StaleOriginals.Select(static s => s.AssemblyName));
        var refused = Assert.Single(second.Diagnostics, static d => d.Code == DiagnosticCodes.StaleOriginalWriteRefused);
        Assert.Contains(_secondDll, refused.Message, StringComparison.Ordinal);
        AssertUnchanged(before, store);

        // The allowed file is replaced by yet another build: the permission was for the file that was shown.
        store.Seed(_secondDll, before["Second_Original.dll"]);
        store.Seed(_gameDll, Compiled(_gameDll, _newerGame));
        Assert.True((await Run(HookProject(), store, allowed)).WriteRefused);

        // Exactly what was shown: written, from the pristine copy.
        store.Seed(_gameDll, before[_gameDll]);
        var report = await Run(HookProject(), store, allowed);
        Assert.False(report.WriteRefused);
        Assert.Equal(0, report.Problems);
        Assert.Equal([_gameDll, _secondDll], report.WrittenFiles);
        Assert.DoesNotContain(store.Assembly(_gameDll).MainModule.GetType("Holder").Methods, static m => m.Name == "Added");

        // The warning does not advise to delete the pristine copy as if the newer file were still there.
        var warning = Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.DoesNotContain("If this is a newer game build, delete", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_warns_and_lists_but_is_never_refused()
    {
        var store = await UpdatedAfterPatch();
        var before = store.Files();

        var report = await Run(HookProject(), store, _refuse with { DryRun = true });

        Assert.False(report.WriteRefused);
        Assert.Equal(_gameDll, Assert.Single(report.StaleOriginals).AssemblyName);
        Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Equal(0, report.Problems);
        AssertUnchanged(before, store);
    }

    [Fact]
    public async Task The_current_build_restored_as_the_vanilla_file_is_no_suspect()
    {
        var store = await UpdatedAfterPatch();
        store.Seed(_gameDll, store.Read(_gameOriginal));

        var report = await Run(HookProject(), store, _refuse);

        Assert.False(report.WriteRefused);
        Assert.Empty(report.StaleOriginals);
    }

    [Fact]
    public async Task An_existing_pristine_copy_in_the_output_is_never_overwritten()
    {
        // The input has no pristine copies, so the run wants to make both; the output has one already (another run made it meanwhile).
        var input = Store((_gameDll, _oldGame), (_secondDll, _oldSecond));
        var output = new EngineStore();
        output.Seed("Second_Original.dll", [1, 2, 3]);

        var report = await Engine().PatchAsync(HookProject(), new PatchOptions(), input, output, null, Token);

        var error = Assert.Single(report.Diagnostics, static d => d.Code == DiagnosticCodes.OutputWriteFailed);
        Assert.Contains("Second_Original.dll", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, report.Problems);
        Assert.Empty(report.WrittenFiles);
        Assert.Empty(output.Writes);
        Assert.Equal([1, 2, 3], output.Read("Second_Original.dll"));
        Assert.Equal(["Second_Original.dll"], output.EnumerateFiles("*"));
    }
}
