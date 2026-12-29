using System.Collections.Immutable;
using System.Diagnostics;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Layers;

public class LayerMergerTests
{
    private const string _asm = "Assembly-CSharp.dll";

    private static readonly LayerMerger _merger = new();

    // ------------------------------------------------------------------ builders

    private static MethodSignature Sig(string method = "Run") =>
        new(MethodExposure.Public, "System.Void", method, ImmutableArray<string>.Empty);

    private static SimpleHook Hook(
        string name,
        int index = 0,
        int order = 0,
        string type = "Player",
        string method = "Run",
        string asm = _asm,
        string? baseHook = null,
        bool disabled = false,
        string? id = null,
        IndexBase indexBase = IndexBase.Modified,
        string? description = null)
    {
        var signature = Sig(method);

        return new SimpleHook(
            id is null ? HookId.From(asm, type, signature, name) : new HookId(id),
            name,
            name,
            description,
            null,
            asm,
            type,
            signature,
            "hash",
            false,
            null,
            baseHook,
            order,
            null,
            disabled)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
        };
    }

    private static ModifierDefinition Modifier(string type, string name, Exposure exposure = Exposure.Public, string asm = _asm, string signatureName = "")
    {
        var memberName = signatureName.Length > 0 ? signatureName : name;

        return new(
            name,
            asm,
            type,
            ModifierType.Field,
            [exposure],
            new ModifierSignature([Exposure.Private], memberName, "System.Int32", ImmutableArray<string>.Empty),
            string.Empty,
            false,
            null);
    }

    private static NewField Field(string type, string name, string fieldType = "System.Int32", string asm = _asm) =>
        new(name, asm, type, fieldType, false, null);

    private static Manifest ManifestOf(string asm, IEnumerable<HookDefinition>? hooks = null, IEnumerable<ModifierDefinition>? modifiers = null, IEnumerable<NewField>? fields = null) =>
        new(asm, [.. hooks ?? []], [.. modifiers ?? []], [.. fields ?? []]);

    private static Layer LayerOf(string name, LayerRole role, params Manifest[] manifests) =>
        new(name, role, false, null, [.. manifests]);

    private static Layer LayerOf(string name, LayerRole role, params HookDefinition[] hooks) =>
        LayerOf(name, role, ManifestOf(_asm, hooks));

    private static Project ProjectOf(params Layer[] layers) =>
        new("Test", "Managed", null, [.. layers]);

    private static ResolvedManifest Single(ResolvedProject resolved, string asm = _asm) =>
        resolved.Manifests.Single(m => m.AssemblyName == asm);

    private static string[] Names(ResolvedManifest manifest) =>
        [.. manifest.Hooks.Select(static h => h.Hook.Name)];

    private static string Describe(ResolvedProject resolved) =>
        string.Join(
            "\n",
            resolved.Manifests.Select(static m =>
                $"{m.AssemblyName}: hooks=[{string.Join(", ", m.Hooks.Select(static h => $"{h.Hook.Id.Value}@{h.LayerName}"))}] "
                + $"modifiers=[{string.Join(", ", m.Modifiers.Select(static x => $"{x.TypeName}.{x.Name}.{string.Join('/', x.TargetExposure)}"))}] "
                + $"fields=[{string.Join(", ", m.Fields.Select(static f => $"{f.TypeName}.{f.Name}:{f.FieldType}"))}]")
            .Concat(resolved.Diagnostics.Select(static d => $"{d.Code} {d.Severity} {d.Hook?.Value} {d.Message}")));

    // ------------------------------------------------------------------ override

    [Fact]
    public void Higher_layer_hook_with_the_same_key_overrides_the_lower_one()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("OnThing", index: 5, description: "base")),
            LayerOf("custom", LayerRole.Custom, Hook("OnThing", index: 9, description: "custom")));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("custom", only.LayerName);
        Assert.Equal(9, Assert.IsType<SimpleHook>(only.Hook).InjectionIndex);
        Assert.Equal("custom", only.Hook.Description);
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void Same_name_on_another_method_is_matched_by_name_and_re_targets_the_hook()
    {
        // The name is the legacy unique key of a hook in its assembly: a higher-layer hook with an unknown id but a known name is that
        // hook (OXP1106), not a second one.
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("OnThing", method: "A")),
            LayerOf("custom", LayerRole.Custom, Hook("OnThing", method: "B", index: 3)));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("B", only.Hook.Signature.Name);
        Assert.Equal(DiagnosticCodes.HookMatchedByName, Assert.Single(resolved.Diagnostics).Code);
    }

    [Fact]
    public void Override_matches_on_the_stored_id_so_a_hook_can_be_re_targeted_to_another_method()
    {
        var original = Hook("OnThing", method: "Old", index: 1);
        var retargeted = Hook("OnThing", method: "New", index: 4, id: original.Id.Value);
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, original),
            LayerOf("custom", LayerRole.Custom, retargeted));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("New", only.Hook.Signature.Name);
        Assert.Equal("custom", only.LayerName);
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void Hooks_without_a_stored_id_are_matched_on_the_computed_identity_and_get_it_filled_in()
    {
        var lower = Hook("OnThing", index: 1) with { Id = default };
        var higher = Hook("OnThing", index: 2) with { Id = new HookId(string.Empty) };
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, lower),
            LayerOf("custom", LayerRole.Custom, higher));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("custom", only.LayerName);
        Assert.Equal(HookId.From(_asm, "Player", Sig(), "OnThing"), only.Hook.Id);
    }

    [Fact]
    public void An_override_may_move_a_hook_to_another_assembly()
    {
        var original = Hook("OnThing", asm: "A.dll");
        var moved = Hook("OnThing", asm: "B.dll", id: original.Id.Value);
        var project = ProjectOf(
            new Layer("base", LayerRole.Base, false, null, [ManifestOf("A.dll", [original])]),
            new Layer("custom", LayerRole.Custom, false, null, [ManifestOf("B.dll", [moved])]));

        var resolved = _merger.Merge(project);

        Assert.Empty(Single(resolved, "A.dll").Hooks);
        Assert.Equal("custom", Assert.Single(Single(resolved, "B.dll").Hooks).LayerName);
    }

    [Fact]
    public void Assembly_names_are_matched_ignoring_case()
    {
        var project = ProjectOf(
            new Layer("base", LayerRole.Base, false, null, [ManifestOf("assembly-csharp.dll", [Hook("A", asm: "assembly-csharp.dll")])]),
            new Layer("custom", LayerRole.Custom, false, null, [ManifestOf("Assembly-CSharp.dll", [Hook("B", asm: "Assembly-CSharp.dll")])]));

        var resolved = _merger.Merge(project);

        var manifest = Assert.Single(resolved.Manifests);
        Assert.Equal(2, manifest.Hooks.Length);
    }

    // ------------------------------------------------------------------ ordering

    [Fact]
    public void Earlier_layers_apply_first_then_hooks_by_order_then_by_id()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("B2", method: "m2", order: 2), Hook("B0", method: "m0", order: 0), Hook("B1", method: "m1", order: 1)),
            LayerOf("custom", LayerRole.Custom, Hook("C0", method: "c0", order: 0), Hook("C5", method: "c5", order: 5)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["B0", "B1", "B2", "C0", "C5"], Names(Single(resolved)));
        Assert.Equal(["base", "base", "base", "custom", "custom"], Single(resolved).Hooks.Select(static h => h.LayerName));
    }

    [Fact]
    public void Equal_orders_are_ordered_by_the_hook_id()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("Third", method: "a", id: "ccccccccccccccc3"),
            Hook("First", method: "b", id: "aaaaaaaaaaaaaaa1"),
            Hook("Second", method: "c", id: "bbbbbbbbbbbbbbb2")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["First", "Second", "Third"], Names(Single(resolved)));
    }

    [Fact]
    public void A_lower_layer_applies_first_whatever_the_orders_of_its_hooks()
    {
        var project = ProjectOf(
            LayerOf("pack-a", LayerRole.Base, Hook("A", method: "a", order: 9)),
            LayerOf("pack-b", LayerRole.Base, Hook("B", method: "b", order: 0)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["A", "B"], Names(Single(resolved)));
    }

    [Fact]
    public void The_list_decides_the_order_whatever_the_roles_say()
    {
        var project = ProjectOf(
            LayerOf("first", LayerRole.Custom, Hook("A", method: "a", order: 9)),
            LayerOf("second", LayerRole.Base, Hook("B", method: "b", order: 0)));

        Assert.Equal(["A", "B"], Names(Single(_merger.Merge(project))));
    }

    [Fact]
    public void A_later_layer_overrides_an_earlier_one_whatever_the_roles_say()
    {
        var project = ProjectOf(
            LayerOf("first", LayerRole.Custom, Hook("Shared", method: "a", index: 1)),
            LayerOf("second", LayerRole.Base, Hook("Shared", method: "a", index: 7), Hook("Added", method: "b")));

        var hooks = Single(_merger.Merge(project)).Hooks;

        // The override takes the place of what it replaces, so it stays in front of what the later layer adds.
        Assert.Equal(["Shared", "Added"], hooks.Select(static h => h.Hook.Name));
        Assert.Equal(7, Assert.IsType<SimpleHook>(hooks[0].Hook).InjectionIndex);
        Assert.Equal((1, 0), (hooks[0].LayerIndex, hooks[0].OverriddenLayerIndex));
    }

    [Fact]
    public void An_override_takes_the_slot_of_the_hook_it_replaces()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("First", method: "a", order: 0), Hook("Shared", method: "b", order: 1), Hook("Last", method: "c", order: 2)),
            LayerOf("custom", LayerRole.Custom, Hook("Shared", method: "b", order: 9, index: 7), Hook("Added", method: "d", order: 0)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["First", "Shared", "Last", "Added"], Names(Single(resolved)));
        Assert.Equal(["base", "custom", "base", "custom"], Single(resolved).Hooks.Select(static h => h.LayerName));
    }

    [Fact]
    public void An_override_keeps_its_place_before_a_base_sibling_on_the_same_method()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", method: "m", order: 0, index: 1), Hook("B", method: "m", order: 1, index: 4)),
            LayerOf("custom", LayerRole.Custom, Hook("A", method: "m", order: 50, index: 2)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["A", "B"], Names(Single(resolved)));
        Assert.Equal(2, Assert.IsType<SimpleHook>(Single(resolved).Hooks[0].Hook).InjectionIndex);
        Assert.Equal("custom", Single(resolved).Hooks[0].LayerName);
    }

    [Fact]
    public void A_hook_re_enabled_after_being_disabled_takes_the_slot_of_the_original()
    {
        var a = Hook("A", method: "m", order: 0);
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, a, Hook("B", method: "m", order: 1, index: 4)),
            LayerOf("off", LayerRole.Custom, a with { Disabled = true }),
            LayerOf("on", LayerRole.Custom, a with { InjectionIndex = 2, Order = 80 }));

        var resolved = _merger.Merge(project);

        Assert.Equal(["A", "B"], Names(Single(resolved)));
        Assert.Equal("on", Single(resolved).Hooks[0].LayerName);
    }

    [Fact]
    public void A_re_targeted_hook_keeps_the_slot_and_is_ordered_by_it_among_the_hooks_of_its_new_method()
    {
        var a = Hook("A", method: "old", order: 0, index: 1);
        var retargeted = Hook("A", method: "new", order: 70, index: 3, id: a.Id.Value);
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, a, Hook("B", method: "new", order: 1, index: 4), Hook("C", method: "new", order: 2, index: 5)),
            LayerOf("custom", LayerRole.Custom, retargeted));

        var resolved = _merger.Merge(project);

        Assert.Equal(["A", "B", "C"], Names(Single(resolved)));
        Assert.Equal("new", Single(resolved).Hooks[0].Hook.Signature.Name);
    }

    [Fact]
    public void A_new_custom_hook_that_replaces_nothing_sorts_after_the_base_hooks()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("B0", method: "a", order: 5)),
            LayerOf("custom", LayerRole.Custom, Hook("C0", method: "b", order: 0)));

        Assert.Equal(["B0", "C0"], Names(Single(_merger.Merge(project))));
    }

    [Fact]
    public void A_clone_listed_before_its_base_is_still_applied_after_it()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("Clone", method: "m", order: 0, index: 8, baseHook: "Root"),
            Hook("Other", method: "o", order: 1),
            Hook("Root", method: "m", order: 2, index: 2)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["Root", "Clone", "Other"], Names(Single(resolved)));
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_clone_listed_after_its_base_pulls_the_base_to_its_own_position()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("Root", method: "m", order: 0),
            Hook("Other", method: "o", order: 1),
            Hook("Clone", method: "m", order: 2, index: 8, baseHook: "Root")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["Other", "Root", "Clone"], Names(Single(resolved)));
    }

    [Fact]
    public void A_clone_in_a_higher_layer_finds_its_base_in_a_lower_one()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("Root", method: "m")),
            LayerOf("custom", LayerRole.Custom, Hook("Clone", method: "m", index: 4, baseHook: "Root")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["Root", "Clone"], Names(Single(resolved)));
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_clone_chain_is_applied_at_the_position_of_its_last_clone()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("B", method: "m", order: 0, index: 2),
            Hook("X", method: "m", order: 1, index: 3),
            Hook("C", method: "m", order: 2, index: 9, baseHook: "B")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["X", "B", "C"], Names(Single(resolved)));
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_clone_listed_before_its_base_pulls_the_base_to_its_own_position()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("W", method: "w", order: 0),
            Hook("C", method: "m", order: 1, index: 9, baseHook: "B"),
            Hook("X", method: "m", order: 2, index: 3),
            Hook("B", method: "m", order: 3, index: 2)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["W", "B", "C", "X"], Names(Single(resolved)));
    }

    [Fact]
    public void A_chain_of_three_is_contiguous_at_the_position_of_the_last_clone()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("R", method: "m", order: 0, index: 1),
            Hook("X", method: "x", order: 1),
            Hook("M", method: "m", order: 2, index: 5, baseHook: "R"),
            Hook("Y", method: "y", order: 3),
            Hook("L", method: "m", order: 4, index: 9, baseHook: "M"),
            Hook("Z", method: "z", order: 5)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["X", "Y", "R", "M", "L", "Z"], Names(Single(resolved)));
    }

    [Fact]
    public void A_base_with_two_clones_is_applied_once_at_the_first_clone_and_the_second_clone_follows_at_its_own_position()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("B", method: "m", order: 0, index: 1),
            Hook("X", method: "x", order: 1),
            Hook("C1", method: "m", order: 2, index: 5, baseHook: "B"),
            Hook("Y", method: "y", order: 3),
            Hook("C2", method: "m", order: 4, index: 7, baseHook: "B")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["X", "B", "C1", "Y", "C2"], Names(Single(resolved)));
    }

    [Fact]
    public void A_chain_whose_base_is_in_a_lower_layer_keeps_the_base_where_it_is()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("B", method: "m", order: 0), Hook("X", method: "m", order: 1, index: 3)),
            LayerOf("custom", LayerRole.Custom, Hook("C", method: "m", order: 0, index: 9, baseHook: "B")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["B", "X", "C"], Names(Single(resolved)));
    }

    // ------------------------------------------------------------------ custom layers

    [Fact]
    public void Custom_layer_can_add_hooks_modifiers_and_fields_and_disable_a_base_hook()
    {
        var keep = Hook("Keep", method: "keep");
        var drop = Hook("Drop", method: "drop");
        var project = ProjectOf(
            new Layer("base", LayerRole.Base, true, null,
            [
                ManifestOf(_asm, [keep, drop], [Modifier("Player", "health")], [Field("Player", "baseField")]),
            ]),
            new Layer("custom", LayerRole.Custom, false, null,
            [
                ManifestOf(
                    _asm,
                    [Hook("Added", method: "added"), drop with { Disabled = true }],
                    [Modifier("Player", "mana")],
                    [Field("Player", "customField", "System.String")]),
            ]));

        var resolved = _merger.Merge(project);

        var manifest = Single(resolved);
        Assert.Equal(["Keep", "Added"], Names(manifest));
        Assert.Equal(["Player.health", "Player.mana"], manifest.Modifiers.Select(static m => $"{m.TypeName}.{m.Name}"));
        Assert.Equal(["baseField", "customField"], manifest.Fields.Select(static f => f.Name));
        Assert.Empty(resolved.Diagnostics);
    }

    // ------------------------------------------------------------------ identity by name (the id follows the signature)

    // A v1 base layer recomputes the id of a hook from its full signature on every import, so a game update (or a fix of a stale
    // return type) gives the base hook a new id while a custom layer still stores the old one.
    private static (SimpleHook Updated, SimpleHook OldIdentity) SignatureChanged(string name = "OnThing")
    {
        var oldSignature = new MethodSignature(MethodExposure.Public, "System.Int32", "Run", ImmutableArray<string>.Empty);
        var newSignature = Sig();
        var updated = Hook(name, index: 5, description: "base") with { Signature = newSignature, Id = HookId.From(_asm, "Player", newSignature, name) };
        var oldIdentity = Hook(name, index: 9, description: "custom") with { Signature = oldSignature, Id = HookId.From(_asm, "Player", oldSignature, name) };
        Assert.NotEqual(updated.Id, oldIdentity.Id);

        return (updated, oldIdentity);
    }

    [Fact]
    public void A_custom_override_stored_under_the_old_id_still_replaces_a_base_hook_whose_signature_changed()
    {
        var (updated, oldIdentity) = SignatureChanged();
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, updated, Hook("Other", method: "other")),
            LayerOf("custom", LayerRole.Custom, oldIdentity));

        var resolved = _merger.Merge(project);

        var onThing = Assert.Single(Single(resolved).Hooks, static h => h.Hook.Name == "OnThing");
        Assert.Equal("custom", onThing.LayerName);
        Assert.Equal(9, Assert.IsType<SimpleHook>(onThing.Hook).InjectionIndex);
        Assert.Equal(2, Single(resolved).Hooks.Length);
        var warning = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.HookMatchedByName, warning.Code);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal(oldIdentity.Id, warning.Hook);
        Assert.Contains("matched by name", warning.Message, StringComparison.Ordinal);
        Assert.Contains("the id changed because the signature changed", warning.Message, StringComparison.Ordinal);
        Assert.Equal("custom", warning.Source);
    }

    [Fact]
    public void A_custom_disable_stored_under_the_old_id_still_removes_a_base_hook_whose_signature_changed()
    {
        var (updated, oldIdentity) = SignatureChanged();
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, updated),
            LayerOf("custom", LayerRole.Custom, oldIdentity with { Disabled = true }));

        var resolved = _merger.Merge(project);

        Assert.Empty(Single(resolved).Hooks);
        var warning = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.HookMatchedByName, warning.Code);
        Assert.DoesNotContain(resolved.Diagnostics, static d => d.Code == DiagnosticCodes.OverrideOfMissingHook);
    }

    [Fact]
    public void A_hook_matched_by_name_keeps_the_slot_of_the_hook_it_replaces_and_can_be_re_enabled_by_the_old_id()
    {
        var (updated, oldIdentity) = SignatureChanged();
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("First", method: "first", order: 0), updated with { Order = 1 }, Hook("Last", method: "last", order: 2)),
            LayerOf("off", LayerRole.Custom, oldIdentity with { Disabled = true }),
            LayerOf("on", LayerRole.Custom, oldIdentity));

        var resolved = _merger.Merge(project);

        Assert.Equal(["First", "OnThing", "Last"], Names(Single(resolved)));
        Assert.Equal("on", Single(resolved).Hooks[1].LayerName);
        Assert.Equal(2, resolved.Diagnostics.Count(static d => d.Code == DiagnosticCodes.HookMatchedByName));
        Assert.Equal(2, resolved.Diagnostics.Length);
    }

    [Fact]
    public void Two_effective_hooks_with_the_same_name_are_an_error_and_the_higher_layer_one_is_kept()
    {
        var first = Hook("First", method: "a");
        var second = Hook("Second", method: "b");
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, first, second),
            LayerOf("custom", LayerRole.Custom, second with { Name = "First", Signature = Sig("c") }));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("custom", only.LayerName);
        Assert.Equal("c", only.Hook.Signature.Name);
        var error = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.DuplicateEffectiveHookName, error.Code);
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Equal(second.Id, error.Hook);
        Assert.Contains("'First'", error.Message, StringComparison.Ordinal);
        Assert.Equal("custom", error.Source);
    }

    [Fact]
    public void Two_same_name_hooks_in_one_layer_are_an_error_and_one_is_kept_whatever_the_listing_order()
    {
        var a = Hook("Same", method: "a");
        var b = Hook("Same", method: "b");

        var forward = _merger.Merge(ProjectOf(LayerOf("base", LayerRole.Base, a, b)));
        var backward = _merger.Merge(ProjectOf(LayerOf("base", LayerRole.Base, b, a)));

        Assert.Single(Single(forward).Hooks);
        Assert.Equal(Describe(forward), Describe(backward));
        Assert.Equal(DiagnosticCodes.DuplicateEffectiveHookName, Assert.Single(forward.Diagnostics).Code);
    }

    [Fact]
    public void A_renamed_identity_no_longer_answers_to_its_old_name()
    {
        var original = Hook("Old", method: "m");
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, original),
            LayerOf("rename", LayerRole.Custom, original with { Name = "New" }),
            LayerOf("custom", LayerRole.Custom, Hook("Old", method: "other")));

        var resolved = _merger.Merge(project);

        Assert.Equal(["New", "Old"], Names(Single(resolved)).Order(StringComparer.Ordinal));
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_hook_re_enabled_in_a_still_higher_layer_comes_back()
    {
        var hook = Hook("Toggle");
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, hook),
            LayerOf("off", LayerRole.Custom, hook with { Disabled = true }),
            LayerOf("on", LayerRole.Custom, hook with { InjectionIndex = 3 }));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal("on", only.LayerName);
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_modifier_in_a_higher_layer_replaces_the_lower_one_with_the_same_assembly_type_and_name()
    {
        var project = ProjectOf(
            new Layer("base", LayerRole.Base, true, null,
            [
                ManifestOf(_asm, modifiers: [Modifier("Player", "health", Exposure.Private), Modifier("Player", "mana", Exposure.Private)], fields: [Field("Player", "extra", "System.Int32")]),
            ]),
            new Layer("custom", LayerRole.Custom, false, null,
            [
                ManifestOf(_asm, modifiers: [Modifier("Player", "health", Exposure.Public)], fields: [Field("Player", "extra", "System.String")]),
            ]));

        var resolved = _merger.Merge(project);

        var manifest = Single(resolved);
        Assert.Equal(2, manifest.Modifiers.Length);
        Assert.Equal(Exposure.Public, manifest.Modifiers.Single(static m => m.Name == "health").TargetExposure.Single());
        Assert.Equal(Exposure.Private, manifest.Modifiers.Single(static m => m.Name == "mana").TargetExposure.Single());
        Assert.Equal("System.String", Assert.Single(manifest.Fields).FieldType);
    }

    [Fact]
    public void Overloads_with_the_same_modifier_name_in_one_layer_are_all_kept_and_replaced_together()
    {
        var overloadA = Modifier("Player", "Player::Give", signatureName: "Give") with { Signature = new ModifierSignature([Exposure.Private], "Give", "System.Void", ["System.Int32"]) };
        var overloadB = Modifier("Player", "Player::Give", signatureName: "Give") with { Signature = new ModifierSignature([Exposure.Private], "Give", "System.Void", ["System.String"]) };
        var project = ProjectOf(new Layer("base", LayerRole.Base, false, null, [ManifestOf(_asm, modifiers: [overloadA, overloadB])]));

        Assert.Equal(2, Single(_merger.Merge(project)).Modifiers.Length);

        var replacement = Modifier("Player", "Player::Give", Exposure.Protected);
        var overridden = ProjectOf(
            new Layer("base", LayerRole.Base, false, null, [ManifestOf(_asm, modifiers: [overloadA, overloadB])]),
            new Layer("custom", LayerRole.Custom, false, null, [ManifestOf(_asm, modifiers: [replacement])]));

        var modifiers = Single(_merger.Merge(overridden)).Modifiers;
        Assert.Equal(replacement, Assert.Single(modifiers));
    }

    [Fact]
    public void An_assembly_that_only_one_layer_mentions_is_still_resolved()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, ManifestOf("A.dll", [Hook("A", asm: "A.dll")])),
            LayerOf("custom", LayerRole.Custom, ManifestOf("B.dll", modifiers: [Modifier("T", "m", asm: "B.dll")])));

        var resolved = _merger.Merge(project);

        Assert.Equal(["A.dll", "B.dll"], resolved.Manifests.Select(static m => m.AssemblyName));
        Assert.Single(Single(resolved, "B.dll").Modifiers);
    }

    [Fact]
    public void A_project_without_layers_or_with_default_arrays_merges_to_nothing()
    {
        var none = _merger.Merge(new Project("p", "dir", null, []));
        Assert.Empty(none.Manifests);

        var defaults = _merger.Merge(new Project("p", "dir", null, default));
        Assert.Empty(defaults.Manifests);

        var emptyLayer = _merger.Merge(ProjectOf(new Layer("l", LayerRole.Base, false, null, default)));
        Assert.Empty(emptyLayer.Manifests);

        var emptyManifest = _merger.Merge(ProjectOf(new Layer("l", LayerRole.Base, false, null, [new Manifest(_asm, default, default, default)])));
        var manifest = Assert.Single(emptyManifest.Manifests);
        Assert.Empty(manifest.Hooks);
    }

    // ------------------------------------------------------------------ conflicts

    [Fact]
    public void Two_hooks_at_the_same_position_in_different_layers_report_a_conflict()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("BaseHook", method: "m", index: 5)),
            LayerOf("custom", LayerRole.Custom, Hook("CustomHook", method: "m", index: 5)));

        var resolved = _merger.Merge(project);

        Assert.Equal(["BaseHook", "CustomHook"], Names(Single(resolved)));
        var diagnostic = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.SamePositionConflict, diagnostic.Code);
        Assert.Equal("OXP1101", diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal(_asm, diagnostic.Assembly);
        Assert.Equal(Single(resolved).Hooks[1].Hook.Id, diagnostic.Hook);
        Assert.Contains("BaseHook", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("CustomHook", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hooks_at_the_same_position_in_one_layer_or_at_different_positions_are_no_conflict()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", method: "m", index: 5, order: 0), Hook("B", method: "m", index: 5, order: 1), Hook("C", method: "m", index: 6, order: 2)),
            LayerOf("custom", LayerRole.Custom, Hook("D", method: "m", index: 7), Hook("E", method: "other", index: 5), Hook("F", method: "m", index: 5, indexBase: IndexBase.Original)));

        var resolved = _merger.Merge(project);

        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_position_shared_by_three_layers_is_one_conflict_naming_every_hook()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("One", method: "m", index: 2)),
            LayerOf("middle", LayerRole.Custom, Hook("Two", method: "m", index: 2)),
            LayerOf("top", LayerRole.Custom, Hook("Three", method: "m", index: 2)));

        var resolved = _merger.Merge(project);

        var diagnostic = Assert.Single(resolved.Diagnostics);
        Assert.Equal("OXP1101", diagnostic.Code);
        Assert.Contains("One", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Two", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Three", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Modify_and_initialise_hooks_take_part_in_the_position_conflict_check()
    {
        var signature = Sig("m");
        ModifyHook ModifyAt(string name, int index) => new(HookId.From(_asm, "Player", signature, name), name, name, null, null, _asm, "Player", signature, "h", false, null, null, 0, null)
        {
            InjectionIndex = index,
        };

        InitOxideHook InitAt(string name, int index) => new(HookId.From(_asm, "Player", signature, name), name, name, null, null, _asm, "Player", signature, "h", false, null, null, 0, null)
        {
            InjectionIndex = index,
        };

        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, ModifyAt("M", 3)),
            LayerOf("custom", LayerRole.Custom, InitAt("I", 3)));

        var resolved = _merger.Merge(project);

        Assert.Equal("OXP1101", Assert.Single(resolved.Diagnostics).Code);
    }

    [Fact]
    public void Override_of_a_missing_base_hook_reports_a_diagnostic()
    {
        var ghost = Hook("Ghost", method: "gone");
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("Real", method: "real")),
            LayerOf("custom", LayerRole.Custom, ghost with { Disabled = true }));

        var resolved = _merger.Merge(project);

        Assert.Equal(["Real"], Names(Single(resolved)));
        var diagnostic = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.OverrideOfMissingHook, diagnostic.Code);
        Assert.Equal("OXP1102", diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal(ghost.Id, diagnostic.Hook);
        Assert.Equal(_asm, diagnostic.Assembly);
        Assert.Contains("custom", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Disabling_an_existing_hook_is_not_reported_and_a_disabled_hook_in_the_lowest_layer_is_just_dropped()
    {
        var hook = Hook("Hook");
        var lowest = ProjectOf(LayerOf("base", LayerRole.Base, hook with { Disabled = true }, Hook("Other", method: "o")));

        var resolved = _merger.Merge(lowest);

        Assert.Equal(["Other"], Names(Single(resolved)));
        Assert.Empty(resolved.Diagnostics);
    }

    [Fact]
    public void A_resolved_hook_carries_the_index_of_its_layer()
    {
        // Two layers with one name: only the index tells them apart. The off hook is listed only, and sits in the third layer.
        var off = Hook("Off", method: "off") with { Disabled = true };
        var project = ProjectOf(
            LayerOf("custom", LayerRole.Base, Hook("A", method: "a")),
            LayerOf("custom", LayerRole.Custom, Hook("B", method: "b")),
            LayerOf("more", LayerRole.Custom, off));

        var merged = Single(_merger.Merge(project)).Hooks.ToDictionary(static h => h.Hook.Name, static h => (h.LayerIndex, h.OverriddenLayerIndex));
        var listed = Single(_merger.MergeIncludingDisabled(project)).Hooks.ToDictionary(static h => h.Hook.Name, static h => (h.LayerIndex, h.OverriddenLayerIndex));

        Assert.Equal((0, null), merged["A"]);
        Assert.Equal((1, null), merged["B"]);
        Assert.Equal((0, null), listed["A"]);
        Assert.Equal((1, null), listed["B"]);
        Assert.Equal((2, null), listed["Off"]);
    }

    [Fact]
    public void An_override_names_the_layer_it_overrides()
    {
        var a = Hook("A", method: "a");
        var b = Hook("B", method: "b");
        var c = Hook("C", method: "c");

        // C is matched by its name: its stored id is not the one of the hook it replaces.
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, a, b, c),
            LayerOf("off", LayerRole.Custom, b with { Disabled = true }),
            LayerOf("top", LayerRole.Custom, a with { InjectionIndex = 4 }, b with { InjectionIndex = 5 }, Hook("C", method: "other", id: "0123456789abcdef")));

        var merged = Single(_merger.Merge(project)).Hooks.ToDictionary(static h => h.Hook.Name, static h => (h.LayerIndex, h.OverriddenLayerIndex));
        var listed = Single(_merger.MergeIncludingDisabled(project)).Hooks.ToDictionary(static h => h.Hook.Name, static h => (h.LayerIndex, h.OverriddenLayerIndex));

        // The next layer under the one that applies, also one that only switches the hook off.
        Assert.Equal((2, 0), merged["A"]);
        Assert.Equal((2, 1), merged["B"]);
        Assert.Equal((2, 0), merged["C"]);
        Assert.Equal((2, 0), listed["A"]);
        Assert.Equal((2, 1), listed["B"]);
        Assert.Equal((2, 0), listed["C"]);

        var switchedOff = project with { Layers = [project.Layers[0], project.Layers[1]] };
        var off = Assert.Single(Single(_merger.MergeIncludingDisabled(switchedOff)).Hooks, static h => h.Hook.Name == "B");
        Assert.Equal((1, 0), (off.LayerIndex, off.OverriddenLayerIndex));
    }

    [Fact]
    public void MergeIncludingDisabled_lists_a_disabled_hook_in_the_slot_it_has_when_enabled_and_Merge_still_drops_it()
    {
        var b = Hook("B", method: "m", order: 1);
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", method: "m", order: 0), b, Hook("C", method: "m", order: 2)),
            LayerOf("off", LayerRole.Custom, b with { Disabled = true }));

        var merged = _merger.Merge(project);
        var listed = _merger.MergeIncludingDisabled(project);

        // The patch-visible set is unchanged: the disabled hook is not in it.
        Assert.Equal(["A", "C"], Names(Single(merged)));
        Assert.All(Single(merged).Hooks, static h => Assert.False(h.Hook.Disabled));

        // The listing has it where it would sort if it were enabled, taken from the layer that disabled it.
        Assert.Equal(["A", "B", "C"], Names(Single(listed)));
        var disabled = Single(listed).Hooks[1];
        Assert.True(disabled.Hook.Disabled);
        Assert.Equal("off", disabled.LayerName);
        Assert.Equal(Single(merged).Hooks.Select(static h => h.Hook.Id), Single(listed).Hooks.Where(static h => !h.Hook.Disabled).Select(static h => h.Hook.Id));
    }

    [Fact]
    public void MergeIncludingDisabled_follows_the_same_override_rule_as_Merge()
    {
        var a = Hook("A", method: "m", order: 0);
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, a),
            LayerOf("off", LayerRole.Custom, a with { Disabled = true }),
            LayerOf("on", LayerRole.Custom, a with { InjectionIndex = 2, Order = 80 }),
            LayerOf("off again", LayerRole.Custom, Hook("Z", method: "z") with { Disabled = true }));

        var listed = _merger.MergeIncludingDisabled(project);

        Assert.Equal(["A", "Z"], Names(Single(listed)));
        Assert.Equal("on", Single(listed).Hooks[0].LayerName);
        Assert.False(Single(listed).Hooks[0].Hook.Disabled);
        Assert.True(Single(listed).Hooks[1].Hook.Disabled);
        Assert.Equal(["A"], Names(Single(_merger.Merge(project))));
    }

    [Fact]
    public void Merge_without_disabled_hooks_is_the_same_as_MergeIncludingDisabled()
    {
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", method: "m", order: 0), Hook("B", method: "n", order: 1, baseHook: "A")),
            LayerOf("custom", LayerRole.Custom, Hook("C", method: "m", order: 5)));

        Assert.Equal(Describe(_merger.Merge(project)), Describe(_merger.MergeIncludingDisabled(project)));
    }

    [Fact]
    public void Missing_base_hook_name_reports_and_cycle_reports()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("Orphan", method: "o", order: 0, baseHook: "NoSuchHook"),
            Hook("CycleA", method: "a", order: 1, baseHook: "CycleB"),
            Hook("CycleB", method: "b", order: 2, baseHook: "CycleA"),
            Hook("Selfish", method: "s", order: 3, baseHook: "Selfish"),
            Hook("Tail", method: "t", order: 4, baseHook: "CycleA"),
            Hook("Fine", method: "f", order: 5)));

        var resolved = _merger.Merge(project);

        Assert.Equal(6, Single(resolved).Hooks.Length);
        Assert.Equal(["Orphan", "CycleA", "CycleB", "Selfish", "Tail", "Fine"], Names(Single(resolved)));

        var missing = Assert.Single(resolved.Diagnostics, static d => d.Code == DiagnosticCodes.MissingBaseHookName);
        Assert.Equal("OXP1103", missing.Code);
        Assert.Equal(Severity.Warning, missing.Severity);
        Assert.Contains("NoSuchHook", missing.Message, StringComparison.Ordinal);
        Assert.Equal(Single(resolved).Hooks[0].Hook.Id, missing.Hook);

        var cycles = resolved.Diagnostics.Where(static d => d.Code == DiagnosticCodes.BaseHookCycle).ToArray();
        Assert.Equal(2, cycles.Length);
        Assert.All(cycles, static c => Assert.Equal(Severity.Error, c.Severity));
        Assert.Contains(cycles, static c => c.Message.Contains("CycleA", StringComparison.Ordinal) && c.Message.Contains("CycleB", StringComparison.Ordinal));
        Assert.Contains(cycles, static c => c.Message.Contains("Selfish", StringComparison.Ordinal));
        Assert.DoesNotContain(cycles, static c => c.Message.Contains("Tail", StringComparison.Ordinal));
        Assert.Equal(3, resolved.Diagnostics.Length);
    }

    [Fact]
    public void A_base_hook_name_is_looked_up_in_the_same_assembly_only()
    {
        var project = ProjectOf(new Layer("base", LayerRole.Base, false, null,
        [
            ManifestOf("A.dll", [Hook("Root", asm: "A.dll")]),
            ManifestOf("B.dll", [Hook("Clone", asm: "B.dll", baseHook: "Root")]),
        ]));

        var resolved = _merger.Merge(project);

        Assert.Equal("OXP1103", Assert.Single(resolved.Diagnostics).Code);
    }

    [Fact]
    public void A_name_shared_across_layers_is_one_identity_so_a_clone_finds_the_single_effective_base()
    {
        // Hook names are the legacy unique key, so the mid and top Roots replace the lower one (matched by name, OXP1106) and one Root remains.
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("Root", method: "lower")),
            LayerOf("mid", LayerRole.Custom, Hook("Root", method: "mid", order: 0), Hook("Clone", method: "mid", order: 1, index: 3, baseHook: "Root")),
            LayerOf("top", LayerRole.Custom, Hook("Root", method: "top")));

        var resolved = _merger.Merge(project);

        Assert.Equal(2, resolved.Diagnostics.Length);
        Assert.All(resolved.Diagnostics, static d => Assert.Equal(DiagnosticCodes.HookMatchedByName, d.Code));
        var names = Single(resolved).Hooks.Select(static h => $"{h.Hook.Name}@{h.LayerName}").ToArray();
        Assert.Equal(["Clone@mid", "Root@top"], names.Order(StringComparer.Ordinal));
        Assert.True(Array.IndexOf(names, "Root@top") < Array.IndexOf(names, "Clone@mid"));
    }

    [Fact]
    public void A_deep_clone_chain_merges_quickly_without_recursion()
    {
        const int depth = 20_000;
        var hooks = new List<HookDefinition> { Hook("H0", method: "m", order: depth) };
        for (var i = 1; i < depth; i++)
        {
            hooks.Add(Hook($"H{i}", method: "m", index: i, order: depth - i, baseHook: $"H{i - 1}"));
        }

        var stopwatch = Stopwatch.StartNew();
        var resolved = _merger.Merge(ProjectOf(LayerOf("base", LayerRole.Base, [.. hooks])));
        stopwatch.Stop();

        Assert.Empty(resolved.Diagnostics);
        Assert.Equal(Enumerable.Range(0, depth).Select(static i => $"H{i}"), Names(Single(resolved)));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"merging {depth} hooks took {stopwatch.Elapsed}");
    }

    [Fact]
    public void The_same_key_twice_in_one_layer_is_reported_and_the_lowest_order_wins()
    {
        var project = ProjectOf(LayerOf(
            "base",
            LayerRole.Base,
            Hook("Dup", index: 1, order: 5),
            Hook("Dup", index: 2, order: 3)));

        var resolved = _merger.Merge(project);

        var only = Assert.Single(Single(resolved).Hooks);
        Assert.Equal(2, Assert.IsType<SimpleHook>(only.Hook).InjectionIndex);
        var diagnostic = Assert.Single(resolved.Diagnostics);
        Assert.Equal(DiagnosticCodes.DuplicateHookInLayer, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
    }

    [Fact]
    public void An_in_layer_duplicate_with_equal_order_does_not_depend_on_the_listing_order()
    {
        var first = Hook("DupA", index: 1, order: 4, id: "dddddddddddddddd");
        var second = Hook("DupB", index: 2, order: 4, id: "dddddddddddddddd");
        var sameName = Hook("Same", index: 9, order: 4, id: "eeeeeeeeeeeeeeee");
        var sameNameOther = Hook("Same", index: 3, order: 4, id: "eeeeeeeeeeeeeeee");

        var forward = _merger.Merge(ProjectOf(LayerOf("base", LayerRole.Base, first, second, sameName, sameNameOther)));
        var backward = _merger.Merge(ProjectOf(LayerOf("base", LayerRole.Base, sameNameOther, sameName, second, first)));

        Assert.Equal(Describe(forward), Describe(backward));
        Assert.Equal(["DupA", "Same"], Names(Single(forward)).Order(StringComparer.Ordinal));
        Assert.Equal(3, Assert.IsType<SimpleHook>(Single(forward).Hooks.Single(static h => h.Hook.Name == "Same").Hook).InjectionIndex);
        Assert.Equal(2, forward.Diagnostics.Count(static d => d.Code == DiagnosticCodes.DuplicateHookInLayer));
    }

    // ------------------------------------------------------------------ determinism

    [Fact]
    public void Merge_is_deterministic_regardless_of_input_order()
    {
        var baseHooks = new HookDefinition[]
        {
            Hook("A", method: "a", order: 0),
            Hook("B", method: "b", order: 1, baseHook: "Missing"),
            Hook("C", method: "c", order: 1),
            Hook("D", method: "a", order: 3, index: 4, baseHook: "A"),
            Hook("E", method: "e", order: 4, baseHook: "F"),
            Hook("F", method: "f", order: 5, baseHook: "E"),
        };
        var customHooks = new HookDefinition[]
        {
            Hook("G", method: "g", order: 0, index: 9),
            Hook("H", method: "a", order: 0, index: 4),
            Hook("C", method: "c", disabled: true),
            Hook("Ghost", method: "ghost", disabled: true),
        };
        var baseModifiers = new[] { Modifier("T1", "x"), Modifier("T2", "y"), Modifier("T1", "a") };
        var customModifiers = new[] { Modifier("T2", "y", Exposure.Private), Modifier("T3", "z") };
        var baseFields = new[] { Field("T1", "f1"), Field("T1", "f2") };
        var customFields = new[] { Field("T1", "f2", "System.String"), Field("T0", "f0") };

        Project Build(Func<HookDefinition[], IEnumerable<HookDefinition>> shuffle, bool reverseManifests)
        {
            Manifest[] Arrange(params Manifest[] manifests) => reverseManifests ? [.. manifests.Reverse()] : manifests;

            return ProjectOf(
                new Layer("base", LayerRole.Base, true, null,
                [
                    .. Arrange(
                        ManifestOf(_asm, shuffle(baseHooks), baseModifiers.Reverse(), baseFields.Reverse()),
                        ManifestOf("Other.dll", [Hook("O", asm: "Other.dll")])),
                ]),
                new Layer("custom", LayerRole.Custom, false, null,
                [
                    .. Arrange(
                        ManifestOf(_asm, shuffle(customHooks), customModifiers.Reverse(), customFields.Reverse()),
                        ManifestOf("Third.dll", [Hook("T", asm: "Third.dll")])),
                ]));
        }

        var expected = Describe(_merger.Merge(Build(static h => h, false)));

        Assert.Equal(expected, Describe(_merger.Merge(Build(static h => h.Reverse(), true))));
        Assert.Equal(expected, Describe(_merger.Merge(Build(static h => h.Skip(2).Concat(h.Take(2)), false))));
        Assert.Equal(expected, Describe(_merger.Merge(Build(static h => h.OrderBy(static x => x.Id.Value, StringComparer.Ordinal), true))));
        Assert.Contains("OXP1102", expected, StringComparison.Ordinal);
        Assert.Contains("OXP1103", expected, StringComparison.Ordinal);
        Assert.Contains("OXP1104", expected, StringComparison.Ordinal);
        Assert.Contains("OXP1101", expected, StringComparison.Ordinal);
    }

    [Fact]
    public void Merging_does_not_change_the_input_and_can_be_repeated()
    {
        static Project Build() => ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", index: 1), Hook("B", method: "b", baseHook: "Nope")),
            LayerOf("custom", LayerRole.Custom, Hook("A", index: 2), Hook("Gone", method: "g", disabled: true)));

        var project = Build();

        var first = Describe(_merger.Merge(project));
        var second = Describe(new LayerMerger().Merge(project));

        Assert.Equal(first, second);
        Assert.Equal(Build(), project);
    }

    // ------------------------------------------------------------------ real data

    [Fact]
    public void Real_Rust_project_merges_with_one_method_having_two_hooks_at_the_same_index()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(path!));
        Assert.NotNull(project);
        Assert.Empty(diagnostics);

        var resolved = _merger.Merge(project);

        Assert.Empty(resolved.Diagnostics);
        Assert.Equal(867, resolved.Manifests.Sum(static m => m.Hooks.Length));
        Assert.Equal(1508, resolved.Manifests.Sum(static m => m.Modifiers.Length));
        Assert.Equal(4, resolved.Manifests.Sum(static m => m.Fields.Length));

        var legacy = project.Layers.Single().Manifests.SelectMany(static m => m.Hooks).ToArray();
        var samePosition = legacy
            .Where(static h => h is SimpleHook or ModifyHook or InitOxideHook)
            .GroupBy(static h => (h.AssemblyName, h.TypeName, h.Signature, Index: IndexOf(h)))
            .Where(static g => g.Count() > 1)
            .ToArray();
        var pair = Assert.Single(samePosition);
        Assert.Equal(2, pair.Count());

        var resolvedHooks = resolved.Manifests.SelectMany(static m => m.Hooks).Select(static h => h.Hook).ToArray();
        var positions = resolvedHooks.Select((h, i) => (h.Id, i)).ToDictionary(static p => p.Id, static p => p.i);
        var expected = pair.OrderBy(static h => h.Order).Select(static h => h.Id).ToArray();
        Assert.True(positions[expected[0]] < positions[expected[1]], "the same-index pair lost its legacy relative order");

        // The legacy engine applies a clone chain (base first) where its last clone stands in the list and skips the bases
        // elsewhere; per method, the merged order must be the order the legacy engine would have used.
        foreach (var legacyManifest in project.Layers.Single().Manifests)
        {
            var legacyHooks = legacyManifest.Hooks;
            var byName = legacyHooks.ToDictionary(static h => h.Name);
            var baseNames = legacyHooks.Select(static h => h.BaseHookName).OfType<string>().ToHashSet();
            var legacySequence = new List<HookDefinition>();
            foreach (var hook in legacyHooks.Where(h => !baseNames.Contains(h.Name)))
            {
                var chain = new List<HookDefinition> { hook };
                while (chain[^1].BaseHookName is { } parent)
                {
                    chain.Add(byName[parent]);
                }

                chain.Reverse();
                legacySequence.AddRange(chain);
            }

            // Also proves that no base hook of the real project has two clones (the legacy engine cannot load that shape).
            Assert.Equal(legacyHooks.Length, legacySequence.Count);
            var resolvedManifest = resolved.Manifests.Single(m => m.AssemblyName == legacyManifest.AssemblyName);
            var expectedPerMethod = legacySequence.GroupBy(static h => (h.TypeName, h.Signature)).ToDictionary(static g => g.Key, static g => g.Select(static h => h.Name).ToArray());
            var actualPerMethod = resolvedManifest.Hooks.GroupBy(static h => (h.Hook.TypeName, h.Hook.Signature)).ToDictionary(static g => g.Key, static g => g.Select(static h => h.Hook.Name).ToArray());
            Assert.Equal(expectedPerMethod.Count, actualPerMethod.Count);
            foreach (var (method, names) in expectedPerMethod)
            {
                Assert.Equal(names, actualPerMethod[method]);
            }

            var position = resolvedManifest.Hooks.Select(static (h, i) => (h.Hook.Name, i)).ToDictionary(static p => p.Name, static p => p.i);
            foreach (var clone in legacyHooks.Where(static h => h.BaseHookName is not null))
            {
                Assert.True(position[clone.BaseHookName!] < position[clone.Name], $"base hook of '{clone.Name}' is not applied first");
            }
        }

        Assert.Equal(
            legacy.Select(static h => h.Id.Value).Order(StringComparer.Ordinal),
            resolvedHooks.Select(static h => h.Id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Disabled_hooks_are_listed_although_the_list_of_hooks_keeps_one_of_a_name()
    {
        // The custom layer renames B to the name of the disabled A, so that only one of the two is listed; a hook switched on again above is not disabled.
        var project = ProjectOf(
            LayerOf("base", LayerRole.Base, Hook("A", disabled: true), Hook("B", order: 1), Hook("C", order: 2, disabled: true)),
            LayerOf("custom", LayerRole.Custom, Hook("A", id: Hook("B").Id.Value), Hook("C", order: 2)));

        Assert.Equal(["A"], _merger.DisabledHooks(project).Select(static h => h.Name));
        Assert.DoesNotContain(Single(_merger.MergeIncludingDisabled(project)).Hooks, static h => h.Hook.Disabled);
    }

    private static int IndexOf(HookDefinition hook) => hook switch
    {
        SimpleHook s => s.InjectionIndex,
        ModifyHook m => m.InjectionIndex,
        InitOxideHook i => i.InjectionIndex,
        _ => -1,
    };
}
