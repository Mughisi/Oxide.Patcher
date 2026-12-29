using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Acceptance;

/// <summary>
/// Hooks of the real Rust project that sit behind another hook on their method: shown, moved, added to, ordered and exported through the view-models and the real services.
/// The real inputs are only read; everything written goes into a temporary folder.
/// </summary>
public sealed class RustChainTests : IDisposable
{
    private const string _gameAssembly = "Assembly-CSharp.dll";
    private const string _coreName = "Oxide.Core.dll";
    private const string _probeName = "OnLayerOrderProbe";
    private const string _overrideName = "OnLayerOverrideProbe";

    private static readonly TimeSpan _settleTimeout = TimeSpan.FromSeconds(120);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public Task Every_hook_behind_another_one_has_a_row_in_its_preview() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var rig = await OpenAsync(inputs);
        var editor = rig.Editor;
        var behind = Behind(editor.Session);
        Log($"{behind.Count} hooks come behind another hook of their method.");
        Assert.NotEmpty(behind);

        // ---- The first view with earlier hooks of the session, on the game's own assembly: nothing of it is read or cached yet.
        var first = behind.First(static hook => hook.AssemblyName == _gameAssembly);
        var clock = Stopwatch.StartNew();
        editor.OpenHookCommand.Execute(first.Id);
        var firstPane = ((HookEditorViewModel)editor.SelectedTab!.Content!).OriginalCode!;
        await NavigationRig.WaitForReadyAsync(firstPane);
        var ownCode = clock.ElapsedMilliseconds;
        await SettleAsync(firstPane);
        Log($"First view with earlier hooks ({first.Name}, {_gameAssembly}): {clock.ElapsedMilliseconds} ms, the game's own code after {ownCode} ms.");
        Assert.NotNull(firstPane.Preview);
        await CloseAsync(editor);

        clock.Restart();
        _ = await OpenHookTabAsync(editor, first);
        Log($"The same view again: {clock.ElapsedMilliseconds} ms.");
        await CloseAsync(editor);

        var before = editor.Session.Project;
        var problems = new List<string>();
        var slowest = (Name: string.Empty, Time: TimeSpan.Zero);
        foreach (var hook in behind)
        {
            clock.Restart();
            var pane = await OpenHookTabAsync(editor, hook);
            if (clock.Elapsed > slowest.Time)
            {
                slowest = (hook.Name, clock.Elapsed);
            }

            if (pane.Preview is not { } preview)
            {
                problems.Add($"{hook.Name}: no preview: {pane.Message ?? pane.VersionNote}");
            }
            else
            {
                if (preview.IsIncomplete)
                {
                    problems.Add($"{hook.Name}: the preview is incomplete");
                }

                if (pane.RowWithHooks(hook) is not { } row || row < 0 || row >= preview.Rows.Length || pane.ShownIndexOf(hook).Index != row)
                {
                    problems.Add($"{hook.Name}: no row: {pane.ShownIndexOf(hook).Reason}");
                }

                if (preview.Own is not { Outcome: HookOutcome.Applied })
                {
                    problems.Add($"{hook.Name}: the hook itself is {preview.Own?.Outcome}: {preview.Own?.Reason}");
                }

                foreach (var earlier in preview.Earlier.Where(static each => each.Outcome != HookOutcome.Applied))
                {
                    Log($"{hook.Name}: an earlier hook is {earlier.Outcome}: {earlier.Reason}");
                }
            }

            if (editor.Error is { } error)
            {
                problems.Add($"{hook.Name}: {error}");
            }

            await CloseAsync(editor);
        }

        Log($"Slowest of the {behind.Count} views: {slowest.Name}, {slowest.Time.TotalMilliseconds:F0} ms.");
        Assert.True(problems.Count == 0, $"{problems.Count} problems:\n{string.Join('\n', problems)}");
        Assert.Same(before, editor.Session.Project);
        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task Moving_a_hook_one_row_on_and_back_restores_the_project() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var rig = await OpenAsync(inputs);
        var editor = rig.Editor;
        var session = editor.Session;
        var behind = Behind(session);
        var start = session.Project;
        var problems = new List<string>();
        var restored = 0;
        var sideChosenAgain = 0;
        var notOffered = new List<string>();

