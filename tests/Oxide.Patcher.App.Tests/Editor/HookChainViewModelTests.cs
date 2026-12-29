using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// "Hooks on this method": the chain of hooks a hook tab and a method tab show, and adding one after the last.
/// </summary>
public sealed class HookChainViewModelTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Hurt { get; } = new(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt);

    private static MethodKey Heal => NavigationRig.Heal;

    public void Dispose() => _temp.Dispose();

    private static HookId Id(string name) => HookChains.On(name).Id;

    private static HookChainViewModel OfMethod(ProjectSession session, Func<HookId, bool>? failed = null) =>
        new(session, Hurt, static _ => { }, static _ => Task.CompletedTask, failed ?? (static _ => false));

    private static HookChainViewModel OfHook(ProjectSession session, string name) =>
        new(session, Id(name), static _ => { }, static _ => Task.CompletedTask, static _ => false);

    private static string[] Names(HookChainViewModel chain) => [.. chain.Pills.Select(static pill => pill.Name)];

    private static HookDefinition[] Hooks(ProjectSession session) =>
        [.. session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

    private static HookDefinition AddedSince(ProjectSession session, HookDefinition[] before) =>
        Assert.Single(Hooks(session), hook => before.All(old => old.Id != hook.Id));

    // --------------------------------------------------------------------------------------------------------------------------- pills

    [Fact]
    public Task The_pills_follow_the_apply_order_and_disabled_hooks_come_where_they_would_apply() => UiThread.RunAsync(async () =>
    {
        // Listed out of order, one disabled, one in a later layer file, and a hook of another method between them.
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(
                [
                    HookChains.On("C", order: 2),
                    HookChains.On("A"),
                    HookChains.On("B", order: 1) with { Disabled = true },
                    EditorCorpus.Simple("Elsewhere", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init),
                ],
                [HookChains.On("D")]),
            ct: Token);

        using var chain = OfHook(session, "C");

        Assert.Equal(["A", "B", "C", "D"], Names(chain));
        Assert.Equal([1, 2, 3, 4], chain.Pills.Select(static pill => pill.Number));
        Assert.Equal([false, false, true, false], chain.Pills.Select(static pill => pill.IsThis));
        Assert.All(chain.Pills, static pill => Assert.Equal(HookKind.Simple, pill.Kind));
        Assert.Equal(["disabled"], chain.Pills[1].Tags);
        Assert.False(chain.IsEmpty);
        Assert.Equal("Open A (Simple, applied first)", chain.Pills[0].Hint);
        Assert.Equal("Open B (Simple, not applied)", chain.Pills[1].Hint);
        Assert.Equal("The hook you are editing", chain.Pills[2].Hint);
        Assert.Equal("Open D (Simple, applied after C)", chain.Pills[3].Hint);
    });

    [Fact]
    public Task A_hint_counts_only_the_hooks_that_are_applied() => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(
                HookChains.On("A") with { Flagged = true },
                HookChains.On("B", order: 1),
                HookChains.On("C", order: 2) with { Disabled = true },
                HookChains.On("D", order: 3)),
            ct: Token);

        using var chain = OfMethod(session);

        Assert.Equal(
            ["Open A (Simple, not applied)", "Open B (Simple, applied first)", "Open C (Simple, not applied)", "Open D (Simple, applied after B)"],
            chain.Pills.Select(static pill => pill.Hint));
    });

    [Fact]
    public Task A_pill_says_what_is_wrong_with_its_hook_and_follows_the_project() => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(_temp, HookChains.Project(HookChains.Chain(2)), ct: Token);
        var failed = new HashSet<HookId>();
        using var chain = OfMethod(session, failed.Contains);
        Assert.All(chain.Pills, static pill => Assert.Empty(pill.Tags));
        Assert.Null(chain.Warning);

        session.Apply("edit", project => HookEdits.UpdateSimple(project, Id("B"), static hook => hook with { Disabled = true, Flagged = true }));
        failed.Add(Id("B"));
        chain.Refresh();

        Assert.Equal(["not saved", "disabled", "flagged", "failed"], chain.Pills[1].Tags);
        Assert.Empty(chain.Pills[0].Tags);

        session.Undo();
        failed.Clear();
        chain.Refresh();
        Assert.Empty(chain.Pills[1].Tags);

        // A hook that moves to another method leaves the bar; a disposed bar no longer follows.
        session.Apply("move", project => HookEdits.UpdateSimple(project, Id("B"), static hook => hook with { TypeName = "Elsewhere" }));
        Assert.Equal(["A"], Names(chain));
        chain.Dispose();
        session.Undo();
        Assert.Equal(["A"], Names(chain));
    });

    [Fact]
    public Task A_method_without_hooks_says_None_yet() => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(_temp, HookChains.Project(), ct: Token);

        using var chain = OfMethod(session);

        Assert.Empty(chain.Pills);
        Assert.True(chain.IsEmpty);
        Assert.Null(chain.Warning);
        Assert.Null(chain.WarningHook);
    });

    [Fact]
    public Task A_pill_and_the_add_button_ask_the_editor() => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(_temp, HookChains.Project(HookChains.Chain(2)), ct: Token);
        List<HookId> opened = [];
        List<MethodKey> added = [];
        using var chain = new HookChainViewModel(
            session, Id("B"), opened.Add, key =>
            {
                added.Add(key);

                return Task.CompletedTask;
            }, static _ => false);

        chain.OpenCommand.Execute(Id("A"));
        await chain.AddCommand.ExecuteAsync(null);

        Assert.Equal([Id("A")], opened);
        Assert.Equal([Hurt], added);
    });

    // --------------------------------------------------------------------------------------------------------------------------- warnings

    [Theory]
    [InlineData("B")]
    [InlineData("C")]
    public Task An_earlier_flagged_base_warns(string current) => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(HookChains.On("A") with { Flagged = true }, HookChains.On("B", "A", 1), HookChains.On("C", "B", 2)),
            ct: Token);

        using var chain = OfHook(session, current);

        Assert.Equal("A is flagged. This hook builds on it, so a patch run skips this hook too.", chain.Warning);
        Assert.Equal(Id("A"), chain.WarningHook);
        Assert.Equal("A", chain.WarningName);
    });

    [Fact]
    public Task An_earlier_disabled_base_warns() => UiThread.RunAsync(async () =>
    {
        // What is above the disabled base does not reach the hook: the engine does not find it, so the hook stands alone.
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(HookChains.On("Z") with { Flagged = true }, HookChains.On("A", "Z", 1) with { Disabled = true }, HookChains.On("B", "A", 2)),
            ct: Token);

        using var chain = OfHook(session, "B");

        Assert.Equal("A is disabled. This hook is still applied, without it.", chain.Warning);
        Assert.Equal(Id("A"), chain.WarningHook);

        // Not when the hook is not applied itself.
        session.Apply("off", project => HookEdits.UpdateSimple(project, Id("B"), static hook => hook with { Disabled = true }));
        Assert.Null(chain.Warning);
        Assert.Null(chain.WarningHook);
    });

    [Fact]
    public Task An_earlier_flagged_hook_that_is_no_base_does_not_warn() => UiThread.RunAsync(async () =>
    {
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(HookChains.On("A") with { Flagged = true }, HookChains.On("B", order: 1) with { Disabled = true }, HookChains.On("C", order: 2)),
            ct: Token);

        using var chain = OfHook(session, "C");
        using var method = OfMethod(session);

        Assert.Null(chain.Warning);
        Assert.Null(method.Warning);
    });

    // --------------------------------------------------------------------------------------------------------------------------- in the editor

    [Fact]
    public Task An_added_hook_opens_and_the_bar_shows_it_last() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var bar = Assert.IsType<HookChainViewModel>(view.Chain);
        Assert.Equal(["HealHook"], Names(bar));
        var before = Hooks(rig.Session);

        bar.AddCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        var added = Assert.IsType<SimpleHook>(AddedSince(rig.Session, before));
        Assert.Equal("HealHook [patch]", added.Name);
        Assert.Equal("HealHook", added.BaseHookName);
        Assert.Equal((0, IndexBase.Modified), (added.InjectionIndex, added.IndexBase));
        Assert.Equal(added.Id, rig.Editor.SelectedTab!.HookId);
        var editor = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab.Content);
        var own = Assert.IsType<HookChainViewModel>(editor.Chain);
        Assert.Equal(["HealHook", "HealHook [patch]"], Names(own));
        Assert.True(own.Pills[^1].IsThis);
        Assert.Contains("not saved", own.Pills[^1].Tags);
        Assert.Equal(["HealHook", "HealHook [patch]"], Names(bar));
        Assert.DoesNotContain(bar.Pills, static pill => pill.IsThis);

        // The code pane of a hook tab has no bar of its own: the tab has one.
        Assert.Null(editor.OriginalCode!.Chain);

        // A pill opens its hook, and the bar of that tab adds after the last one, not after the hook of the tab.
        own.OpenCommand.Execute(NavigationRig.HealHook.Id);
        var first = Assert.IsType<SimpleHookEditorViewModel>(rig.Editor.SelectedTab!.Content);
        Assert.Equal(NavigationRig.HealHook.Id, first.Id);
        before = Hooks(rig.Session);
        first.Chain!.AddCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        var second = AddedSince(rig.Session, before);
        Assert.Equal("HealHook [patch]", second.BaseHookName);
        Assert.Equal("HealHook [patch] (2)", second.Name);
        Assert.Equal(["HealHook", "HealHook [patch]", "HealHook [patch] (2)"], Names(first.Chain));
    });

    [Theory]
    [InlineData("disabled", "switching it on")]
    [InlineData("flagged", "unflagging it")]
    public Task Adding_says_when_a_hook_that_is_not_applied_now_comes_before_the_chain(string state, string before) => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();

        // A hook of its own behind HealHook, which is then switched off or flagged.
        rig.Session.Apply("other", project =>
        {
            var (next, id) = HookEdits.AddToMethod(project, Heal, new NewHookPlace(0, IndexBase.Original), "hash", null, 0);

            return HookEdits.UpdateSimple(next, id, hook => state == "disabled" ? hook with { Disabled = true } : hook with { Flagged = true });
        });
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);

        view.Chain!.AddCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(rig.Editor.Error);
        Assert.Equal($"OnHeal now applies before the new hook's chain; check its position before {before}.", rig.Editor.Notice);

        // Nothing moves a second time, and nothing is said.
        view.Chain.AddCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;
        Assert.Null(rig.Editor.Notice);
    });

    [Fact]
    public Task Adding_says_when_hooks_of_both_states_come_before_the_chain() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();

        // Two hooks of their own behind HealHook, one then switched off and one flagged.
        foreach (var off in new[] { true, false })
        {
            rig.Session.Apply("other", project =>
            {
                var (next, id) = HookEdits.AddToMethod(project, Heal, new NewHookPlace(0, IndexBase.Original), "hash", null, 0);

                return HookEdits.UpdateSimple(next, id, hook => off ? hook with { Disabled = true } : hook with { Flagged = true });
            });
        }

        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);

        view.Chain!.AddCommand.Execute(null);
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        Assert.Null(rig.Editor.Error);
        Assert.EndsWith(" now apply before the new hook's chain; check their positions before they are applied again.", rig.Editor.Notice);
    });

    [Fact]
    public Task Adding_twice_quickly_adds_one() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        await NavigationRig.WaitForReadyAsync(view);
        var find = rig.Assemblies.OnFindAsync!;
        var gate = new TaskCompletionSource();
        rig.Assemblies.OnFindAsync = async (folder, hook, token) =>
        {
            await gate.Task;

            return await find(folder, hook, token);
        };
        var before = Hooks(rig.Session);

        view.Chain!.AddCommand.Execute(null);
        Assert.False(view.Chain.AddCommand.CanExecute(null));
        view.Chain.AddCommand.Execute(null);
        gate.SetResult();
        await rig.Editor.HookThisMethodCommand.ExecutionTask!;

        _ = AddedSince(rig.Session, before);
    });

    [Fact]
    public Task The_bar_marks_a_hook_the_last_patch_run_did_not_apply() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        var view = rig.OpenMethod(Heal);
        rig.Editor.OpenHookCommand.Execute(NavigationRig.HealHook.Id);
        var editor = (HookEditorViewModel)rig.Editor.SelectedTab!.Content!;
        rig.Runner.Result = new PatchRunResult(
            new PatchReport([new HookResult(NavigationRig.HealHook.Id, "HealHook", HookOutcome.Failed, "boom", Heal.AssemblyName)], []), TimeSpan.Zero);

        await rig.Editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        Assert.Contains("failed", Assert.Single(view.Chain!.Pills).Tags);
        Assert.Contains("failed", Assert.Single(editor.Chain!.Pills).Tags);

        // A tab opened after the run says so too.
        rig.Editor.OpenMethodCommand.Execute(NavigationRig.Update);
        rig.Editor.CloseTabCommand.Execute(rig.Editor.Tabs.Single(static tab => tab.Id == TabId.ForMethod(NavigationRig.Heal)));
        Assert.Contains("failed", Assert.Single(rig.OpenMethod(Heal).Chain!.Pills).Tags);
    });

    [Fact]
    public Task A_picked_statement_of_a_hooked_method_counts_the_body_the_hooks_leave() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        using var previews = new MethodPreviewService(rig.Code);
        using var editor = new EditorViewModel(
            rig.Session, rig.Dialogs, rig.Picker, new FakeWindowService(), rig.Assemblies, new PatchRunner(NullLogger<PatchEngine>.Instance), code: rig.Code, previews: previews);
        var before = Hooks(rig.Session);

        // The instruction of the game method a view asks for: the first one of "return Health".
        await editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, 6));

        Assert.Null(editor.Error);
        var added = Assert.IsType<SimpleHook>(AddedSince(rig.Session, before));
        Assert.Equal(IndexBase.Modified, added.IndexBase);
        var preview = (await previews.PreviewAsync(rig.Session, rig.GameFolder, Heal, added.Id, Token)).Preview!;
        Assert.True(added.InjectionIndex > 6);
        Assert.Equal(6, preview.Rows[added.InjectionIndex].OriginalIndex);

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Empty(editor.PatchRun.FailedHooks);
        Assert.Equal(0, editor.PatchRun.Problems);
    });

    [Fact]
    public Task A_picked_statement_that_cannot_be_counted_after_the_hooks_makes_no_hook() => UiThread.RunAsync(async () =>
    {
        // This editor has no preview service, so it cannot count the body the hook on Heal leaves.
        using var rig = await NavigationRig.CreateAsync();
        var project = rig.Session.Project;

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, 6));

        Assert.StartsWith("No hook was made: ", rig.Editor.Error, StringComparison.Ordinal);
        Assert.Same(project, rig.Session.Project);
        Assert.Empty(rig.Editor.Tabs);
    });

    [Fact]
    public Task A_project_that_changes_while_the_place_is_found_makes_no_hook() => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        using var real = new MethodPreviewService(rig.Code);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource();
        var previews = new FakeMethodPreviewService
        {
            OnPreview = async (session, folder, method, before, token) =>
            {
                var previewed = await real.PreviewAsync(session, folder, method, before, token);
                asked.SetResult();
                await gate.Task;

                return previewed;
            },
        };
        using var editor = new EditorViewModel(
            rig.Session, rig.Dialogs, rig.Picker, new FakeWindowService(), rig.Assemblies, rig.Runner, code: rig.Code, previews: previews);
        var before = Hooks(rig.Session);

        var hooking = editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, 6));
        await asked.Task;
        Assert.True(editor.ApplyEdit("Rename", current => HookEdits.UpdateSimple(current, NavigationRig.HealHook.Id, static hook => hook with { Name = "Other" })));
        gate.SetResult();
        await hooking;

        Assert.StartsWith("No hook was made: ", editor.Error, StringComparison.Ordinal);
        Assert.Equal(before.Length, Hooks(rig.Session).Length);
    });

    [Theory]
    [InlineData("disabled")]
    [InlineData("flagged")]
    [InlineData("changes nothing")]
    public Task Behind_hooks_that_change_nothing_a_picked_statement_counts_the_game_method(string what) => UiThread.RunAsync(async () =>
    {
        using var rig = await NavigationRig.CreateAsync();
        rig.Session.Apply("earlier", project => what switch
        {
            "disabled" => HookEdits.UpdateSimple(project, NavigationRig.HealHook.Id, static hook => hook with { Disabled = true }),
            "flagged" => HookEdits.UpdateSimple(project, NavigationRig.HealHook.Id, static hook => hook with { Flagged = true }),
            _ => HookEdits.ConvertToModify(project, NavigationRig.HealHook.Id, [], 0),
        });
        var before = Hooks(rig.Session);
        if (what == "changes nothing")
        {
            Assert.Empty(Assert.IsType<ModifyHook>(Assert.Single(before, static hook => hook.Name == "HealHook")).Instructions);
        }

        await rig.Editor.HookThisMethodCommand.ExecuteAsync(new HookRequestedEventArgs(Heal, 6));

        Assert.Null(rig.Editor.Error);
        var added = AddedSince(rig.Session, before);
        var place = added is ModifyHook modify ? (modify.InjectionIndex, modify.IndexBase) : (((SimpleHook)added).InjectionIndex, ((SimpleHook)added).IndexBase);
        Assert.Equal((6, IndexBase.Original), place);
    });
}
