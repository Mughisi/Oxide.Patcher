using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Xunit;

namespace Oxide.Patcher.App.Acceptance;

/// <summary>
/// The editor over the real Rust project: every hook opened and left, a clone taken out of the middle of its chain, and an IL hook inside a statement.
/// The real inputs are only read; the project and the game folder are temporary copies.
/// </summary>
public sealed class RustUiPassTests : IDisposable
{
    private static readonly TimeSpan _loadTimeout = TimeSpan.FromSeconds(60);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public Task Every_hook_of_the_real_project_opens_without_pending_edits_or_errors() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        using var rig = await Rig.OpenAsync(inputs.Project, Token);
        rig.SetGameFolder(inputs.Game);
        var editor = rig.Editor;
        var problems = new List<string>();
        var opened = 0;

        foreach (var hook in Hooks(editor.Session.Listing))
        {
            var before = editor.Session.Project;
            var (content, fault) = await OpenAsync(editor, hook);
            opened++;
            if (fault is not null)
            {
                problems.Add($"{hook.Name}: {fault}");
            }

            if (content.HasPendingEdits)
            {
                problems.Add($"{hook.Name}: has pending edits");
            }

            if (content.HasErrors)
            {
                problems.Add($"{hook.Name}: {string.Join("; ", content.ValidationErrors)}");
            }

            if (editor.Error is { } error)
            {
                problems.Add($"{hook.Name}: {error}");
            }

            if (!ReferenceEquals(before, editor.Session.Project))
            {
                problems.Add($"{hook.Name}: opening it changed the project");
            }

            await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        }