        foreach (var hook in behind)
        {
            var pane = await OpenHookTabAsync(editor, hook);
            var where = ((HookEditorViewModel)editor.SelectedTab!.Content!).Where;
            if (pane.ShownIndexOf(hook).Index is not { } row)
            {
                problems.Add($"{hook.Name}: no row: {pane.ShownIndexOf(hook).Reason}");
                await CloseAsync(editor);
                continue;
            }

            // A hook that is moved by line can stand where no control puts one: in the middle of a statement, at the closing return, inside an earlier hook's code.
            var (position, side) = (where.PositionText, where.Side);
            var offered = !where.ShowsLine || IsAtAnOfferedPlace(pane, where, row);

            // One on and back with the arrows of the Where card; at the last place the other way round.
            var (on, back) = where.NextCommand.CanExecute(null) ? (where.NextCommand, where.PreviousCommand) : (where.PreviousCommand, where.NextCommand);
            on.Execute(null);
            await SettleAsync(pane);
            var there = HookEdits.Find(session.Project, hook.Id)!.Value.Hook;
            if (WhereViewModel.IndexOf(there) == WhereViewModel.IndexOf(hook))
            {
                problems.Add($"{hook.Name}: the arrow did not move it from {position}: {editor.Error}");
            }

            back.Execute(null);
            await SettleAsync(pane);

            // An arrow keeps the side only where the line it goes to has it: it is chosen again, as the user would.
            if (offered && side is { } was && where.PositionText == position && where.Side != was)
            {
                sideChosenAgain++;
                where.Side = was;
                await SettleAsync(pane);
            }

            if (session.Project.Equals(start))
            {
                restored++;
            }
            else if (offered)
            {
                var now = HookEdits.Find(session.Project, hook.Id)!.Value.Hook;
                problems.Add($"{hook.Name}: at {position} {side}, {Place(hook)} became {Place(there)} and then {Place(now)}");
            }
            else
            {
                notOffered.Add($"{hook.Name} ({HookEdits.KindOf(hook)}, {position}, {Place(hook)})");
            }

            // Whatever the hook is left as, undo takes it back: the next one starts from the same project.
            while (!session.Project.Equals(start) && session.Undo())
            {
            }

            if (!session.Project.Equals(start))
            {
                problems.Add($"{hook.Name}: undo does not restore the project");
                start = session.Project;
            }

            // An IL hook moves by a pick of a row as well.
            if (!where.ShowsLine)
            {
                var other = Enumerable.Range(0, pane.Il.Instructions.Length).Where(each => each != row).OrderBy(each => Math.Abs(each - row)).Select(pane.OfferForRow)
                    .First(static offer => offer.IsAvailable);
                await PickAsync(pane, other);
                Assert.NotEqual(start, session.Project);
                await PickAsync(pane, pane.OfferForRow(row));
                if (!session.Project.Equals(start))
                {
                    problems.Add($"{hook.Name}: picking row {other.Row} and then row {row} did not restore the project");
                    _ = session.Undo();
                    _ = session.Undo();
                    start = session.Project;
                }
            }

            await CloseAsync(editor);
        }

        Log($"Of {behind.Count} hooks behind another one, {restored} were back after one on and one back ({sideChosenAgain} of them once \"after\" was chosen again); {notOffered.Count} stand where no control puts a hook, and undo brought those back:");
        Log(string.Join('\n', notOffered));
        Assert.True(problems.Count == 0, $"{problems.Count} problems:\n{string.Join('\n', problems)}");
        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task A_hook_added_after_the_last_one_patches_verifies_and_is_in_the_legacy_export() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var rig = await OpenAsync(inputs);
        var editor = rig.Editor;
        var session = editor.Session;

        // ---- The baseline: the project as it is.
        Assert.True(session.Project.VerifyWhenPatching);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        var baseline = rig.Runner.Results[^1].Report;
        var problems = editor.PatchRun.Problems;
        Log($"Baseline dry run: {baseline.Hooks.Length} hooks, {problems} problems.");

        // ---- The two longest chains of the game's own assembly whose last hook is a Simple hook.
        var chains = Hooks(session)
            .Where(static hook => hook.AssemblyName == _gameAssembly)
            .GroupBy(MethodHooks.MethodOf)
            .Select(group => MethodHooks.Patched(session.Resolved, MethodKey.Of(group.First())))
            .Where(static chain => chain is [_, .., SimpleHook])
            .OrderByDescending(static chain => chain.Count)
            .ThenBy(static chain => chain[^1].Name, StringComparer.Ordinal)
            .Take(2)
            .ToList();
        Assert.Equal(2, chains.Count);

