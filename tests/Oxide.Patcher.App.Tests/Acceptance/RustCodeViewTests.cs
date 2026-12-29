using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Acceptance;

/// <summary>
/// The real Rust project browsed, read and hooked from its code through the view-models and the real services.
/// The real inputs are only read; everything written goes into a temporary folder.
/// </summary>
public sealed class RustCodeViewTests : IDisposable
{
    private const string _gameAssembly = "Assembly-CSharp.dll";
    private const string _coreName = "Oxide.Core.dll";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public Task Browsing_Rust_to_a_hooked_method_shows_its_code_and_the_hook_on_the_right_line() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        using var setup = await OpenAsync(inputs, inputs.Managed);
        var (editor, browser) = (setup.Editor, setup.Editor.CodeBrowser!);

        // ---- Browse: the project's assemblies come first, and the search finds the method.
        var clock = Stopwatch.StartNew();
        await browser.LoadCommand.ExecuteAsync(null);
        Log($"Assembly list: {clock.ElapsedMilliseconds} ms, {browser.Roots.Count} assemblies.");
        Assert.Contains(browser.Roots, static root => root.Name == _gameAssembly && root.IsProjectAssembly);

        clock.Restart();
        browser.SearchText = "BasePlayer::OnProjectileAttack";
        await browser.SearchTask;
        Log($"First search (builds the index): {clock.ElapsedMilliseconds} ms, {browser.SearchResults.Count} results.");
        var found = Assert.Single(browser.SearchResults, static result => result is { TypeFullName: "BasePlayer", Kind: MemberKind.Method });

        // ---- Open it: the largest method of the project.
        clock.Restart();
        browser.OpenCommand.Execute(found);
        var method = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(method);
        Log($"BasePlayer.OnProjectileAttack open: {clock.ElapsedMilliseconds} ms, {method.LineCount} lines, {method.Il.Rows.Length} instructions.");
        Assert.Equal(CodeViewState.Ready, method.State);
        Assert.NotEmpty(method.Text);
        Assert.Equal(2, method.HookCount);

        // The same method again is served from the cache.
        clock.Restart();
        var first = await setup.Code.DecompileAsync(inputs.Managed, method.Key!.Value, Token);
        var second = await setup.Code.DecompileAsync(inputs.Managed, method.Key!.Value, Token);
        Log($"Two cached reads: {clock.Elapsed.TotalMilliseconds:F1} ms.");
        Assert.Same(first.Method, second.Method);

        // ---- The hook that applies first counts the unchanged body, so it has a line: the one its own editor shows.
        var simple = await OpenFromTheListAsync(editor, "OnPlayerAttack [Projectile]");
        var hook = (SimpleHook)Find(editor, "OnPlayerAttack [Projectile]");
        Assert.Equal(IndexBase.Modified, hook.IndexBase);
        Assert.Equal(1868, hook.InjectionIndex);
        Log($"OnPlayerAttack [Projectile]: line {simple.InjectionLine}: {LineText(simple, simple.InjectionLine)} | note: {simple.InjectionNote ?? "none"} | {simple.MarkersNote}");
        Assert.Equal(1868, simple.Il.InjectionIndex);
        Assert.Contains("firedProjectile.weaponPrefab is Food", LineText(simple, simple.InjectionLine), StringComparison.Ordinal);
        var marker = Assert.Single(method.Markers);
        Assert.Equal(hook.Id, marker.HookId);
        Assert.Equal(simple.InjectionLine, marker.Line);

        // ---- The patch on top of it counts the instructions the first hook added: no line, and the view says exactly why.
        var patch = await OpenFromTheListAsync(editor, "OnPlayerAttack [Projectile] [Patch]");
        const string reason = "The index counts instructions that earlier hooks added, so it has no place in the original code.";
        Log($"OnPlayerAttack [Projectile] [Patch]: line {patch.InjectionLine} | note: {patch.InjectionNote}");
        Assert.Null(patch.InjectionLine);
        Assert.Null(patch.Il.InjectionIndex);
        Assert.Equal(reason, patch.InjectionNote);
        Assert.Equal("OnPlayerAttack [Projectile] [Patch] is not marked: " + reason, method.MarkersNote);

