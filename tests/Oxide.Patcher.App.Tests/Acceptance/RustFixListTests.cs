using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.App.Acceptance;

/// <summary>
/// Fixes the seven hooks of the real Rust project that ILVerify rejects, with the view-models only; the exported legacy file is the corrected <c>Rust.fixed.opj</c>.
/// </summary>
public sealed class RustFixListTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";

    // The five Modify hooks of VehicleEngineController`1 that pass an unboxed TOwner: what each returns, and its argument string (README, fix 1).
    private static readonly (string Name, ReturnBehavior Returns, string Arguments)[] _vehicleHooks =
    [
        ("OnEngineStart", ReturnBehavior.ExitWhenValidType, "this.owner, a0"),
        ("OnEngineStarted", ReturnBehavior.Continue, "this.owner, a0"),
        ("OnEngineStop", ReturnBehavior.ExitWhenValidType, "this.owner"),
        ("OnEngineStopped", ReturnBehavior.Continue, "this.owner"),
        ("OnEngineStartFinished", ReturnBehavior.Continue, "this.owner"),
    ];

    // In ordinal order, the order the test sorts what it finds in (OnEngineStartFinished sorts before OnEngineStarted).
    private static readonly string[] _expectedFailures =
    [
        "OnEngineStart",
        "OnEngineStartFinished",
        "OnEngineStarted",
        "OnEngineStop",
        "OnEngineStopped",
        "OnWireClear",
        "OnWireClear [patch]",
    ];

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Applying_the_fix_list_through_the_view_models_removes_all_7_failures()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var fixedFile = Variable("OXIDE_TEST_RUST_FIXED");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
        Assert.SkipUnless(File.Exists(opj), opj + " does not exist");
        Assert.SkipUnless(File.Exists(fixedFile), fixedFile + " does not exist");
        var coreFile = Path.Combine(patched, _coreName);
        Assert.SkipUnless(File.Exists(coreFile), coreFile + " does not exist");

        // The real inputs are only read. The project is a temp copy, alone in its folder, so a stray write next to it shows; the game folder is a temp copy of the vanilla
        // Managed folder with the Oxide.Core.dll of the patched folder in a sub folder, which the project's relative path points at.
        var inputBytes = await File.ReadAllBytesAsync(opj, Token);
        var original = _temp.Combine("original", "Rust.opj");
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.Copy(opj, original);
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(managed))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        Directory.CreateDirectory(Path.Combine(game, "lib"));
        File.Copy(coreFile, Path.Combine(game, "lib", _coreName));

        var session = await ProjectSession.OpenAsync(original, Token);

        // Rust.fixed.opj, which the export is compared with at the end, keeps the categories of the clones as they are in the file.
        Assert.True(session.Undo());
        Assert.True(session.OpenedAsLayerOnly);
        var dialogs = new FakeDialogService();
        var picker = new FakeFilePickerService();
        using var editor = new EditorViewModel(session, dialogs, picker, new FakeWindowService(), new FakeGameAssemblyService(), new PatchRunner(NullLogger<PatchEngine>.Instance));
        var edits = 0;
        session.Changed += (_, change) => edits += change.Kind == SessionChangeKind.Edit ? 1 : 0;

        // ---- 1. Settings: the game folder, and Oxide.Core relative to it (one edit, one undo step).
        editor.Settings.GameFolder = game;
        editor.Settings.OxideCorePath = Path.Combine("lib", _coreName);
        Assert.True(editor.Settings.Commit(), editor.Settings.OxideCorePathError ?? editor.Settings.GameFolderError);
        Assert.Equal(game, session.Project.TargetDirectory);
        Assert.Equal(Path.Combine("lib", _coreName), session.Project.OxideCorePath);
        Assert.Null(editor.PatchRun.DisabledReason);
        Assert.Equal(1, edits);
        var baseline = session.Project;

        // ---- 2. Baseline: Verify on, exactly the 7 hooks of the README fail.
        Assert.True(editor.Session.Project.VerifyWhenPatching);
        await RunAsync(editor);
        Assert.Equal(_expectedFailures, editor.PatchRun.FailedHooks.Select(static row => row.HookName).Order(StringComparer.Ordinal));
        Assert.All(editor.PatchRun.FailedHooks, static row => Assert.Equal(HookOutcome.Failed, row.Outcome));
        Assert.Equal(7, editor.PatchRun.Problems);
        var baselineWarnings = editor.PatchRun.Warnings;
        Log($"Baseline: {editor.PatchRun.FailedHooks.Count} failed hooks, {editor.PatchRun.Problems} problems, {baselineWarnings} warnings, {editor.PatchRun.Elapsed!.Value.TotalSeconds:F1} s.");

        // ---- 3. The fixes, through the editors of the tabs.
        // Fix 1: the five Modify hooks of VehicleEngineController`1 become Simple hooks (the prompt answers what the hook returns and that the argument string is used), then
        // the argument string is typed into the Simple editor and committed.
        foreach (var (name, returns, arguments) in _vehicleHooks)
        {
            var id = Find(session, "VehicleEngineController`1", name).Id;
            var modify = Editor<ModifyHookEditorViewModel>(editor, id);
            dialogs.ConvertScript = dialog =>
            {
                Assert.Equal(name, dialog.HookName);
                dialog.ReturnBehavior = returns;
                dialog.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
            };
            await modify.ConvertCommand.ExecuteAsync(null);
            Assert.True(modify.IsDetached);

            var simple = Editor<SimpleHookEditorViewModel>(editor, id);
            Assert.Equal(returns, simple.ReturnBehavior);
            Assert.Equal(ArgumentBehavior.UseArgumentString, simple.ArgumentBehavior);
            simple.ArgumentString = arguments;
            Assert.True(simple.Commit(), string.Join("; ", simple.ValidationErrors));
        }

        Assert.Equal(5, dialogs.ConvertPrompts.Count);

        // Fix 2: OnWireClear [patch]: both ldelem_ref become ldelem_any with the IOSlot type, and the last stloc_1 becomes stloc_2 (three edits, one commit each).
        var wirePatch = Editor<ModifyHookEditorViewModel>(editor, Find(session, "WireTool", "OnWireClear [patch]").Id);
        foreach (var index in new[] { 5, 10 })
        {
            var row = wirePatch.Instructions[index];
            Assert.Equal("ldelem_ref", row.OpCode);
            row.OpCode = "ldelem_any";
            row.OpType = OpType.Type;
            row.Operand = "Assembly-CSharp|IOEntity/IOSlot";
            Assert.True(wirePatch.Commit(), string.Join("; ", wirePatch.ValidationErrors));
        }

        var store = wirePatch.Instructions[25];
        Assert.Equal("stloc_1", store.OpCode);
        store.OpCode = "stloc_2";
        Assert.True(wirePatch.Commit(), string.Join("; ", wirePatch.ValidationErrors));

        // The Simple hook of the same method reads the entity from the new local.
        var wire = Editor<SimpleHookEditorViewModel>(editor, Find(session, "WireTool", "OnWireClear").Id);
        Assert.Equal("a1, l0, a2, l1, a3", wire.ArgumentString);
        wire.ArgumentString = "a1, l0, a2, l2, a3";
        Assert.True(wire.Commit(), string.Join("; ", wire.ValidationErrors));

        // 1 (settings) + 5 conversions + 5 argument strings + 3 instruction edits + OnWireClear. The two demo recording hooks, which read RecordFilename,
        // need no edit: the engine picks the property they may access over the protected field of the same name.
        const int FixEdits = 14;
        Assert.Equal(1 + FixEdits, edits);
        Assert.True(editor.IsDirty);
        Assert.DoesNotContain(
            editor.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks),
            static hook => hook is ModifyHook && hook.TypeName == "VehicleEngineController`1");
        var fixedProject = session.Project;

        // ---- 4. After the fixes nothing fails. (The warnings are not pinned: on the Steam build 27466794 they were 20 before and 19 after.)
        await RunAsync(editor);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(0, editor.PatchRun.Problems);
        Log($"Fixed: {editor.PatchRun.FailedHooks.Count} failed hooks, {editor.PatchRun.Problems} problems, {editor.PatchRun.Warnings} warnings, {editor.PatchRun.Elapsed!.Value.TotalSeconds:F1} s.");

        // ---- 5. Undo the whole fix list: the project is the baseline again, by value, and so is the run.
        for (var i = 0; i < FixEdits; i++)
        {
            Assert.True(editor.UndoCommand.CanExecute(null), $"Undo {i + 1} of {FixEdits} is not available.");
            editor.UndoCommand.Execute(null);
        }

        Assert.Equal(baseline, session.Project);
        Assert.True(session.CanUndo);
        Assert.True(session.CanRedo);
        await RunAsync(editor);
        Assert.Equal(_expectedFailures, editor.PatchRun.FailedHooks.Select(static row => row.HookName).Order(StringComparer.Ordinal));
        Assert.Equal(7, editor.PatchRun.Problems);

        // ---- 6. Redo it all: the fixed project again, by value, and no failures.
        for (var i = 0; i < FixEdits; i++)
        {
            Assert.True(editor.RedoCommand.CanExecute(null), $"Redo {i + 1} of {FixEdits} is not available.");
            editor.RedoCommand.Execute(null);
        }

        Assert.Equal(fixedProject, session.Project);
        Assert.False(session.CanRedo);
        await RunAsync(editor);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(0, editor.PatchRun.Problems);

        // ---- 7. Save: the project was opened from a bare legacy .opj, so Save asks for a new .opproj. The picker is cancelled, and nothing is written anywhere.
        await editor.SaveCommand.ExecuteAsync(null);
        var save = Assert.Single(picker.Calls);
        Assert.Equal("save", save.Kind);
        Assert.EndsWith(".opproj", save.SuggestedName, StringComparison.Ordinal);
        Assert.Null(editor.Error);
        Assert.True(session.OpenedAsLayerOnly);
        Assert.True(editor.IsDirty);
        Assert.Equal(original, session.FilePath);
        Assert.Empty(dialogs.Confirmations);

        // ---- 8. Export as legacy v1 through the editor's command and the real writer.
        var exported = _temp.Combine("exported", "Rust.exported.opj");
        picker.Answer(exported);
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        Assert.Equal("Exported Rust.exported.opj", editor.Notice);
        Assert.Equal(2, picker.Calls.Count);
        Assert.Equal("Export as legacy .opj", picker.Calls[1].Title);
        Assert.True(File.Exists(exported));

        // Compared by value, not by byte: the exported file holds the temp game folder, and Rust.fixed.opj was not written by the legacy writer.
        // Both files are read with the Core v1 reader and must be equal in everything but the game folder.
        var (actual, actualDiagnostics) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(exported, Token));
        var (expected, expectedDiagnostics) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(fixedFile, Token));
        Assert.NotNull(actual);
        Assert.NotNull(expected);
        Assert.DoesNotContain(actualDiagnostics, static d => d.Severity == Oxide.Patcher.Diagnostics.Severity.Error);
        Assert.Equal(expectedDiagnostics.Length, actualDiagnostics.Length);
        Assert.Equal(game, actual.TargetDirectory);
        Assert.Equal(expected.OxideCorePath, actual.OxideCorePath);
        var normalised = actual with { TargetDirectory = expected.TargetDirectory };
        var expectedHooks = expected.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).ToList();
        var actualHooks = normalised.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).ToList();
        Assert.Equal(expectedHooks.Count, actualHooks.Count);
        for (var i = 0; i < expectedHooks.Count; i++)
        {
            Assert.True(expectedHooks[i].Equals(actualHooks[i]), $"Hook {i} ({expectedHooks[i].Name}) of the export differs from Rust.fixed.opj.");
        }

        Assert.Equal(expected, normalised);

        // ---- 9. Nothing was written over the original: the temp copy is byte-identical to the real input, and alone in its folder (no .bak, no .opproj, no layer file).
        Assert.Equal(inputBytes, await File.ReadAllBytesAsync(original, Token));
        Assert.Equal(SHA256.HashData(inputBytes), SHA256.HashData(await File.ReadAllBytesAsync(opj, Token)));
        Assert.Equal([original], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(original)!));
        Assert.Equal([exported], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(exported)!));
    }

    /// <summary>
    /// The first hook of the project with that type and unique name; throws when there is none or more than one.
    /// </summary>
    private static HookDefinition Find(ProjectSession session, string typeName, string name) =>
        session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.TypeName == typeName && hook.Name == name);

    /// <summary>
    /// Opens (or fronts) the tab of the hook and returns its editor, as the hook list or a failed row of the patch run does.
    /// </summary>
    private static T Editor<T>(EditorViewModel editor, HookId id)
        where T : HookEditorViewModel
    {
        editor.OpenHookCommand.Execute(id);
        var tab = Assert.Single(editor.Tabs, tab => tab.HookId == id);
        Assert.Same(tab, editor.SelectedTab);

        return Assert.IsType<T>(tab.Content);
    }

    /// <summary>
    /// Runs the patch as a dry run, so nothing is written, and waits for it; the results are current when it returns.
    /// </summary>
    private static async Task RunAsync(EditorViewModel editor)
    {
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.Null(editor.PatchRun.ErrorMessage);
    }

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }
}
