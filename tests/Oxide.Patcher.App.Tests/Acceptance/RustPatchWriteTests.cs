using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Acceptance;

/// <summary>
/// The corrected Rust project (<c>Rust.fixed.opj</c>) patched, dry-run and documented through the view-models, into a temp copy of the vanilla Managed folder.
/// The real inputs are only read.
/// </summary>
public sealed class RustPatchWriteTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";
    private const string _gameAssembly = "Assembly-CSharp.dll";
    private const string _interfaceName = "Oxide.Core.Interface";
    private const int _hookCount = 867;
    private const int _docsEntryCount = 865;

    // The two hooks of the project a plugin never sees, so the docs generator leaves them out on purpose (the Initialize Oxide hook and InitLogging).
    private static readonly string[] _notDocumented = ["InitLogging", "InitOxide"];

    // All seven manifest assemblies are written and get an _Original copy on the first run: every hook, modifier and field applies.
    // Facepunch.UnityEngine.dll has no hooks (only a modifier and a new field) and is written like the others.
    private static readonly string[] _writtenAssemblies =
    [
        "Assembly-CSharp.dll",
        "Facepunch.Console.dll",
        "Facepunch.Network.dll",
        "Facepunch.Rcon.dll",
        "Facepunch.Sqlite.dll",
        "Facepunch.UnityEngine.dll",
        "Rust.Clans.Local.dll",
    ];

    // The two patched assemblies without a call into Oxide.Core: Facepunch.Sqlite.dll (its one Modify hook does not call Oxide) and Facepunch.UnityEngine.dll (no hooks).
    // A re-run finds its own output in them, so neither counts as a newer game build (no OXP2202, no question).
    private static readonly string[] _withoutOxideCall = ["Facepunch.Sqlite.dll", "Facepunch.UnityEngine.dll"];

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Patch_writes_the_real_Rust_project_into_a_temp_copy_of_the_game_folder()
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var setup = await SetUpAsync(inputs);
        var (editor, game) = (setup.Editor, setup.Game);
        var before = Hashes(game);

        // ---- 1. The first run writes, after one confirmation that names the folder.
        Assert.True(editor.Session.Project.VerifyWhenPatching);
        var clock = Stopwatch.StartNew();
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        clock.Stop();

        var report = setup.Runner.Results.Single().Report;
        AssertClean(editor, report);
        Assert.Contains(game, Assert.Single(setup.Dialogs.Confirmations).Message, StringComparison.Ordinal);
        Assert.Equal([game], setup.Assemblies.Invalidations);
        Log($"Write run: {clock.Elapsed.TotalSeconds:F1} s (engine {editor.PatchRun.Elapsed!.Value.TotalSeconds:F1} s), {report.Hooks.Length} hooks, {report.Modifiers.Length} modifiers, {report.Fields.Length} fields, {editor.PatchRun.Warnings} warnings.");

        // The expected set comes from the project's manifests and the report (nothing failed, so every manifest assembly is written); the list above pins what that is.
        var manifests = editor.Session.Resolved.Manifests.Select(static manifest => manifest.AssemblyName).ToArray();
        Assert.Equal(_writtenAssemblies, manifests);
        var originals = manifests.Select(Original).ToArray();
        Assert.True(editor.PatchRun.WroteFiles);
        Assert.Equal(PatchWriteMode.InPlace, editor.PatchRun.WriteMode);
        Assert.Equal([.. originals, .. manifests], editor.PatchRun.WrittenFiles);
        Assert.Equal(manifests.Length, editor.PatchRun.PatchedFileCount);
        Assert.Equal(Path.GetFullPath(game), editor.PatchRun.OutputFolder);
        Assert.Equal($"Wrote {manifests.Length} files to {Path.GetFullPath(game)} (originals kept as *_Original.dll)", editor.PatchRun.ResultSummary);
        Assert.All(editor.PatchRun.WrittenFiles, file => Assert.True(File.Exists(Path.Combine(game, file)), file));

        // Only the manifest assemblies changed and only their _Original copies are new: every other file of the game folder has its bytes, and no temporary file is left.
        var afterFirst = Hashes(game);
        Assert.Equal(originals.Order(StringComparer.Ordinal), afterFirst.Keys.Except(before.Keys).Order(StringComparer.Ordinal));
        Assert.Empty(before.Keys.Except(afterFirst.Keys));
        Assert.Equal(manifests.Order(StringComparer.Ordinal), before.Keys.Where(file => before[file] != afterFirst[file]).Order(StringComparer.Ordinal));
        foreach (var name in manifests)
        {
            var vanilla = await File.ReadAllBytesAsync(Path.Combine(inputs.Managed, name), Token);
            Assert.Equal(vanilla, await File.ReadAllBytesAsync(Path.Combine(game, Original(name)), Token));
            Assert.NotEqual(vanilla, await File.ReadAllBytesAsync(Path.Combine(game, name), Token));
            Assert.False(CallsOxide(Path.Combine(game, Original(name))), Original(name));
            Assert.Equal(!_withoutOxideCall.Contains(name), CallsOxide(Path.Combine(game, name)));
        }

        Assert.Contains(_gameAssembly, manifests);
        AssertLog(editor, report, "Mode: Patch");

        // ---- 2. The second run reads the _Original copies: the same bytes again (R8), nothing stacked, no second question, and only the patched assemblies are written.
        var firstWarnings = editor.PatchRun.Warnings;
        Assert.DoesNotContain(report.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        clock.Restart();
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        clock.Stop();

        Assert.Equal(2, setup.Runner.Results.Count);
        var second = setup.Runner.Results[1].Report;
        AssertClean(editor, second);
        Log($"Second run: {clock.Elapsed.TotalSeconds:F1} s (engine {editor.PatchRun.Elapsed!.Value.TotalSeconds:F1} s), {editor.PatchRun.Warnings} warnings.");
        Assert.Single(setup.Dialogs.Confirmations);
        Assert.True(editor.PatchRun.WroteFiles);
        Assert.Equal(manifests, editor.PatchRun.WrittenFiles);
        Assert.Equal(afterFirst, Hashes(game));
        AssertLog(editor, second, "Mode: Patch");

        // No new warning: every file in the folder is what the run produces, also the two without an Oxide call.
        Assert.DoesNotContain(second.Diagnostics, static d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Empty(second.StaleOriginals);
        Assert.Equal(firstWarnings, editor.PatchRun.Warnings);

        // ---- 3. A game update: another build of Assembly-CSharp.dll beside the old _Original. Declined, the folder is byte-identical; accepted, it is this run's output again.
        var updated = Path.Combine(game, _gameAssembly);
        using (var resolver = new DefaultAssemblyResolver())
        {
            resolver.AddSearchDirectory(game);
            using var module = ModuleDefinition.ReadModule(Path.Combine(game, Original(_gameAssembly)), new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
            module.Types.Add(new TypeDefinition("Update", "AddedByTheNewBuild", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object));
            module.Write(updated);
        }

        var afterUpdate = Hashes(game);
        setup.Dialogs.ConfirmAnswer = false;
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(2, setup.Dialogs.Confirmations.Count);
        Assert.StartsWith("Assembly-CSharp.dll has no Oxide calls", setup.Dialogs.Confirmations[1].Message, StringComparison.Ordinal);
        Assert.Equal(PatchRunState.Cancelled, editor.PatchRun.State);
        Assert.Equal(afterUpdate, Hashes(game));

        setup.Dialogs.ConfirmAnswer = true;
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(3, setup.Dialogs.Confirmations.Count);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.Equal(afterFirst, Hashes(game));

        Assert.Equal(sources, inputs.Snapshot());
    }

    [Fact]
    public async Task The_dry_run_of_the_same_project_leaves_the_temp_folder_untouched()
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var setup = await SetUpAsync(inputs);
        var editor = setup.Editor;
        var before = Hashes(_temp.Path);
        var snapshot = _temp.Snapshot();

        var clock = Stopwatch.StartNew();
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        clock.Stop();

        var report = Assert.Single(setup.Runner.Results).Report;
        AssertClean(editor, report);
        Log($"Verify run: {clock.Elapsed.TotalSeconds:F1} s.");
        Assert.Equal(PatchWriteMode.DryRun, editor.PatchRun.WriteMode);
        Assert.False(editor.PatchRun.WroteFiles);
        Assert.Empty(editor.PatchRun.WrittenFiles);
        Assert.Null(editor.PatchRun.OutputFolder);
        Assert.Equal("Verify done, nothing written", editor.PatchRun.ResultSummary);
        Assert.Empty(setup.Dialogs.Confirmations);
        Assert.Empty(setup.Assemblies.Invalidations);
        AssertLog(editor, report, "Verify (nothing is written)");

        Assert.Equal(before, Hashes(_temp.Path));
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.Equal(sources, inputs.Snapshot());
    }

    [Fact]
    public async Task Generate_docs_of_the_real_project_writes_a_docs_file_with_865_entries_and_leaves_the_game_folder_untouched()
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var setup = await SetUpAsync(inputs);
        var (editor, game) = (setup.Editor, setup.Game);
        var before = Hashes(game);
        var output = _temp.Combine("docs");
        Directory.CreateDirectory(output);
        var first = Path.Combine(output, "docs.json");
        var second = Path.Combine(output, "docs-again.json");

        setup.Picker.Answer(first);
        var clock = Stopwatch.StartNew();
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        clock.Stop();
        Assert.Null(editor.Error);

        var hooks = editor.Session.Resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook).ToList();
        Assert.Equal(_hookCount, hooks.Count);
        var data = DocsJson.Deserialize(await File.ReadAllBytesAsync(first, Token));
        Assert.NotNull(data);
        Assert.Equal(_docsEntryCount, data.Hooks.Length);
        var projectNames = hooks.Select(static hook => hook.Name).ToHashSet(StringComparer.Ordinal);
        var documentedNames = data.Hooks.Select(static hook => hook.Name!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(_hookCount, projectNames.Count);
        Assert.Equal(_docsEntryCount, documentedNames.Count);
        Assert.Equal(_notDocumented, projectNames.Except(documentedNames).Order(StringComparer.Ordinal));
        Assert.Empty(documentedNames.Except(projectNames));

        var withErrors = data.Hooks.Where(static hook => hook.Error is not null).ToList();
        Log($"Docs: {clock.Elapsed.TotalSeconds:F1} s, {data.Hooks.Length} hooks, {withErrors.Count} with errors, {new FileInfo(first).Length} bytes.");
        foreach (var hook in withErrors)
        {
            Log($"  docs error: {hook.Name}: {hook.Error}");
        }

        // Observed: every hook of the fixed project is documented without an error.
        Assert.Empty(withErrors);
        Assert.Equal($"Wrote docs.json: {_docsEntryCount} hooks, none with errors", editor.Notice);

        // The same project and game give the same bytes.
        setup.Picker.Answer(second);
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        Assert.Equal(await File.ReadAllBytesAsync(first, Token), await File.ReadAllBytesAsync(second, Token));
        Assert.Equal([second, first], Directory.EnumerateFileSystemEntries(output).Order(StringComparer.Ordinal));

        Assert.Equal(before, Hashes(game));
        Assert.DoesNotContain(Directory.EnumerateFiles(game), static file => file.Contains("_Original", StringComparison.Ordinal));
        Assert.Equal(sources, inputs.Snapshot());
    }

    /// <summary>
    /// The temp copy the tests work on: the game folder (the dlls of the vanilla Managed folder and the Oxide.Core.dll of the patched folder) and, alone in its own folder,
    /// a copy of the fixed project, opened in a session whose game folder is the temp copy.
    /// </summary>
    private async Task<Setup> SetUpAsync(Inputs inputs)
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(inputs.Managed, "*.dll"))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        File.Copy(inputs.OxideCore, Path.Combine(game, _coreName), overwrite: true);
        var project = _temp.Combine("project", "Rust.fixed.opj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.Copy(inputs.Fixed, project);

        var session = await ProjectSession.OpenAsync(project, Token);
        var dialogs = new FakeDialogService();
        var picker = new FakeFilePickerService();
        var assemblies = new FakeGameAssemblyService();
        var runner = new RecordingRunner(new PatchRunner(NullLogger<PatchEngine>.Instance));
        var editor = new EditorViewModel(session, dialogs, picker, new FakeWindowService(), assemblies, runner);
        editor.Settings.GameFolder = game;
        Assert.True(editor.Settings.Commit(), editor.Settings.GameFolderError);
        Assert.Equal(game, session.Project.TargetDirectory);
        Assert.Null(editor.PatchRun.DisabledReason);

        return new Setup(editor, game, dialogs, picker, assemblies, runner);
    }

    /// <summary>
    /// The run ended well through the view-model: completed, no problems, no failed rows, and every hook, modifier and field of the report applied.
    /// </summary>
    private static void AssertClean(EditorViewModel editor, PatchReport report)
    {
        Assert.Null(editor.PatchRun.ErrorMessage);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.Equal(0, editor.PatchRun.Problems);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(_hookCount, report.Hooks.Length);
        Assert.All(report.Hooks, static hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
        Assert.All(report.Modifiers, static modifier => Assert.Equal(HookOutcome.Applied, modifier.Outcome));
        Assert.All(report.Fields, static field => Assert.Equal(HookOutcome.Applied, field.Outcome));
    }

    /// <summary>
    /// The patch log: one hook line per hook of the report, in its order, and a <c>Written:</c> line per written file.
    /// </summary>
    private static void AssertLog(EditorViewModel editor, PatchReport report, string mode)
    {
        var lines = editor.PatchRun.Log.Split('\n');
        Assert.Contains(mode, lines);
        Assert.Contains("ILVerify: on", lines);
        var hookLines = lines.Where(static line => line.StartsWith("[applied] ", StringComparison.Ordinal)
            || line.StartsWith("[skipped] ", StringComparison.Ordinal) || line.StartsWith("[failed] ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(_hookCount, hookLines.Length);
        Assert.Equal(report.Hooks.Select(static hook => $"[applied] {hook.Name} ({hook.AssemblyName})"), hookLines);
        Assert.Equal(editor.PatchRun.WrittenFiles.Select(static file => "Written: " + file), lines.Where(static line => line.StartsWith("Written: ", StringComparison.Ordinal)));
        Assert.Contains(lines, static line => line.StartsWith($"{_hookCount} of {_hookCount} hooks applied, 0 skipped, 0 failed, ", StringComparison.Ordinal));
    }

    private static string Original(string assembly) => Path.GetFileNameWithoutExtension(assembly) + "_Original" + Path.GetExtension(assembly);

    /// <summary>
    /// True when the assembly file refers to a member of <c>Oxide.Core.Interface</c>, which only a patched assembly does.
    /// </summary>
    private static bool CallsOxide(string path)
    {
        // Read from memory so the file is not held open.
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        using var assembly = AssemblyDefinition.ReadAssembly(stream);

        return assembly.MainModule.GetMemberReferences().Any(static member => member.DeclaringType?.FullName == _interfaceName);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>
    /// Every file under <paramref name="folder"/> (relative path) with the hash of its bytes.
    /// </summary>
    private static SortedDictionary<string, string> Hashes(string folder) =>
        new(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(file => Path.GetRelativePath(folder, file), Hash), StringComparer.Ordinal);

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    /// <summary>
    /// The editor of one test with the fakes around it.
    /// </summary>
    private sealed record Setup(
        EditorViewModel Editor,
        string Game,
        FakeDialogService Dialogs,
        FakeFilePickerService Picker,
        FakeGameAssemblyService Assemblies,
        RecordingRunner Runner) : IDisposable
    {
        public void Dispose() => Editor.Dispose();
    }

    /// <summary>
    /// The real runner, keeping every result so a test can compare what the view-model shows with the engine's own report.
    /// </summary>
    private sealed class RecordingRunner(IPatchRunner inner) : IPatchRunner
    {
        public List<PatchRunResult> Results { get; } = [];

        public async Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            var result = await inner.RunAsync(request, progress, ct);
            Results.Add(result);

            return result;
        }
    }

    /// <summary>
    /// The real inputs, all read-only.
    /// </summary>
    private sealed record Inputs(string Managed, string Opj, string Patched, string Fixed)
    {
        public string OxideCore => Path.Combine(Patched, _coreName);

        /// <summary>
        /// Reads the variables; skips the calling test when one is unset or names nothing.
        /// </summary>
        public static Inputs FromEnvironment()
        {
            var inputs = new Inputs(
                Variable("OXIDE_TEST_RUST_MANAGED"),
                Variable("OXIDE_TEST_RUST_OPJ"),
                Variable("OXIDE_TEST_RUST_PATCHED"),
                Variable("OXIDE_TEST_RUST_FIXED"));
            Assert.SkipUnless(Directory.Exists(inputs.Managed), inputs.Managed + " does not exist");
            Assert.SkipUnless(File.Exists(inputs.Opj), inputs.Opj + " does not exist");
            Assert.SkipUnless(File.Exists(inputs.Fixed), inputs.Fixed + " does not exist");
            Assert.SkipUnless(File.Exists(inputs.OxideCore), inputs.OxideCore + " does not exist");

            return inputs;
        }

        /// <summary>
        /// Length, write time and hash of every file of the two game folders and the fixed project's folder, and of the original project file.
        /// Equal values before and after a test mean the sources were not touched.
        /// </summary>
        public string Snapshot()
        {
            var files = new[] { Managed, Patched, Path.GetDirectoryName(Path.GetFullPath(Fixed))! }
                .SelectMany(static folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                .Append(Opj)
                .Order(StringComparer.Ordinal);

            return string.Join('\n', files.Select(static file => $"{file}|{new FileInfo(file).Length}|{File.GetLastWriteTimeUtc(file):O}|{Hash(file)}"));
        }

        private static string Variable(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

            return value;
        }
    }
}