        // ---- A method with one hook: OnItemSplit is on the line that takes the split amount away.
        browser.SearchText = "Item::SplitItem";
        await browser.SearchTask;
        var split = Assert.Single(browser.SearchResults, static result => result is { TypeFullName: "Item", Kind: MemberKind.Method });
        browser.OpenCommand.Execute(split);
        var splitMethod = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(splitMethod);
        var splitHook = await OpenFromTheListAsync(editor, "OnItemSplit");
        Log($"OnItemSplit: line {splitHook.InjectionLine}: {LineText(splitHook, splitHook.InjectionLine)} | note: {splitHook.InjectionNote ?? "none"}");
        Assert.Equal(1, splitHook.HookCount);
        Assert.Null(splitHook.InjectionNote);
        Assert.StartsWith("amount -= split_Amount;", LineText(splitHook, splitHook.InjectionLine), StringComparison.Ordinal);
        Assert.Equal(splitHook.InjectionLine, Assert.Single(splitMethod.Markers).Line);

        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task Hooking_a_method_from_its_code_then_patching_verifies_clean() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        var game = CopyGame(inputs);
        using var setup = await OpenAsync(inputs, game, previews: true);
        var editor = setup.Editor;

        // ---- The baseline: the project as it is (some of its hooks do not apply to this build of the game).
        Assert.True(editor.Session.Project.VerifyWhenPatching);
        var clock = Stopwatch.StartNew();
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        var baseline = setup.Runner.Results.Single().Report;
        var problems = editor.PatchRun.Problems;
        Log($"Baseline dry run: {clock.Elapsed.TotalSeconds:F1} s, {baseline.Hooks.Length} hooks, {problems} problems.");

        // ---- Hook the first statement of the method from its code.
        editor.OpenMethodCommand.Execute(new MethodKey(_gameAssembly, "PowerCounter", Find(editor, "OnCounterModeToggle").Signature));
        var method = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(method);
        Assert.Equal(2, method.HookCount);

        // Where the first instruction of the game is once the hooks of the method have put their code in, and then the game's own code, to pick it in.
        await method.PreviewWork;
        var row = method.Preview!.Rows.Select(static (each, index) => (each.OriginalIndex, index)).Single(static each => each.OriginalIndex == 0).index;
        method.Version = CodeVersion.Original;
        var line = Enumerable.Range(1, method.LineCount).First(number =>
        {
            method.SelectLineCommand.Execute(number);

            return method.HighlightedIlIndexes is { From: 0 };
        });
        Log($"First statement: line {line}: {LineText(method, line)}");
        method.SelectLineCommand.Execute(line);
        var before = Hooks(editor).Select(static each => each.Id).ToHashSet();
        method.HookAtSelectionCommand.Execute(null);
        await (editor.HookThisMethodCommand.ExecutionTask ?? Task.CompletedTask);
        Assert.Null(editor.Error);

        var added = (ModifyHook)Assert.Single(Hooks(editor), each => !before.Contains(each.Id));

        // It comes after the last hook of the method, which is a Modify hook: it is one too, without instructions, and counts the body the hooks leave.
        var last = Assert.Single(Hooks(editor), each => each.Name == added.BaseHookName);
        Assert.IsType<ModifyHook>(last);
        // That one was made from another before, so its name ends as such a name does: the new one is numbered.
        Assert.Equal("OnCounterModeToggle [patch]", last.Name);
        Assert.Equal("OnCounterModeToggle [patch] (2)", added.Name);
        Assert.Equal("OnCounterModeToggle [patch]", added.HookName);
        Assert.Empty(added.Instructions);
        Assert.Equal(row, added.InjectionIndex);
        Assert.Equal(IndexBase.Modified, added.IndexBase);
        _ = Assert.IsType<ModifyHookEditorViewModel>(editor.SelectedTab!.Content);

        // Made a Simple hook, as in its tab, it calls a hook of its own there.
        Assert.True(editor.ApplyEdit("Convert", project => HookEdits.ConvertToSimple(project, added.Id, ReturnBehavior.Continue, ArgumentBehavior.None, string.Empty)));
        Assert.Equal(3, method.HookCount);

        // Its tab: the code with the earlier hooks has no statement there (the first instruction is inside the condition of the older hook), the game's own code has the picked one.
        var tab = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(tab.OriginalCode!);
        await tab.OriginalCode!.PreviewWork;
        Assert.Null(tab.OriginalCode!.InjectionLine);
        Assert.NotNull(tab.OriginalCode!.InjectionNote);
        tab.OriginalCode!.Version = CodeVersion.Original;
        Assert.Equal(line, tab.OriginalCode!.InjectionLine);

