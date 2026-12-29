using Oxide.Patcher.App.Support;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// Removing a hook and flagging one.
/// </summary>
public sealed class HookEditsRemoveTests
{
    private static HookDefinition[] Hooks(Project project, int layer = 0) => [.. project.Layers[layer].Manifests.SelectMany(static manifest => manifest.Hooks)];

    private static string?[] Bases(Project project, int layer = 0) => [.. Hooks(project, layer).Select(static hook => hook.BaseHookName)];

    private static void AssertNoMissingBase(Project project) =>
        Assert.DoesNotContain(new LayerMerger().Merge(project).Diagnostics, static diagnostic => diagnostic.Code == DiagnosticCodes.MissingBaseHookName);

    [Fact]
    public void Removing_a_hook_keeps_its_neighbours_and_their_order()
    {
        var project = HookChains.Project(HookChains.On("A"), HookChains.On("B", order: 1), HookChains.On("C", order: 2));
        var before = Hooks(project);

        var result = HookEdits.RemoveHook(project, before[1].Id);

        var after = Hooks(result);
        Assert.Equal(2, after.Length);
        Assert.Same(before[0], after[0]);
        Assert.Same(before[2], after[1]);
        Assert.Equal(3, Hooks(project).Length);
    }

    [Fact]
    public void Removing_a_hook_in_the_middle_of_a_chain_links_the_next_one_to_the_one_before()
    {
        var chain = HookChains.Chain(3);
        var project = HookChains.Project(chain);

        var result = HookEdits.RemoveHook(project, chain[1].Id);

        Assert.Equal([null, "A"], Bases(result));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void A_later_hook_in_another_layer_file_is_linked_to_the_one_before_too()
    {
        var chain = HookChains.Chain(3);
        var project = HookChains.Project([chain[0], chain[1]], [chain[2]]);

        var result = HookEdits.RemoveHook(project, chain[1].Id);

        Assert.Equal(["A"], Bases(result, 1));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void Removing_the_first_of_a_chain_makes_the_next_one_stand_alone()
    {
        var chain = HookChains.Chain(3);
        var project = HookChains.Project(chain);

        var result = HookEdits.RemoveHook(project, chain[0].Id);

        Assert.Equal([null, "B"], Bases(result));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void A_base_that_no_hook_carries_is_not_handed_on()
    {
        var removed = HookChains.On("B", "Gone");
        var project = HookChains.Project(removed, HookChains.On("C", "B", 1));

        var result = HookEdits.RemoveHook(project, removed.Id);

        Assert.Equal([null], Bases(result));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void Removing_an_override_brings_the_hook_under_it_back_and_changes_no_link()
    {
        var chain = HookChains.Chain(3);
        var changed = ((SimpleHook)chain[1]) with { InjectionIndex = 9 };
        var project = HookChains.Project(chain, [changed]);

        var result = HookEdits.RemoveHook(project, changed.Id);

        Assert.Empty(Hooks(result, 1));
        Assert.Equal(Hooks(project), Hooks(result));
        Assert.Equal([null, "A", "B"], Bases(result));
        Assert.Same(chain[1], HookEdits.Find(result, changed.Id)!.Value.Hook);
    }

    [Fact]
    public void Removing_an_override_that_was_matched_by_name_changes_no_link()
    {
        var chain = HookChains.Chain(3);
        var changed = chain[1] with { Id = new HookId("another-id") };
        var project = HookChains.Project(chain, [changed]);

        var result = HookEdits.RemoveHook(project, changed.Id);

        Assert.Equal([null, "A", "B"], Bases(result));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void Removing_an_override_with_another_name_links_the_later_hooks_to_the_name_that_is_back()
    {
        var chain = HookChains.Chain(2);
        var renamed = chain[0] with { Name = "A2" };
        var later = HookChains.On("C", "A2", 2);
        var project = HookChains.Project(chain, [renamed, later]);

        var result = HookEdits.RemoveHook(project, renamed.Id);

        Assert.Equal(["A"], Bases(result, 1));
        AssertNoMissingBase(result);
    }

    [Fact]
    public void Removing_the_Initialize_Oxide_hook_leaves_the_rest_of_the_project()
    {
        var project = EditorCorpus.Project();

        var result = HookEdits.RemoveHook(project, EditorCorpus.ServerInit.Id);

        Assert.Equal(EditorCorpus.Remove(EditorCorpus.ServerInit.Id)(project), result);
    }

    [Fact]
    public void Flagging_and_clearing_sets_the_flag_and_drops_the_reason()
    {
        var project = EditorCorpus.Project();
        var id = EditorCorpus.PlayerHurt.Id;

        var flagged = HookEdits.SetFlag(project, id, true, "Manually flagged.");
        var hook = HookEdits.Find(flagged, id)!.Value.Hook;
        Assert.True(hook.Flagged);
        Assert.Equal("Manually flagged.", hook.FlagReason);
        Assert.Same(flagged, HookEdits.SetFlag(flagged, id, true, "Manually flagged."));

        var cleared = HookEdits.SetFlag(flagged, id, false, "not kept");
        Assert.Null(HookEdits.Find(cleared, id)!.Value.Hook.FlagReason);
        Assert.Equal(project, cleared);
        Assert.Same(project, HookEdits.SetFlag(project, id, false));
    }

    [Fact]
    public void An_unknown_id_throws()
    {
        var project = EditorCorpus.Project();
        var id = new HookId("nothing");

        Assert.Throws<ArgumentException>(() => HookEdits.RemoveHook(project, id));
        Assert.Throws<ArgumentException>(() => HookEdits.SetFlag(project, id, true));
        Assert.Throws<ArgumentNullException>(() => HookEdits.RemoveHook(null!, id));
    }

    [Fact]
    public void A_read_only_layer_is_not_changed()
    {
        var project = EditorCorpus.Project();
        project = project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) };

        Assert.Throws<InvalidOperationException>(() => HookEdits.RemoveHook(project, EditorCorpus.PlayerHurt.Id));
        Assert.Throws<InvalidOperationException>(() => HookEdits.SetFlag(project, EditorCorpus.PlayerHurt.Id, true));
    }
}
