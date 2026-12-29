using Oxide.Patcher.App.Support;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// A hook in another layer file: an override of it in a later one, and moving one that is not saved yet.
/// </summary>
public sealed class HookEditsLayerTests
{
    private static HookId Id(string name) => HookChains.On(name).Id;

    private static Project Project(params HookDefinition[][] files) =>
        new("Layers", @"C:\Game\Managed", null,
        [
            .. files.Select(static (hooks, index) => new Layer(
                "file" + index,
                LayerRole.Base,
                false,
                "build-1",
                hooks.Length == 0 ? [] : [new Manifest(EditorCorpus.Main, [.. hooks], [], [])])),
        ]);

    private static HookDefinition[] In(Project project, int layer) => [.. project.Layers[layer].Manifests.SelectMany(static manifest => manifest.Hooks)];

    private static string[] Names(Project project, int layer) => [.. In(project, layer).Select(static hook => hook.Name)];

    private static string[] Order(Project project) =>
        [.. new LayerMerger().Merge(project).Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook.Name)];

    private static ResolvedHook Resolved(Project project, string name) =>
        Assert.Single(new LayerMerger().Merge(project).Manifests.SelectMany(static manifest => manifest.Hooks), resolved => resolved.Hook.Name == name);

    // --------------------------------------------------------------------------------------------------------------------------- overrides

    [Fact]
    public void An_override_leaves_the_earlier_file_as_it_is_and_takes_the_hooks_place_in_the_order()
    {
        var project = Project([HookChains.On("A"), HookChains.On("B", order: 1), HookChains.On("C", order: 2)], [HookChains.On("X")], []);

        var result = HookEdits.AddOverride(project, Id("B"), 2);

        Assert.Equal(project.Layers[0], result.Layers[0]);
        Assert.Equal(project.Layers[1], result.Layers[1]);
        Assert.Equal(In(project, 0)[1], Assert.Single(In(result, 2)));
        Assert.Equal(Order(project), Order(result));
        Assert.Equal((2, 0), (Resolved(result, "B").LayerIndex, Resolved(result, "B").OverriddenLayerIndex));
    }

    [Fact]
    public void The_override_copies_the_version_that_applies()
    {
        var project = Project([HookChains.On("A")], [HookChains.On("A") with { InjectionIndex = 5 }], []);

        var result = HookEdits.AddOverride(project, Id("A"), 2);

        Assert.Equal(5, Assert.IsType<SimpleHook>(Assert.Single(In(result, 2))).InjectionIndex);
        Assert.Equal(project.Layers[1], result.Layers[1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void An_override_goes_only_into_a_later_file(int target)
    {
        var project = Project([HookChains.On("A")], [HookChains.On("A")], []);

        Assert.Throws<InvalidOperationException>(() => HookEdits.AddOverride(project, Id("A"), target));
    }

    [Fact]
    public void An_override_does_not_go_into_a_read_only_file_or_one_that_is_not_there()
    {
        var project = Project([HookChains.On("A")], []);
        var locked = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { ReadOnly = true }) };

        Assert.Throws<InvalidOperationException>(() => HookEdits.AddOverride(locked, Id("A"), 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => HookEdits.AddOverride(project, Id("A"), 2));
    }

    [Fact]
    public void Deleting_the_override_brings_the_earlier_version_back()
    {
        var project = Project([HookChains.On("A"), HookChains.On("B", order: 1)], []);
        var overridden = HookEdits.UpdateSimple(HookEdits.AddOverride(project, Id("A"), 1), Id("A"), static hook => hook with { InjectionIndex = 5 });

        var result = HookEdits.RemoveHook(overridden, Id("A"));

        Assert.Equal(project.Layers[0], result.Layers[0]);
        Assert.Empty(In(result, 1));
        Assert.Equal((0, null), (Resolved(result, "A").LayerIndex, Resolved(result, "A").OverriddenLayerIndex));
    }

    // --------------------------------------------------------------------------------------------------------------------------- moving

    [Fact]
    public void A_moved_hook_leaves_its_file_and_is_listed_last_in_the_other()
    {
        var project = Project([HookChains.On("A", order: 7)], [HookChains.On("B")]);

        var there = HookEdits.MoveToLayer(project, Id("B"), 0);

        Assert.Equal(["A", "B"], Names(there, 0));
        Assert.Empty(In(there, 1));
        Assert.Equal(8, In(there, 0)[1].Order);
        Assert.Equal(In(project, 1)[0] with { Order = 8 }, In(there, 0)[1]);

        // A file that is left with nothing for the assembly has no manifest for it, as before the hook was put there.
        Assert.Empty(there.Layers[1].Manifests);
        Assert.Same(there, HookEdits.MoveToLayer(there, Id("B"), 0));
    }

    [Fact]
    public void A_hook_does_not_move_before_what_it_builds_on_or_past_what_builds_on_it()
    {
        var project = Project([], [HookChains.On("A")], [HookChains.On("B", "A")], [HookChains.On("C", "B")], []);

        Assert.Equal((1, 3), HookEdits.LayersFor(project, Id("B")));
        Assert.Equal((0, 2), HookEdits.LayersFor(project, Id("A")));
        Assert.Equal((2, 4), HookEdits.LayersFor(project, Id("C")));
        Assert.Throws<InvalidOperationException>(() => HookEdits.MoveToLayer(project, Id("B"), 0));
        Assert.Throws<InvalidOperationException>(() => HookEdits.MoveToLayer(project, Id("B"), 4));
    }

    [Fact]
    public void A_hook_with_versions_in_two_files_is_not_moved()
    {
        var project = Project([HookChains.On("A")], [HookChains.On("A") with { InjectionIndex = 5 }], []);

        Assert.Throws<InvalidOperationException>(() => HookEdits.MoveToLayer(project, Id("A"), 2));
    }

    // The base is found by its name in the hook's own assembly.
    [Fact]
    public void A_hook_of_another_assembly_does_not_hold_a_hook_back()
    {
        var other = EditorCorpus.Simple("A", EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);
        var project = Project([HookChains.On("B", "A")], [other]);

        Assert.Equal((0, 1), HookEdits.LayersFor(project, Id("B")));
    }
}