        // ---- Patch with Verify: the new hook is applied, everything else comes to what it came to before.
        clock.Restart();
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        var report = setup.Runner.Results[^1].Report;
        Log($"Patch with the new hook: {clock.Elapsed.TotalSeconds:F1} s, {report.Hooks.Length} hooks, {editor.PatchRun.Problems} problems.");
        Assert.True(editor.PatchRun.WroteFiles);
        Assert.Equal(problems, editor.PatchRun.Problems);
        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks, each => each.Name == added.Name).Outcome);
        // The chain that the new hook joins is applied where its newest hook is listed, so it has moved; every other hook keeps its place and its outcome.
        var chain = new HashSet<string>(StringComparer.Ordinal) { added.Name };
        for (var link = added.BaseHookName; link is not null && chain.Add(link); link = Hooks(editor).Single(each => each.Name == link).BaseHookName)
        {
        }

        Assert.Equal(
            baseline.Hooks.Where(each => !chain.Contains(each.Name)).Select(static each => (each.Name, each.Outcome)),
            report.Hooks.Where(each => !chain.Contains(each.Name)).Select(static each => (each.Name, each.Outcome)));
        Assert.Equal(
            baseline.Hooks.Where(each => chain.Contains(each.Name)).Select(static each => (each.Name, each.Outcome)),
            report.Hooks.Where(each => chain.Contains(each.Name) && each.Name != added.Name).Select(static each => (each.Name, each.Outcome)));
        Assert.DoesNotContain(editor.PatchRun.FailedHooks, row => row.HookId == added.Id);

        // The written method calls both hooks: the one that was there first, the new one right in front of the original first instruction.
        var written = Instructions(Path.Combine(game, _gameAssembly), "PowerCounter", "ToggleDisplayMode");
        var calls = written.Where(static each => each.Operand is string text && text.StartsWith("On", StringComparison.Ordinal)).ToList();
        Assert.Equal(["OnCounterModeToggle", added.HookName], calls.Select(static each => (string)each.Operand));

        // The older hook goes on into the new one when no plugin stops it: its branch past its own return lands on the new call, not behind it.
        var onward = Assert.Single(written, each => each.OpCode.FlowControl == FlowControl.Cond_Branch && each.Offset < calls[1].Offset);
        Assert.Same(calls[1], onward.Operand);

        // ---- Undo takes the conversion back, then the hook.
        editor.UndoCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        Assert.Equal(before, Hooks(editor).Select(static each => each.Id).ToHashSet());
        Assert.DoesNotContain(editor.Tabs, each => each.Id == TabId.ForHook(added.Id));
        Assert.Equal(2, method.HookCount);
        Assert.Equal(sources, inputs.Snapshot());
    });

    [Fact]
    public Task The_game_folder_changing_reloads_the_open_code_views() => UiThread.RunAsync(async () =>
    {
        var game = _temp.Combine("game");
        CorpusGame.Write(game);
        var project = new Project("Code", game, null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [CorpusGame.Simple("HealHook", CorpusGame.Heal)], [], [])]),
        ]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        if (session.Project.TargetDirectory != game)
        {
            session.Apply("game folder", current => current with { TargetDirectory = game });
        }

        using var setup = new Setup(session);
        var editor = setup.Editor;
        editor.OpenMethodCommand.Execute(new MethodKey(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal));
        var method = Assert.IsType<MethodCodeViewModel>(editor.SelectedTab!.Content);
        await NavigationRig.WaitForReadyAsync(method);
        var hook = await OpenFromTheListAsync(editor, "HealHook");
        Assert.Contains("Health += amount;", method.Text, StringComparison.Ordinal);

        // ---- An update replaces the assembly while its views are open; the Code page's refresh reads it again.
        WriteBuild(game, "Health += amount * 3;");
        await editor.CodeBrowser!.LoadCommand.ExecuteAsync(null);
        Assert.Contains("Health += amount;", method.Text, StringComparison.Ordinal);
        editor.CodeBrowser.RefreshCommand.Execute(null);
        await WaitForTextAsync(method, "Health += amount * 3;");
        await WaitForTextAsync(hook, "Health += amount * 3;");
        await NavigationRig.WaitForReadyAsync(method);
        Assert.Contains(method.Il.Rows, static row => row.OpCode == "mul");

        // ---- The reload button of a method view does the same.
        WriteBuild(game, "Health -= amount;");
        await method.Il.ReloadCommand.ExecuteAsync(null);
        await WaitForTextAsync(method, "Health -= amount;");
        await WaitForTextAsync(hook, "Health -= amount;");
        await NavigationRig.WaitForReadyAsync(method);
        Assert.Contains(method.Il.Rows, static row => row.OpCode == "sub");
    });

    private static void WriteBuild(string folder, string body)
    {
        var source = $$"""
            namespace Game
            {
                public class Player
                {
                    public int Health;
                    public void Update() { Health++; }
                    public int Heal(int amount) { {{body}} return Health; }
                }
            }
            """;
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(source, "Game", FakeOxideCore.Build()));
    }

    private static async Task WaitForTextAsync(MethodCodeViewModel pane, string text) =>
        await BrowserRig.WaitAsync(() => pane.State == CodeViewState.Ready && pane.Text.Contains(text, StringComparison.Ordinal));

    private async Task<Setup> OpenAsync(Inputs inputs, string game, bool previews = false)
    {
        var project = _temp.Combine("project", "Rust.opj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.Copy(inputs.Opj, project);
        var setup = new Setup(await ProjectSession.OpenAsync(project, Token), previews);
        setup.Editor.Settings.GameFolder = game;
        Assert.True(setup.Editor.Settings.Commit(), setup.Editor.Settings.GameFolderError);
        Assert.Equal(game, setup.Editor.Session.Project.TargetDirectory);

        return setup;
    }

    /// <summary>
    /// A copy of the assemblies of the vanilla Managed folder, with an Oxide.Core.dll, for a run that writes.
    /// </summary>
    private string CopyGame(Inputs inputs)
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(inputs.Managed, "*.dll"))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        if (!File.Exists(Path.Combine(game, _coreName)))
        {
            var patched = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
            var core = string.IsNullOrEmpty(patched) ? null : Path.Combine(patched, _coreName);
            Assert.SkipUnless(File.Exists(core), $"There is no {_coreName} in the Managed folder or in OXIDE_TEST_RUST_PATCHED.");
            File.Copy(core!, Path.Combine(game, _coreName));
        }

        return game;
    }

    private static async Task<MethodCodeViewModel> OpenFromTheListAsync(EditorViewModel editor, string name)
    {
        editor.HookList.SelectedItem = editor.HookList.Find(Find(editor, name).Id);
        var content = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.Equal(name, content.Name);
        await NavigationRig.WaitForReadyAsync(content.OriginalCode!);

        return content.OriginalCode!;
    }

    private static IEnumerable<HookDefinition> Hooks(EditorViewModel editor) =>
        editor.Session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook);

    private static HookDefinition Find(EditorViewModel editor, string name) => Assert.Single(Hooks(editor), hook => hook.Name == name);

    private static string LineText(MethodCodeViewModel pane, int? line) => line is { } number ? pane.Text.Split('\n')[number - 1].Trim() : string.Empty;

    /// <summary>
    /// The instructions of a method of an assembly file.
    /// </summary>
    private static List<Instruction> Instructions(string path, string type, string method)
    {
        // Read from memory so the file is not held open.
        using var stream = new MemoryStream(File.ReadAllBytes(path));
        using var assembly = AssemblyDefinition.ReadAssembly(stream);

        return [.. assembly.MainModule.GetType(type).Methods.Single(each => each.Name == method).Body.Instructions];
    }

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    /// <summary>
    /// An editor with the real services over one session.
    /// </summary>
    private sealed class Setup : IDisposable
    {
        private readonly GameAssemblyService _assemblies = new();
        private readonly MethodPreviewService? _previews;

        /// <summary>
        /// With <paramref name="previews"/> the code is shown with the hooks of its method in it, as in the application.
        /// </summary>
        public Setup(ProjectSession session, bool previews = false)
        {
            _previews = previews ? new MethodPreviewService(Code) : null;
            Runner = new RecordingRunner(new PatchRunner(NullLogger<PatchEngine>.Instance));
            Editor = new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), _assemblies, Runner, code: Code, previews: _previews);
        }

        public GameCodeService Code { get; } = new();

        public RecordingRunner Runner { get; }

        public EditorViewModel Editor { get; }

        public void Dispose()
        {
            Editor.Dispose();
            _previews?.Dispose();
            Code.Dispose();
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
    /// The real inputs, both read-only.
    /// </summary>
    private sealed record Inputs(string Managed, string Opj)
    {
        /// <summary>
        /// Reads the variables; skips the calling test when one is unset or names nothing.
        /// </summary>
        public static Inputs FromEnvironment()
        {
            var inputs = new Inputs(Variable("OXIDE_TEST_RUST_MANAGED"), Variable("OXIDE_TEST_RUST_OPJ"));
            Assert.SkipUnless(Directory.Exists(inputs.Managed), inputs.Managed + " does not exist");
            Assert.SkipUnless(File.Exists(inputs.Opj), inputs.Opj + " does not exist");

            return inputs;
        }

        /// <summary>
        /// Every file of the game folder and the project file, with length, write time and hash: equal before and after says the sources were not touched.
        /// </summary>
        public string Snapshot() => string.Join('\n', Directory.EnumerateFiles(Managed, "*", SearchOption.AllDirectories)
            .Append(Opj)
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