        Log($"{opened} hooks opened.");
        Assert.True(opened > 800, $"Only {opened} hooks.");
        Assert.True(problems.Count == 0, $"{problems.Count} problems:\n{string.Join('\n', problems)}");
        await inputs.AssertUntouchedAsync(Token);
    });

    [Fact]
    public Task Opening_and_leaving_every_hook_changes_nothing_and_the_export_is_byte_identical_to_the_input() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        using var rig = await Rig.OpenAsync(inputs.Project, Token);
        var editor = rig.Editor;
        var session = editor.Session;

        // Opening gives the clones the category of their first hook, as one change. The file as it is, is that change undone.
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        var asRead = session.Project;
        rig.SetGameFolder(inputs.Game);
        var withGame = session.Project;
        var changes = 0;
        session.Changed += (_, _) => changes++;

        // Each hook is left for the next one, as with a click in the list, and its tab stays open until the end.
        var opened = 0;
        HookEditorViewModel? left = null;
        foreach (var hook in Hooks(session.Listing))
        {
            var (content, _) = await OpenAsync(editor, hook);
            if (left is not null)
            {
                // Leaving applies what the fields hold, as leaving the tab does in the window: there is nothing to apply, and nothing refused.
                Assert.False(left.Commit(), $"{left.Name}: leaving it applied a change");
                Assert.False(left.HasPendingEdits || left.HasErrors, $"{left.Name}: {string.Join("; ", left.ValidationErrors)}");
                await editor.CloseTabCommand.ExecuteAsync(editor.Tabs.Single(tab => ReferenceEquals(tab.Content, left)));
            }

            left = content;
            opened++;
        }

        Assert.NotNull(left);
        await editor.CloseTabCommand.ExecuteAsync(editor.SelectedTab);
        Assert.Empty(editor.Tabs);
        Log($"{opened} hooks opened and left.");
        Assert.Equal(0, changes);
        Assert.Same(withGame, session.Project);
        Assert.Empty(rig.Dialogs.Confirmations);

        // The game folder was set for the test: taken back, the project is the one that was read.
        Assert.True(session.Undo());
        Assert.Same(asRead, session.Project);
        var exported = _temp.Combine("exported", "Rust.opj");
        rig.Picker.Answer(exported);
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        var input = await File.ReadAllBytesAsync(inputs.RealOpj, Token);
        var output = await File.ReadAllBytesAsync(exported, Token);
        Assert.True(input.AsSpan().SequenceEqual(output), $"The export ({output.Length} bytes) differs from the input ({input.Length} bytes) at byte {input.AsSpan().CommonPrefixLength(output)}.");
        await inputs.AssertUntouchedAsync(Token);
    });

    [Fact]
    public Task Deleting_a_middle_clone_leaves_a_project_that_merges_without_a_missing_base() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        using var rig = await Rig.OpenAsync(inputs.Project, Token);
        var editor = rig.Editor;
        var session = editor.Session;
        Assert.Empty(MissingBases(session.Listing));
        var diagnostics = session.Listing.Diagnostics.Length;

        // The first hook, by name, that builds on another and has one building on it.
        var hooks = Hooks(session.Listing);
        var middle = hooks
            .Where(hook => hook.BaseHookName is { Length: > 0 } && hooks.Any(other => BuildsOn(other, hook)))
            .OrderBy(static hook => hook.Name, StringComparer.Ordinal)
            .First();
        var dependents = hooks.Where(other => BuildsOn(other, middle)).Select(static other => other.Id).ToList();
        Log($"Deleting {middle.Name}, which builds on {middle.BaseHookName} and has {dependents.Count} on it.");

        editor.AskToDeleteHookCommand.Execute(middle.Id);
        var content = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.True(content.IsAskingToDelete);
        content.DeleteCommand.Execute(null);

        var after = Hooks(session.Listing);
        Assert.Equal(hooks.Count - 1, after.Count);
        Assert.DoesNotContain(after, hook => hook.Id == middle.Id);
        Assert.Empty(MissingBases(session.Listing));
        Assert.All(dependents, id => Assert.Equal(middle.BaseHookName, after.Single(hook => hook.Id == id).BaseHookName));
        Assert.Equal(diagnostics, session.Listing.Diagnostics.Length);

        // And so in the file another patcher reads.
        var exported = _temp.Combine("exported", "Rust.opj");
        rig.Picker.Answer(exported);
        await editor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        var reread = await ProjectSession.OpenAsync(exported, Token);
        Assert.Equal(after.Count, Hooks(reread.Listing).Count);
        Assert.Empty(MissingBases(reread.Listing));
        await inputs.AssertUntouchedAsync(Token);
    });

    private static List<HookDefinition> Hooks(ResolvedProject listing) =>
        [.. listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook)];

    private static bool BuildsOn(HookDefinition hook, HookDefinition other) =>
        string.Equals(hook.AssemblyName, other.AssemblyName, StringComparison.OrdinalIgnoreCase) && string.Equals(hook.BaseHookName, other.Name, StringComparison.Ordinal);

    private static List<string> MissingBases(ResolvedProject listing)
    {
        var hooks = Hooks(listing);

        return [.. hooks.Where(hook => hook.BaseHookName is { Length: > 0 } && !hooks.Any(other => BuildsOn(hook, other))).Select(static hook => $"{hook.Name} -> {hook.BaseHookName}")];
    }

    // Opens the hook's tab and waits until its method is loaded; the fault says what of the method could not be shown.
    private static async Task<(HookEditorViewModel Content, string? Fault)> OpenAsync(EditorViewModel editor, HookDefinition hook)
    {
        editor.OpenHookCommand.Execute(hook.Id);
        var content = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.Equal(hook.Id, content.Id);
        var code = content.OriginalCode;
        var il = content.OriginalIl;
        Assert.NotNull(il);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (il.State == MethodListingState.Loading || code is { State: CodeViewState.Loading })
        {
            Assert.True(waited.Elapsed < _loadTimeout, $"{hook.Name}: the method did not load.");
            await Task.Delay(1, Token);
        }

        var fault = il.State != MethodListingState.Ready ? $"IL {il.State}: {il.Message}"
            : code is { State: not CodeViewState.Ready } ? $"C# {code.State}: {code.Message}"
            : null;

        return (content, fault);
    }

    // Temporary copies of the project and of the game's Managed folder.
    [Fact]
    public Task The_statement_the_real_OnCounterModeToggle_patch_changes_is_shown_before_and_after() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        var session = await ProjectSession.OpenAsync(inputs.Project, Token);
        session.Apply("game folder", project => project with { TargetDirectory = inputs.Game });
        using var code = new GameCodeService();
        using var assemblies = new GameAssemblyService();
        using var previews = new MethodPreviewService(code);
        var hook = Hooks(session.Listing).Single(static hook => hook.Name == "OnCounterModeToggle [patch]");

        using var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, code, assemblies, previews);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.PreviewWork;
        await viewModel.WeaveWork;
        await viewModel.ChangeWork;

        Assert.Null(viewModel.ChangeNote);
        var struck = Assert.Single(viewModel.CodeLines, static line => line.IsStruck);
        var added = Assert.Single(viewModel.CodeLines, static line => line.Kind == CodeLineKind.OwnHook);
        Assert.Equal("SetFlagLocal(Flags.Reserved3, msg.read.Bit());", struck.Text.Trim());
        Assert.Equal("SetFlagLocal(Flags.Reserved3, flag);", added.Text.Trim());
        Assert.Equal(struck.Number, added.Number);

        // The struck line is the line of the code; the new one is none, and stands behind the header of the hook.
        Assert.NotNull(struck.SourceLine);
        Assert.Null(added.SourceLine);
        var at = viewModel.CodeLines.IndexOf(struck);
        Assert.Equal(CodeLineKind.HookHeader, viewModel.CodeLines[at + 1].Kind);
        Assert.Same(added, viewModel.CodeLines[at + 2]);
        await inputs.AssertUntouchedAsync(Token);
    });

    [Fact]
    public Task The_block_the_real_OnQuarryToggled_patch_reshapes_is_struck_whole() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        var session = await ProjectSession.OpenAsync(inputs.Project, Token);
        session.Apply("game folder", project => project with { TargetDirectory = inputs.Game });
        using var code = new GameCodeService();
        using var assemblies = new GameAssemblyService();
        using var previews = new MethodPreviewService(code);
        var hook = Hooks(session.Listing).Single(static hook => hook.Name == "OnQuarryToggled [on] [patch]");

        using var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, code, assemblies, previews);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.PreviewWork;
        await viewModel.WeaveWork;
        await viewModel.ChangeWork;

        // The decompiler folds the two conditions into one and moves the call into their block: the statements cannot be matched one to one.
        Assert.Null(viewModel.ChangeNote);
        var struck = viewModel.CodeLines.Where(static line => line.IsStruck).Select(static line => line.Text.Trim()).ToArray();
        Assert.Equal("if ((bool)miningQuarry)", struck[0]);
        Assert.Equal("Interface.CallHook(\"OnQuarryToggled\", miningQuarry, msg.player);", struck[^1]);
        var added = viewModel.CodeLines.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Text.Trim()).ToArray();
        Assert.Equal("if ((bool)miningQuarry && Interface.CallHook(\"OnQuarryToggle\", miningQuarry, msg.player) == null)", added[0]);
        Assert.Contains("Interface.CallHook(\"OnQuarryToggled\", miningQuarry, msg.player);", added);
        await inputs.AssertUntouchedAsync(Token);
    });

    [Fact]
    public Task The_real_OnAnimalDungProduced_hook_is_drawn_although_the_return_it_goes_before_has_no_statement() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        var session = await ProjectSession.OpenAsync(inputs.Project, Token);
        session.Apply("game folder", project => project with { TargetDirectory = inputs.Game });
        using var code = new GameCodeService();
        using var assemblies = new GameAssemblyService();
        using var previews = new MethodPreviewService(code);
        using var editor = new EditorViewModel(
            session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), assemblies, new PatchRunner(NullLogger<PatchEngine>.Instance), code: code, previews: previews);
        var hook = Hooks(session.Listing).Single(static hook => hook.Name == "OnAnimalDungProduced [RidableHorse]");

        var (content, fault) = await OpenAsync(editor, hook);
        Assert.Null(fault);
        var pane = content.OriginalCode!;
        await pane.PreviewWork;
        await pane.WeaveWork;
        await pane.ChangeWork;

        var added = Assert.Single(pane.CodeLines, static line => line.Kind == CodeLineKind.OwnHook);
        Assert.Equal("Interface.CallHook(\"OnAnimalDungProduced\", this, item);", added.Text.Trim());
        Assert.Null(pane.InjectionNote);
        Assert.Null(pane.ChangeNote);
        Assert.DoesNotContain("no statement", content.Where.Note, StringComparison.Ordinal);
        Assert.Contains("At IL", content.Where.Note, StringComparison.Ordinal);

        // It is the last line of the block the earlier hook on the method put the body into, as the method with both has it.
        var at = pane.CodeLines.IndexOf(added);
        Assert.Equal((CodeLineKind.HookHeader, "this hook \u00b7 1 line"), (pane.CodeLines[at - 1].Kind, pane.CodeLines[at - 1].Detail));
        Assert.StartsWith("item.Drop(", pane.CodeLines[at - 2].Text.Trim(), StringComparison.Ordinal);
        var close = pane.CodeLines[at + 1];
        Assert.Equal("}", close.Text.Trim());
        Assert.Equal(close.SourceLine, pane.DrawnLine);

        // Every other line, the header and lines of the earlier hook among them, is as it is without what is drawn.
        var without = CodeLayout.Of(pane.Decompiled!, pane.Preview, null, null, [.. MethodHooks.Listed(session, MethodKey.Of(hook))]);
        Assert.Contains(without, static line => line.Kind == CodeLineKind.EarlierHook);
        Assert.Equal(without, pane.CodeLines.Where(static line => !line.IsOwn));
        Assert.Equal(pane.Text.Split('\n'), pane.CodeLines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));
        await inputs.AssertUntouchedAsync(Token);
    });

    [Fact]
    public Task The_real_OnDoorOpened_hook_is_drawn_although_its_using_line_makes_the_decompiler_write_a_name_in_full() => UiThread.RunAsync(async () =>
    {
        var inputs = await CopyInputsAsync();
        var session = await ProjectSession.OpenAsync(inputs.Project, Token);
        session.Apply("game folder", project => project with { TargetDirectory = inputs.Game });
        using var code = new GameCodeService();
        using var assemblies = new GameAssemblyService();
        using var previews = new MethodPreviewService(code);
        var hook = Hooks(session.Listing).Single(static hook => hook.Name == "OnDoorOpened");

        using var viewModel = MethodCodeViewModel.ForHook(hook.Id, session, code, assemblies, previews);
        await viewModel.LoadCommand.ExecuteAsync(null);
        await viewModel.PreviewWork;
        await viewModel.WeaveWork;
        await viewModel.ChangeWork;

        var added = Assert.Single(viewModel.CodeLines, static line => line.Kind == CodeLineKind.OwnHook);
        Assert.Equal("Interface.CallHook(\"OnDoorOpened\", this, rpc.player);", added.Text.Trim());
        Assert.Null(viewModel.InjectionNote);

        // The line the decompiler writes longer with the hook stays as the shown code has it.
        Assert.Contains(viewModel.CodeLines, static line => line.Text.Trim() == "Analytics.Azure.OnBaseInteract(rpc.player, this);");
        Assert.DoesNotContain(viewModel.CodeLines, static line => line.Text.Contains("Facepunch.Rust.Analytics", StringComparison.Ordinal));
        await inputs.AssertUntouchedAsync(Token);
    });

    private async Task<Inputs> CopyInputsAsync()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
        Assert.SkipUnless(File.Exists(opj), opj + " does not exist");
        var project = _temp.Combine("project", "Rust.opj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.Copy(opj, project);
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        foreach (var file in Directory.EnumerateFiles(managed, "*.dll"))
        {
            File.Copy(file, Path.Combine(game, Path.GetFileName(file)));
        }

        return new Inputs(opj, SHA256.HashData(await File.ReadAllBytesAsync(opj, Token)), project, game);
    }

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    private sealed record Inputs(string RealOpj, byte[] RealHash, string Project, string Game)
    {
        // Neither the real project nor its copy has been written to.
        public async Task AssertUntouchedAsync(CancellationToken ct)
        {
            Assert.Equal(RealHash, SHA256.HashData(await File.ReadAllBytesAsync(RealOpj, ct)));
            Assert.Equal(RealHash, SHA256.HashData(await File.ReadAllBytesAsync(Project, ct)));
            Assert.Equal([Project], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Project)!));
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly GameAssemblyService _assemblies = new();
        private readonly GameCodeService _code = new();

        private Rig(ProjectSession session)
        {
            Editor = new EditorViewModel(session, Dialogs, Picker, new FakeWindowService(), _assemblies, new PatchRunner(NullLogger<PatchEngine>.Instance), code: _code);
        }

        public FakeDialogService Dialogs { get; } = new();

        public FakeFilePickerService Picker { get; } = new();

        public EditorViewModel Editor { get; }

        public static async Task<Rig> OpenAsync(string path, CancellationToken ct) => new(await ProjectSession.OpenAsync(path, ct));

        public void SetGameFolder(string folder)
        {
            Editor.Settings.GameFolder = folder;
            Assert.True(Editor.Settings.Commit(), Editor.Settings.GameFolderError);
            Assert.Equal(folder, Editor.Session.Project.TargetDirectory);
        }

        public void Dispose()
        {
            Editor.Dispose();
            _code.Dispose();
            _assemblies.Dispose();
        }
    }
}