        // ---- One hook is added with the button of "Hooks on this method", the other from a row of the code, the last one that is offered.
        var added = new List<(SimpleHook Hook, HookDefinition After, MethodKey Method)>();
        for (var i = 0; i < chains.Count; i++)
        {
            var (chain, after) = (chains[i], chains[i][^1]);
            var key = MethodKey.Of(after);
            var pane = await OpenMethodTabAsync(editor, key);
            var known = Hooks(session).Select(static hook => hook.Id).ToHashSet();
            if (i == 0)
            {
                await pane.Chain!.AddCommand.ExecuteAsync(null);
            }
            else
            {
                var offer = Enumerable.Range(0, pane.Il.Instructions.Length).Reverse().Select(pane.OfferForRow).First(static each => each.IsAvailable);
                await PickAsync(pane, offer);
                await (editor.HookThisMethodCommand.ExecutionTask ?? Task.CompletedTask);
            }

            Assert.Null(editor.Error);
            var hook = Assert.IsType<SimpleHook>(Assert.Single(Hooks(session), each => !known.Contains(each.Id)));
            Log($"{key.TypeName}.{key.Signature.Name}: {chain.Count} hooks, added {hook.Name} at {Place(hook)}.");
            Assert.Equal(after.Name, hook.BaseHookName);
            Assert.Equal(MethodHooks.ChangesBody(session.Resolved, key) ? IndexBase.Modified : IndexBase.Original, hook.IndexBase);
            Assert.Equal(hook.Id, MethodHooks.LastApplied(session.Resolved, key)!.Id);
            added.Add((hook, after, key));
        }

