using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// <see cref="HookEdits.AddToMethod"/> on a method without hooks: a new Simple hook made from a method of the game.
/// </summary>
public sealed class HookEditsAddTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Hurt { get; } = new(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt);

    private static MethodSignature Heal { get; } = new(MethodExposure.Public, "System.Int32", "Heal", ["System.Int32"]);

    public void Dispose() => _temp.Dispose();

    private static (Project Project, HookId Id) Add(Project project, MethodKey key, int instructionIndex, string msilHash) =>
        HookEdits.AddToMethod(project, key, new NewHookPlace(instructionIndex, IndexBase.Original), msilHash, null, (project?.Layers.Length ?? 0) - 1);

    private static SimpleHook Added(Project project, HookId id) =>
        Assert.IsType<SimpleHook>(project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Id == id));

    private static Project OneLayer(params HookDefinition[] hooks) =>
        new("One", "game", null, [new Layer("base", LayerRole.Base, false, null, [new Manifest(EditorCorpus.Main, [.. hooks], [], [])])]);

    [Fact]
    public void AddToMethod_creates_a_unique_named_Simple_hook_in_the_top_layer_with_the_defaults_above()
    {
        var project = EditorCorpus.Project();
        var key = new MethodKey(EditorCorpus.Main, "BasePlayer", Heal);

        var (first, firstId) = Add(project, key, 7, "the hash");
        var (second, secondId) = Add(first, key, 0, "the hash");

        var hook = Added(second, firstId);
        var expected = new SimpleHook(
            HookId.From(EditorCorpus.Main, "BasePlayer", Heal, "OnHeal"), "OnHeal", "OnHeal", null, null, EditorCorpus.Main, "BasePlayer", Heal, "the hash",
            false, null, null, 1, null)
        {
            InjectionIndex = 7,
            IndexBase = IndexBase.Original,
            ReturnBehavior = ReturnBehavior.Continue,
            ArgumentBehavior = ArgumentBehavior.None,
            ArgumentString = string.Empty,
        };
        Assert.Equal(expected, hook);

        var again = Added(second, secondId);
        Assert.Equal("OnHeal (2)", again.Name);
        Assert.Equal("OnHeal", again.HookName);
        Assert.Equal(HookId.From(EditorCorpus.Main, "BasePlayer", Heal, "OnHeal (2)"), secondId);
        Assert.Equal(2, again.Order);
        Assert.NotEqual(firstId, secondId);

        // Both are in the top layer, after what it had; the layer below is the same instance.
        var top = Assert.Single(second.Layers[^1].Manifests);
        Assert.Equal([EditorCorpus.PlayerKilled.Id, firstId, secondId], top.Hooks.Select(static h => h.Id));
        Assert.Equal(project.Layers[0], second.Layers[0]);

        // The input is not changed.
        Assert.Single(project.Layers[^1].Manifests.Single().Hooks);
    }

    [Theory]
    [InlineData("BasePlayer", ".ctor", "OnBasePlayerCtor")]
    [InlineData("BasePlayer", ".cctor", "OnBasePlayerCctor")]
    [InlineData("Game.World.BasePlayer", ".ctor", "OnBasePlayerCtor")]
    [InlineData("Game.World/Slot", ".cctor", "OnSlotCctor")]
    [InlineData("Game.Pool`1", ".ctor", "OnPoolCtor")]
    [InlineData("Game.World/<>c", ".cctor", "OnCCctor")]
    public void AddToMethod_names_a_hook_on_a_constructor_after_its_type(string type, string method, string expected)
    {
        var exposure = method == ".cctor" ? MethodExposure.Private : MethodExposure.Public;
        var key = new MethodKey(EditorCorpus.Main, type, new MethodSignature(exposure, "System.Void", method, []));

        var (first, firstId) = Add(OneLayer(), key, 0, "h");
        var (second, secondId) = Add(first, key, 0, "h");

        var hook = Added(second, firstId);
        Assert.Equal(expected, hook.Name);
        Assert.Equal(expected, hook.HookName);
        Assert.Equal(method, hook.Signature.Name);
        Assert.Equal(expected + " (2)", Added(second, secondId).Name);
        Assert.Equal(expected, Added(second, secondId).HookName);
    }

    [Fact]
    public void AddToMethod_takes_the_order_after_the_highest_order_of_the_whole_layer()
    {
        var project = new Project("Orders", "game", null,
        [
            new Layer("base", LayerRole.Base, false, null,
            [
                new Manifest(EditorCorpus.Main, [EditorCorpus.PlayerHurt with { Order = 4 }], [], []),
                new Manifest(EditorCorpus.Other, [EditorCorpus.EntitySpawned with { Order = 9 }], [], []),
            ]),
        ]);

        var (next, id) = Add(project, Hurt, 0, "h");

        Assert.Equal(10, Added(next, id).Order);
        var (empty, emptyId) = Add(OneLayer(), Hurt, 0, "h");
        Assert.Equal(0, Added(empty, emptyId).Order);
    }

    [Fact]
    public void AddToMethod_takes_a_name_no_hook_of_any_layer_has()
    {
        // The name is taken in the lower layer and, as "(2)", in the top one.
        var lower = EditorCorpus.Simple("OnHurt", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);
        var upper = EditorCorpus.Simple("OnHurt (2)", EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);
        var project = new Project("Names", "game", null,
        [
            new Layer("base", LayerRole.Base, false, null, [new Manifest(EditorCorpus.Main, [lower], [], [])]),
            new Layer("custom", LayerRole.Custom, false, null, [new Manifest(EditorCorpus.Other, [upper], [], [])]),
        ]);

        var (next, id) = Add(project, Hurt, 0, "h");

        Assert.Equal("OnHurt (3)", Added(next, id).Name);
    }

    [Fact]
    public void AddToMethod_does_not_reuse_the_identity_of_a_hook_that_was_renamed()
    {
        // A hook made here as "OnHurt" and renamed afterwards keeps its id.
        var (made, id) = Add(OneLayer(), Hurt, 0, "h");
        var renamed = HookEdits.UpdateSimple(made, id, static hook => hook with { Name = "Renamed" });

        var (next, newId) = Add(renamed, Hurt, 0, "h");

        Assert.NotEqual(id, newId);
        Assert.Equal("OnHurt (2)", Added(next, newId).Name);
        Assert.Equal("Renamed", Added(next, id).Name);
    }

    [Fact]
    public void AddToMethod_into_an_assembly_the_layer_has_no_manifest_for_creates_it()
    {
        var key = new MethodKey(EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);

        var (next, id) = Add(EditorCorpus.Project(), key, 0, "h");

        var manifests = next.Layers[^1].Manifests;
        Assert.Equal([EditorCorpus.Main, EditorCorpus.Other], manifests.Select(static manifest => manifest.AssemblyName));
        var created = manifests[1];
        Assert.Equal(id, Assert.Single(created.Hooks).Id);
        Assert.False(created.Modifiers.IsDefault);
        Assert.Empty(created.Modifiers);
        Assert.False(created.Fields.IsDefault);
        Assert.Empty(created.Fields);
        Assert.Equal(EditorCorpus.Other, Added(next, id).AssemblyName);
    }

    [Fact]
    public void AddToMethod_uses_the_spelling_of_the_manifest_the_layer_already_has()
    {
        var key = new MethodKey(EditorCorpus.Main.ToUpperInvariant(), "BasePlayer", Heal);

        var (next, id) = Add(EditorCorpus.Project(), key, 0, "h");

        Assert.Equal(EditorCorpus.Main, Assert.Single(next.Layers[^1].Manifests).AssemblyName);
        Assert.Equal(EditorCorpus.Main, Added(next, id).AssemblyName);
    }

    [Fact]
    public async Task AddToMethod_then_undo_removes_the_hook_and_the_manifest_it_created()
    {
        var session = await EditorCorpus.OpenAsync(_temp, ct: Token);
        var before = session.Project;
        var key = new MethodKey(EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);

        session.Apply("Hook Spawn", project => Add(project, key, 0, "h").Project);
        Assert.Equal(2, session.Project.Layers[^1].Manifests.Length);

        Assert.True(session.Undo());

        Assert.Equal(before, session.Project);
        Assert.Single(session.Project.Layers[^1].Manifests);
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public void AddToMethod_passes_over_a_read_only_layer_and_refuses_when_no_layer_can_be_written()
    {
        var locked = EditorCorpus.Project();
        locked = locked with { Layers = locked.Layers.SetItem(1, locked.Layers[1] with { ReadOnly = true }) };

        var (next, id) = Add(locked, Hurt, 0, "h");

        Assert.Contains(next.Layers[0].Manifests[0].Hooks, hook => hook.Id == id);
        Assert.Equal(locked.Layers[1], next.Layers[1]);

        var allLocked = locked with { Layers = locked.Layers.SetItem(0, locked.Layers[0] with { ReadOnly = true }) };
        var error = Assert.Throws<InvalidOperationException>(() => Add(allLocked, Hurt, 0, "h"));
        Assert.Contains("read-only", error.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => Add(allLocked with { Layers = [] }, Hurt, 0, "h"));
    }

    [Theory]
    [InlineData("", "BasePlayer")]
    [InlineData("  ", "BasePlayer")]
    [InlineData(EditorCorpus.Main, "")]
    [InlineData(EditorCorpus.Main, " ")]
    [InlineData(null, "BasePlayer")]
    [InlineData(EditorCorpus.Main, null)]
    public void AddToMethod_refuses_a_key_with_a_blank_assembly_or_type(string? assembly, string? type)
    {
        var key = new MethodKey(assembly!, type!, EditorCorpus.Hurt);

        Assert.ThrowsAny<ArgumentException>(() => Add(EditorCorpus.Project(), key, 0, "h"));
    }

    [Fact]
    public void AddToMethod_refuses_missing_arguments_and_a_negative_index()
    {
        var project = EditorCorpus.Project();

        Assert.Throws<ArgumentNullException>(() => Add(null!, Hurt, 0, "h"));
        Assert.Throws<ArgumentNullException>(() => Add(project, new MethodKey(EditorCorpus.Main, "BasePlayer", null!), 0, "h"));
        Assert.Throws<ArgumentNullException>(() => Add(project, Hurt, 0, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => Add(project, Hurt, -1, "h"));
    }
}
