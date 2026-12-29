using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// <see cref="HookEdits.AddToMethod"/> on a method that has hooks: the new hook is added after the last one that is applied.
/// </summary>
public sealed class HookEditsChainTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Hurt { get; } = new(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt);

    private static MethodKey Init { get; } = new(EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);

    public void Dispose() => _temp.Dispose();

    private static SimpleHook OnInit(string name, int order) =>
        EditorCorpus.Simple(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Init) with { Order = order, IndexBase = IndexBase.Original };

    private static IEnumerable<HookDefinition> All(Project project) =>
        project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks);

    private static HookDefinition Get(Project project, HookId id) => All(project).Single(hook => hook.Id == id);

    private static HookDefinition? Last(Project project, MethodKey key) => MethodHooks.LastApplied(new LayerMerger().Merge(project), key);

    // The names of the hooks of a method, in the order the patch engine applies them.
    private static string[] Order(Project project, MethodKey key) =>
        [.. MethodHooks.Applied(new LayerMerger().Merge(project), key).Select(static hook => hook.Name)];

    private static (Project Project, HookDefinition Added) Add(Project project, MethodKey key)
    {
        var (next, id) = HookEdits.AddToMethod(project, key, new NewHookPlace(0, IndexBase.Modified), "the hash", Last(project, key), project.Layers.Length - 1);

        return (next, Get(next, id));
    }

    [Fact]
    public void A_hook_added_after_another_builds_on_it_and_applies_right_after_it()
    {
        // The hooks of two methods, listed between each other, and chains on both.
        var project = HookChains.Project(
            [HookChains.On("A"), OnInit("X", 1), HookChains.On("B", "A", 2), OnInit("Y", 3), HookChains.On("C", order: 4)],
            [OnInit("Z", 0)]);
        var hurt = Order(project, Hurt);
        var init = Order(project, Init);
        Assert.Equal("C", Last(project, Hurt)!.Name);

        var (next, id) = HookEdits.AddToMethod(project, Hurt, new NewHookPlace(5, IndexBase.Modified), "the hash", Last(project, Hurt), 1);

        var added = Assert.IsType<SimpleHook>(Get(next, id));
        Assert.Equal("C", added.BaseHookName);
        Assert.Equal(5, added.InjectionIndex);
        Assert.Equal(IndexBase.Modified, added.IndexBase);
        Assert.Equal("the hash", added.MsilHash);
        Assert.Equal([.. hurt, added.Name], Order(next, Hurt));
        Assert.Equal(init, Order(next, Init));

        // And once more, on the chain that now has two clones.
        var (again, second) = Add(next, Hurt);
        Assert.Equal(added.Name, second.BaseHookName);
        Assert.Equal([.. hurt, added.Name, second.Name], Order(again, Hurt));
        Assert.Equal(init, Order(again, Init));
    }

    [Fact]
    public void It_has_the_kind_of_the_hook_before_it_and_none_of_its_settings()
    {
        var simple = HookChains.On("A") with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "a0, a1",
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            Description = "Said",
            InjectionIndex = 4,
            ContextFingerprint = "print",
        };
        var modify = EditorCorpus.Modify("M", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { RemoveCount = 1, Description = "Said", IndexBase = IndexBase.Original };
        var init = EditorCorpus.InitOxide("I", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { IndexBase = IndexBase.Original };

        var (_, afterSimple) = Add(HookChains.Project(simple), Hurt);
        var (_, afterModify) = Add(HookChains.Project(modify), Hurt);
        var (_, afterInit) = Add(HookChains.Project(init), Hurt);

        foreach (var added in new[] { afterSimple, afterInit })
        {
            var hook = Assert.IsType<SimpleHook>(added);
            Assert.Equal(ReturnBehavior.Continue, hook.ReturnBehavior);
            Assert.Equal(ArgumentBehavior.None, hook.ArgumentBehavior);
            Assert.Equal(string.Empty, hook.ArgumentString);
            Assert.Null(hook.Description);
            Assert.Null(hook.ContextFingerprint);
            Assert.False(hook.Flagged);
            Assert.False(hook.Disabled);
            Assert.Equal(0, hook.InjectionIndex);
        }

        var empty = Assert.IsType<ModifyHook>(afterModify);
        Assert.Empty(empty.Instructions);
        Assert.Equal(0, empty.RemoveCount);
        Assert.Equal(0, empty.InjectionIndex);
        Assert.Equal(IndexBase.Modified, empty.IndexBase);
        Assert.Null(empty.Description);
        Assert.Equal("M", empty.BaseHookName);
    }

    [Fact]
    public Task It_takes_the_category_of_the_main_hook_and_is_listed_under_it() => UiThread.RunAsync(async () =>
    {
        // The hook the new one builds on still says another category: the chain's category is that of its first hook.
        var project = HookChains.Project(
            HookChains.On("A") with { Category = "Player" },
            HookChains.On("B", "A", 1) with { Category = "Stale" });
        var (next, added) = Add(project, Hurt);
        Assert.Equal("Player", added.Category);

        using var list = new HookListViewModel(await EditorCorpus.OpenAsync(_temp, next, ct: Token));
        var row = list.Items.Single(item => item.Id == added.Id);
        Assert.Equal("Player", row.CategoryGroup);
        Assert.True(row.IsNested);

        var (_, loose) = Add(HookChains.Project(HookChains.On("A")), Hurt);
        Assert.Null(loose.Category);
    });

    [Fact]
    public void Its_names_are_the_old_ones_with_a_suffix()
    {
        var first = HookChains.On("OnPlayerAttack") with { HookName = "OnPlayerAttack" };

        var (one, added) = Add(HookChains.Project(first), Hurt);
        var (two, again) = Add(one, Hurt);
        var (_, third) = Add(two, Hurt);

        Assert.Equal("OnPlayerAttack [patch]", added.Name);
        Assert.Equal("OnPlayerAttack [patch]", added.HookName);
        Assert.Equal("OnPlayerAttack [patch] (2)", again.Name);
        Assert.Equal("OnPlayerAttack [patch]", again.HookName);
        Assert.Equal("OnPlayerAttack [patch] (3)", third.Name);
        Assert.Equal("OnPlayerAttack [patch]", third.HookName);
        Assert.Equal(HookId.From(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt, "OnPlayerAttack [patch]"), added.Id);

        // The hook it calls may be named apart from the hook: each takes its own suffix.
        var (_, apart) = Add(HookChains.Project(HookChains.On("Unique") with { HookName = "OnCalled" }), Hurt);
        Assert.Equal("Unique [patch]", apart.Name);
        Assert.Equal("OnCalled [patch]", apart.HookName);

        // The first hook of a method is named after the method, as before.
        var (_, lone) = Add(HookChains.Project(), Hurt);
        Assert.Equal("OnHurt", lone.Name);
        Assert.Equal("OnHurt", lone.HookName);
    }

    [Fact]
    public void A_name_that_a_hook_names_as_its_base_is_not_given_to_the_new_one()
    {
        // The hook that "A [patch] (2)" builds on is gone: taking its name would have the two build on each other.
        var lost = HookChains.Project(HookChains.On("A"), HookChains.On("A [patch] (2)", "A [patch]", 1));

        var (next, added) = Add(lost, Hurt);

        Assert.Equal("A [patch] (3)", added.Name);
        Assert.Equal("A [patch] (2)", added.BaseHookName);
        Assert.DoesNotContain(new LayerMerger().Merge(next).Diagnostics, static each => each.Code == DiagnosticCodes.BaseHookCycle);
        Assert.Equal(["A", "A [patch] (2)", "A [patch] (3)"], Order(next, Hurt));
        Assert.Equal("A [patch] (3)", Last(next, Hurt)!.Name);

        // Nor does the first hook of a method take the name that a flagged one waits for.
        var flagged = HookChains.Project(HookChains.On("B", "OnHurt") with { Flagged = true });
        var (_, first) = Add(flagged, Hurt);
        Assert.Equal("OnHurt (2)", first.Name);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("flagged")]
    public void A_hook_that_is_not_applied_and_now_comes_before_the_chain_is_named(string state)
    {
        HookDefinition Off(HookDefinition hook) => state == "disabled" ? hook with { Disabled = true } : hook with { Flagged = true };

        // Y is listed behind A, which the new hook builds on: the chain goes where the new hook is listed, behind Y.
        var project = HookChains.Project(HookChains.On("A"), Off(HookChains.On("Y", order: 1)));
        var (next, _) = Add(project, Hurt);
        Assert.Equal("Y", Assert.Single(MethodHooks.MovedAhead(project, next, Hurt)).Name);

        // One that was listed before the chain stays where it was, and so does a clone of the chain's last hook.
        var ahead = HookChains.Project(Off(HookChains.On("Y")), HookChains.On("A", order: 1));
        Assert.Empty(MethodHooks.MovedAhead(ahead, Add(ahead, Hurt).Project, Hurt));
        var cloned = HookChains.Project(HookChains.On("A"), Off(HookChains.On("Y", "A", 1)));
        Assert.Empty(MethodHooks.MovedAhead(cloned, Add(cloned, Hurt).Project, Hurt));

        // Without an applied hook the new one has no base and moves nothing.
        var alone = HookChains.Project(Off(HookChains.On("Y")));
        Assert.Empty(MethodHooks.MovedAhead(alone, Add(alone, Hurt).Project, Hurt));
    }

    [Fact]
    public void Adding_after_a_hook_in_a_later_layer_file_never_puts_the_new_one_before_it()
    {
        var project = HookChains.Project([HookChains.On("A")], [HookChains.On("B")]);

        // Asked for the first layer file, which is before that of the last hook.
        var (next, id) = HookEdits.AddToMethod(project, Hurt, new NewHookPlace(0, IndexBase.Original), "h", Last(project, Hurt), 0);

        Assert.Equal(project.Layers[0], next.Layers[0]);
        Assert.Contains(next.Layers[1].Manifests[0].Hooks, hook => hook.Id == id);
        Assert.Equal(["A", "B", "B [patch]"], Order(next, Hurt));

        // Asked for a later file than that of the last hook, it goes there.
        var lower = HookChains.Project([HookChains.On("A")], []);
        var (later, laterId) = HookEdits.AddToMethod(lower, Hurt, new NewHookPlace(0, IndexBase.Original), "h", Last(lower, Hurt), 1);
        Assert.Contains(later.Layers[1].Manifests.Single().Hooks, hook => hook.Id == laterId);
        Assert.Equal(["A", "A [patch]"], Order(later, Hurt));
    }

    [Fact]
    public void Without_an_applied_hook_it_has_no_base()
    {
        // A flagged hook, a clone of it, and a disabled hook: the patch engine applies none of them.
        var project = HookChains.Project(
            HookChains.On("A") with { Flagged = true },
            HookChains.On("B", "A", 1),
            HookChains.On("C", order: 2) with { Disabled = true });

        Assert.Null(Last(project, Hurt));
        var (_, added) = Add(project, Hurt);

        Assert.Null(added.BaseHookName);
        Assert.Equal("OnHurt", added.Name);

        // The hook before them is the one it builds on.
        var mixed = HookChains.Project(
            HookChains.On("A"),
            HookChains.On("B", order: 1) with { Flagged = true },
            HookChains.On("C", "B", 2),
            HookChains.On("D", order: 3) with { Disabled = true });
        Assert.Equal("A", Last(mixed, Hurt)!.Name);
    }

    [Theory]
    [InlineData("one hook")]
    [InlineData("chain")]
    [InlineData("clone elsewhere")]
    [InlineData("two files")]
    public async Task The_export_of_a_project_with_an_added_hook_keeps_it_or_says_why(string shape)
    {
        var project = shape switch
        {
            "one hook" => HookChains.Project(HookChains.On("A")),
            "chain" => HookChains.Project(
                HookChains.On("A"), HookChains.On("B", "A", 1) with { IndexBase = IndexBase.Modified }, HookChains.On("C", "B", 2) with { IndexBase = IndexBase.Modified }),
            "clone elsewhere" => HookChains.Project(HookChains.On("A"), HookChains.On("B", "A", 1) with { Flagged = true }),
            _ => HookChains.Project([HookChains.On("A")], [HookChains.On("B")]),
        };
        var (next, added) = Add(project, Hurt);
        var path = _temp.Combine(shape + ".opj");

        var diagnostics = await ProjectFile.ExportLegacyAsync(path, new LayerMerger().Merge(next), Token);

        var written = await ProjectFile.LoadDocumentAsync(path, Token);
        var kept = All(written.Project!).SingleOrDefault(hook => hook.Name == added.Name);
        if (kept is null)
        {
            Assert.Contains(diagnostics, each => each.Code == DiagnosticCodes.LegacyExportHookSkipped && each.Hook == added.Id);
        }
        else
        {
            Assert.Equal(added.BaseHookName, kept.BaseHookName);
        }

        // With nothing in its way it is kept, link and all.
        if (shape is "one hook" or "chain")
        {
            Assert.NotNull(kept);
        }
    }

    [Fact]
    public void AddToMethod_refuses_a_layer_file_that_is_not_there()
    {
        var project = HookChains.Project(HookChains.On("A"));

        Assert.Throws<ArgumentOutOfRangeException>(() => HookEdits.AddToMethod(project, Hurt, new NewHookPlace(0, IndexBase.Original), "h", null, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => HookEdits.AddToMethod(project, Hurt, new NewHookPlace(0, IndexBase.Original), "h", null, -1));
    }
}