        // ---- Patch with Verify: both are applied, and every other hook comes to what it came to before.
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.True(editor.PatchRun.WroteFiles);
        var report = rig.Runner.Results[^1].Report;
        Log($"Patch with the new hooks: {report.Hooks.Length} hooks, {editor.PatchRun.Problems} problems.");
        Assert.Equal(problems, editor.PatchRun.Problems);
        var names = added.Select(static each => each.Hook.Name).ToHashSet(StringComparer.Ordinal);
        Assert.All(names, name => Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks, hook => hook.Name == name).Outcome));
        Assert.Equal(Outcomes(baseline, names), Outcomes(report, names));
        foreach (var (hook, after, key) in added)
        {
            var calls = Calls(Path.Combine(rig.Game, _gameAssembly), key);
            Assert.Contains(hook.HookName, calls);
            Assert.Contains(after.HookName, calls);
        }

        // ---- The legacy export has both, with their places and the hooks they build on, and the file makes the same methods.
        var exported = _temp.Combine("exported", "Rust.opj");
        rig.Picker.Answer(exported);
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        var reread = await ProjectSession.OpenAsync(exported, Token);
        var service = rig.Previews;
        foreach (var (hook, after, key) in added)
        {
            var written = Assert.IsType<SimpleHook>(Assert.Single(Hooks(reread), each => each.Name == hook.Name));
            Assert.Equal((hook.HookName, hook.InjectionIndex, IndexBase.Modified, after.Name), (written.HookName, written.InjectionIndex, written.IndexBase, written.BaseHookName));
            var here = (await service.PreviewAsync(session, rig.Game, key, null, Token)).Preview!;
            var there = (await service.PreviewAsync(reread, rig.Game, key, null, Token)).Preview!;
            Assert.All(there.Earlier, static each => Assert.Equal(HookOutcome.Applied, each.Outcome));
            Assert.Equal(
                here.Rows.Select(static row => (row.Instruction.OpCode, row.Instruction.Operand)),
                there.Rows.Select(static row => (row.Instruction.OpCode, row.Instruction.Operand)));
        }

        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task Two_layer_files_in_either_order_patch_as_the_list_says() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var rig = await OpenAsync(inputs);
        var editor = rig.Editor;
        var session = editor.Session;
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        var baseline = rig.Runner.Results[^1].Report;
        var problems = editor.PatchRun.Problems;
        var applied = baseline.Hooks.Where(static each => each.Outcome == HookOutcome.Applied).Select(static each => each.Name).ToHashSet(StringComparer.Ordinal);

        // ---- Rust.opj becomes the first layer file of a project, and the user's own file is created behind it.
        var project = _temp.Combine("saved", "Rust.opproj");
        await session.SaveAsAsync(project, false, Token);
        rig.Picker.Answer(_temp.Combine("saved", "custom.opj"));
        var layers = editor.Settings.Layers!;
        await layers.CreateCommand.ExecuteAsync(null);
        Assert.Equal(["Rust.opj", "custom.opj"], layers.Rows.Select(static row => row.FileName));

        // Two hooks that are alone on their method, one of them at its start.
        var hooks = Hooks(session).ToList();
        var bases = hooks.Select(static hook => hook.BaseHookName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var alone = hooks
            .GroupBy(MethodHooks.MethodOf)
            .Where(static group => group.Count() == 1)
            .Select(static group => group.First())
            .OfType<SimpleHook>()
            .Where(hook => hook.AssemblyName == _gameAssembly && hook.BaseHookName is null && !hook.Disabled && !hook.Flagged && applied.Contains(hook.Name) && !bases.Contains(hook.Name))
            .OrderBy(static hook => hook.Name, StringComparer.Ordinal)
            .ToList();
        var atStart = alone.First(static hook => hook.InjectionIndex == 0);
        var overridden = alone.First(hook => hook.Id != atStart.Id);

        // ---- The user's file gets a hook of its own at the start of the one method, and an override of the other hook under another name.
        var probeMethod = MethodKey.Of(atStart);
        HookId probe = default;
        Assert.True(editor.ApplyEdit("Add", current =>
        {
            var (next, id) = HookEdits.AddToMethod(current, probeMethod, new NewHookPlace(0, IndexBase.Modified), atStart.MsilHash, null, 1);
            probe = id;

            return next;
        }));
        Assert.True(editor.ApplyEdit("Name", current => HookEdits.UpdateSimple(current, probe, hook => hook with { HookName = _probeName })));
        Assert.True(editor.ApplyEdit("Override", current => HookEdits.AddOverride(current, overridden.Id, 1)));
        Assert.True(editor.ApplyEdit("Rename", current => HookEdits.UpdateSimple(current, overridden.Id, hook => hook with { HookName = _overrideName })));
        Log($"Probe on {atStart.TypeName}.{atStart.Signature.Name} beside {atStart.HookName}; override of {overridden.HookName}.");

        // ---- As listed: Rust.opj first. The user's hook is applied second, in front of the other one, and the override wins.
        var first = await PatchAsync(rig, problems);
        Assert.Equal([_probeName, atStart.HookName], Calls(Path.Combine(rig.Game, _gameAssembly), probeMethod).Where(name => name == _probeName || name == atStart.HookName));
        var calls = Calls(Path.Combine(rig.Game, _gameAssembly), MethodKey.Of(overridden));
        Assert.Contains(_overrideName, calls);
        Assert.DoesNotContain(overridden.HookName, calls);

        // ---- The other order: the hook of Rust.opj is applied second, and its version of the overridden hook wins.
        layers.MoveUpCommand.Execute(layers.Rows[1]);
        Assert.Equal(["custom.opj", "Rust.opj"], layers.Rows.Select(static row => row.FileName));
        var second = await PatchAsync(rig, problems);
        Assert.Equal([atStart.HookName, _probeName], Calls(Path.Combine(rig.Game, _gameAssembly), probeMethod).Where(name => name == _probeName || name == atStart.HookName));
        calls = Calls(Path.Combine(rig.Game, _gameAssembly), MethodKey.Of(overridden));
        Assert.Contains(overridden.HookName, calls);
        Assert.DoesNotContain(_overrideName, calls);

        // Everything else comes to the same in both orders, and to what it came to before the second file.
        var own = new HashSet<string>(StringComparer.Ordinal) { overridden.Name, HookEdits.Find(session.Project, probe)!.Value.Hook.Name };
        Assert.Equal(Outcomes(baseline, own), Outcomes(first, own));
        Assert.Equal(Outcomes(baseline, own), Outcomes(second, own));

        // ---- The order is what is saved and read back.
        await session.SaveAsync(Token);
        var reread = await ProjectSession.OpenAsync(project, Token);
        Assert.Equal(["custom.opj", "Rust.opj"], reread.LayerFileNames);
        Assert.Equal(session.Resolved.Manifests.SelectMany(static each => each.Hooks).Select(static each => each.Hook.Id), reread.Resolved.Manifests.SelectMany(static each => each.Hooks).Select(static each => each.Hook.Id));
        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task The_export_of_the_unedited_project_is_byte_identical() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var rig = await OpenAsync(inputs, setGameFolder: false);
        var editor = rig.Editor;
        var session = editor.Session;

        // Opening gives the clones the category of their first hook, as one change. The file as it is, is that change undone.
        Assert.True(session.Undo());
        var asRead = session.Project;
        SetGameFolder(editor, rig.Game);
        var withGame = session.Project;

        // Looking at the hooks behind others, with the earlier hooks shown, in both versions of the code.
        var behind = Behind(session);
        foreach (var hook in behind)
        {
            var pane = await OpenHookTabAsync(editor, hook);
            Assert.NotNull(pane.Preview);
            pane.Version = CodeVersion.Original;
            pane.Version = CodeVersion.WithHooks;
            await CloseAsync(editor);
        }

        Log($"{behind.Count} hooks looked at with their earlier hooks.");
        Assert.Same(withGame, session.Project);

        // The game folder was set for the test: taken back, the project is the one that was read.
        Assert.True(session.Undo());
        Assert.Same(asRead, session.Project);
        var exported = _temp.Combine("exported", "Rust.opj");
        rig.Picker.Answer(exported);
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        var input = await File.ReadAllBytesAsync(inputs.Opj, Token);
        var output = await File.ReadAllBytesAsync(exported, Token);
        Assert.True(input.AsSpan().SequenceEqual(output), $"The export ({output.Length} bytes) differs from the input ({input.Length} bytes) at byte {input.AsSpan().CommonPrefixLength(output)}.");
        Assert.Equal(sources, inputs.Snapshot());
    });

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static IEnumerable<HookDefinition> Hooks(ProjectSession session) =>
        session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook);

    // The hooks with at least one hook of their method applied before them.
    private static List<HookDefinition> Behind(ProjectSession session) =>
        [.. Hooks(session).Where(hook => MethodHooks.Patched(MethodHooks.ResolvedWith(session, hook.Id), MethodKey.Of(hook)).FindIndex(each => each.Id == hook.Id) > 0)];

    private static string Place(HookDefinition hook) => string.Create(CultureInfo.InvariantCulture, $"#{WhereViewModel.IndexOf(hook)} {WhereViewModel.BaseOf(hook)}");

    // Whether the controls put a hook where this one is: right before the statement of its line, or right after it.
    private static bool IsAtAnOfferedPlace(MethodCodeViewModel pane, WhereViewModel where, int row)
    {
        var line = Enumerable.Range(1, pane.LineCount).FirstOrDefault(each => where.PositionText == string.Create(CultureInfo.InvariantCulture, $"line {each}"));
        var statement = line > 0 ? pane.Decompiled!.StatementAtLine(line) : null;

        return where.Side switch
        {
            InsertSide.Before => statement?.EntryInstruction == row && pane.WhyInside(row) is null,
            InsertSide.After => statement?.AfterInstruction == row,
            _ => false,
        };
    }

    private static async Task<MethodCodeViewModel> OpenHookTabAsync(EditorViewModel editor, HookDefinition hook)
    {
        editor.OpenHookCommand.Execute(hook.Id);
        var content = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.Equal(hook.Id, content.Id);
        var pane = content.OriginalCode!;
        await SettleAsync(pane);

        return pane;
    }

    private static async Task<MethodCodeViewModel> OpenMethodTabAsync(EditorViewModel editor, MethodKey key)
    {
        editor.OpenMethodCommand.Execute(key);
        var pane = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await SettleAsync(pane);

        return pane;
    }

    private static async Task SettleAsync(MethodCodeViewModel pane)
    {
        await NavigationRig.WaitForReadyAsync(pane);
        await pane.PreviewWork.WaitAsync(_settleTimeout, Token);
        await pane.WeaveWork.WaitAsync(_settleTimeout, Token);
    }

    private static Task CloseAsync(EditorViewModel editor) => editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);

    private static async Task PickAsync(MethodCodeViewModel pane, PickOffer offer)
    {
        await pane.PickCommand.ExecuteAsync(offer);
        await SettleAsync(pane);
    }

    private static async Task<PatchReport> PatchAsync(Rig rig, int problems)
    {
        await rig.Editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, rig.Editor.PatchRun.State);
        Assert.True(rig.Editor.PatchRun.WroteFiles);
        Assert.Equal(problems, rig.Editor.PatchRun.Problems);

        return rig.Runner.Results[^1].Report;
    }

    // The outcomes by name, without those of the given hooks, whatever the order they were applied in.
    private static IEnumerable<(string Name, HookOutcome Outcome)> Outcomes(PatchReport report, HashSet<string> without) =>
        report.Hooks.Where(each => !without.Contains(each.Name)).Select(static each => (each.Name, each.Outcome)).Order();

    // The strings a written method loads, in the order of its body: those of the hooks it calls are among them.
    private static List<string> Calls(string path, MethodKey key)
    {
        // Read from memory so the file is not held open.
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        using var assembly = AssemblyDefinition.ReadAssembly(stream);
        var method = new AssemblyIndex(assembly).FindMethodByNameAndParameters(key.TypeName, key.Signature).SingleOrDefault();
        Assert.NotNull(method);

        return [.. method.Body.Instructions.Select(static each => each.Operand).OfType<string>()];
    }

    private static void SetGameFolder(EditorViewModel editor, string folder)
    {
        editor.Settings.GameFolder = folder;
        Assert.True(editor.Settings.Commit(), editor.Settings.GameFolderError);
        Assert.Equal(folder, editor.Session.Project.TargetDirectory);
    }

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    // A temp copy of the project, alone in its folder, and of the assemblies of the vanilla Managed folder with an Oxide.Core.dll.
    private async Task<Rig> OpenAsync(Inputs inputs, bool setGameFolder = true)
    {
        var project = _temp.Combine("project", "Rust.opj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.Copy(inputs.Opj, project);
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(inputs.Managed, "*.dll"))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        if (!File.Exists(Path.Combine(game, _coreName)))
        {
            File.Copy(inputs.Core, Path.Combine(game, _coreName));
        }

        var rig = new Rig(await ProjectSession.OpenAsync(project, Token), game);
        if (setGameFolder)
        {
            SetGameFolder(rig.Editor, game);
        }

        return rig;
    }

    private sealed class Rig : IDisposable
    {
        private readonly GameAssemblyService _assemblies = new();
        private readonly GameCodeService _code = new();

        public Rig(ProjectSession session, string game)
        {
            Game = game;
            Previews = new MethodPreviewService(_code);
            Runner = new RecordingRunner(new PatchRunner(NullLogger<PatchEngine>.Instance));
            Editor = new EditorViewModel(session, new FakeDialogService(), Picker, new FakeWindowService(), _assemblies, Runner, code: _code, previews: Previews);
        }

        public string Game { get; }

        public FakeFilePickerService Picker { get; } = new();

        public MethodPreviewService Previews { get; }

        public RecordingRunner Runner { get; }

        public EditorViewModel Editor { get; }

        public void Dispose()
        {
            Editor.Dispose();
            Previews.Dispose();
            _code.Dispose();
            _assemblies.Dispose();
        }
    }

    /// <summary>
    /// The real runner, keeping every result.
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
    private sealed record Inputs(string Managed, string Opj, string Core)
    {
        /// <summary>
        /// Reads the variables; skips the calling test when one is unset or names nothing.
        /// </summary>
        public static Inputs FromEnvironment()
        {
            var managed = Variable("OXIDE_TEST_RUST_MANAGED");
            var opj = Variable("OXIDE_TEST_RUST_OPJ");
            var own = Path.Combine(managed, _coreName);
            var core = File.Exists(own) ? own : Path.Combine(Variable("OXIDE_TEST_RUST_PATCHED"), _coreName);
            Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
            Assert.SkipUnless(File.Exists(opj), opj + " does not exist");
            Assert.SkipUnless(File.Exists(core), core + " does not exist");

            return new Inputs(managed, opj, core);
        }

        /// <summary>
        /// Every file of the game folder, the project file and Oxide.Core, with length, write time and hash: equal before and after says they were not touched.
        /// </summary>
        public string Snapshot() => string.Join('\n', Directory.EnumerateFiles(Managed, "*", SearchOption.AllDirectories)
            .Append(Opj)
            .Append(Core)
            .Order(StringComparer.Ordinal)
            .Select(static file => $"{file}|{new FileInfo(file).Length}|{File.GetLastWriteTimeUtc(file):O}|{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}"));

        private static string Variable(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

            return value;
        }
    }
}
