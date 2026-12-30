using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.App.Editing;

public sealed class HookEditsTests
{
    private const string _assembly = "Assembly-CSharp.dll";

    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single"]);

    private static SimpleHook Simple(string name, int order = 0, int index = 4) =>
        new(HookId.From(_assembly, "BasePlayer", _hurt, name), name, name, "desc", "Player", _assembly, "BasePlayer", _hurt, "hash=", true, "reason", "Base", order, "fp")
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All,
            ArgumentString = "this, a0",
        };

    private static ModifyHook Modify(string name, int order = 1, int index = 7) =>
        new(HookId.From(_assembly, "BasePlayer", _hurt, name), name, name + "Hook", "desc", "Player", _assembly, "BasePlayer", _hurt, "hash2=", false, null, "Parent", order, "fp2")
        {
            InjectionIndex = index,
            IndexBase = IndexBase.Original,
            RemoveCount = 2,
            ArgumentOverride = "doc text",
            Instructions =
            [
                new InstructionData("ldarg_0", OpType.None, null, false),
                new InstructionData("ldfld", OpType.Field, "Assembly-CSharp|BasePlayer|owner", false),
                new InstructionData("pop", OpType.None, null, false),
            ],
        };

    private static InitOxideHook InitOxide() =>
        new(HookId.From(_assembly, "Bootstrap", _hurt, "Init"), "Init", "Init", null, null, _assembly, "Bootstrap", _hurt, "h", false, null, null, 2, null)
        {
            InjectionIndex = 1,
        };

    private static Layer Layer(string name, bool readOnly, params HookDefinition[] hooks) =>
        new(name, readOnly ? LayerRole.Base : LayerRole.Custom, readOnly, null, [new Manifest(_assembly, [.. hooks], [], [])]);

    private static Project Project(params Layer[] layers) => new("Test", "target", null, [.. layers]);

    private static Project Standard() => Project(Layer("base", false, Simple("A"), Modify("B"), Simple("C", 2), InitOxide()));

    private static HookDefinition Find(Project project, HookId id, int layer = 0) =>
        project.Layers[layer].Manifests.SelectMany(static m => m.Hooks).Single(h => h.Id == id);

    [Fact]
    public void ReplaceHook_changes_only_that_hook_and_keeps_order()
    {
        var project = Standard();
        var original = (SimpleHook)Find(project, HookId.From(_assembly, "BasePlayer", _hurt, "A"));
        var replacement = original with { Description = "new description", InjectionIndex = 9 };

        var result = HookEdits.ReplaceHook(project, original.Id, replacement);

        var hooks = result.Layers[0].Manifests[0].Hooks;
        Assert.Equal(["A", "B", "C", "Init"], hooks.Select(static h => h.Name));
        Assert.Equal(replacement with { ContextFingerprint = null }, hooks[0]);
        Assert.Equal(project.Layers[0].Manifests[0].Hooks[1], hooks[1]);
        Assert.Equal(project.Layers[0].Manifests[0].Hooks[2], hooks[2]);
        Assert.Equal(project.Layers[0].Manifests[0].Hooks[3], hooks[3]);
        Assert.Equal("desc", ((SimpleHook)project.Layers[0].Manifests[0].Hooks[0]).Description);
    }

    [Fact]
    public void UpdateSimple_edits_argument_string_return_behavior_and_index()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.UpdateSimple(project, id, hook => hook with
        {
            ArgumentString = "this.owner",
            ReturnBehavior = ReturnBehavior.Continue,
            InjectionIndex = 11,
        });

        var edited = Assert.IsType<SimpleHook>(Find(result, id));
        Assert.Equal("this.owner", edited.ArgumentString);
        Assert.Equal(ReturnBehavior.Continue, edited.ReturnBehavior);
        Assert.Equal(11, edited.InjectionIndex);
    }

    [Fact]
    public void UpdateModify_edits_instructions()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "B");
        var instruction = HookEdits.NewInstruction("ldarg_1", OpType.None, null);

        var result = HookEdits.UpdateModify(project, id, hook => hook with { Instructions = hook.Instructions.Add(instruction), RemoveCount = 0 });

        var edited = Assert.IsType<ModifyHook>(Find(result, id));
        Assert.Equal(4, edited.Instructions.Length);
        Assert.Equal(instruction, edited.Instructions[^1]);
        Assert.Equal(0, edited.RemoveCount);
        Assert.Equal(3, ((ModifyHook)Find(project, id)).Instructions.Length);
    }

    [Fact]
    public void UpdateSimple_on_a_modify_hook_throws()
    {
        var project = Standard();
        var modify = HookId.From(_assembly, "BasePlayer", _hurt, "B");
        var simple = HookId.From(_assembly, "BasePlayer", _hurt, "A");
        var init = HookId.From(_assembly, "Bootstrap", _hurt, "Init");

        Assert.Throws<ArgumentException>(() => HookEdits.UpdateSimple(project, modify, static h => h));
        Assert.Throws<ArgumentException>(() => HookEdits.UpdateModify(project, simple, static h => h));
        Assert.Throws<ArgumentException>(() => HookEdits.UpdateSimple(project, init, static h => h));
    }

    [Fact]
    public void ConvertToSimple_keeps_identity_base_link_and_order()
    {
        var project = Standard();
        var modify = (ModifyHook)Find(project, HookId.From(_assembly, "BasePlayer", _hurt, "B"));

        var result = HookEdits.ConvertToSimple(project, modify.Id, ReturnBehavior.ExitWhenValidType, ArgumentBehavior.UseArgumentString, "this.owner, a0");

        var converted = Assert.IsType<SimpleHook>(Find(result, modify.Id));
        Assert.Equal(modify.Id, converted.Id);
        Assert.Equal(modify.Name, converted.Name);
        Assert.Equal(modify.HookName, converted.HookName);
        Assert.Equal(modify.Description, converted.Description);
        Assert.Equal(modify.Category, converted.Category);
        Assert.Equal(modify.Signature, converted.Signature);
        Assert.Equal(modify.MsilHash, converted.MsilHash);
        Assert.Equal(modify.BaseHookName, converted.BaseHookName);
        Assert.Equal(modify.Order, converted.Order);
        Assert.Equal(modify.Flagged, converted.Flagged);
        Assert.Equal(modify.InjectionIndex, converted.InjectionIndex);
        Assert.Equal(modify.IndexBase, converted.IndexBase);
        Assert.Equal(modify.AssemblyName, converted.AssemblyName);
        Assert.Equal(modify.TypeName, converted.TypeName);
        Assert.Equal(modify.FlagReason, converted.FlagReason);
        Assert.Null(converted.ContextFingerprint);
        Assert.Equal(modify.Disabled, converted.Disabled);
        Assert.Equal(ReturnBehavior.ExitWhenValidType, converted.ReturnBehavior);
        Assert.Equal(ArgumentBehavior.UseArgumentString, converted.ArgumentBehavior);
        Assert.Equal("this.owner, a0", converted.ArgumentString);
        Assert.Equal(["A", "B", "C", "Init"], result.Layers[0].Manifests[0].Hooks.Select(static h => h.Name));
    }

    [Fact]
    public void ConvertToModify_keeps_identity()
    {
        var project = Standard();
        var simple = (SimpleHook)Find(project, HookId.From(_assembly, "BasePlayer", _hurt, "A"));
        ImmutableArray<InstructionData> instructions = [HookEdits.NewInstruction("nop", OpType.None, null)];

        var result = HookEdits.ConvertToModify(project, simple.Id, instructions, 3);

        var converted = Assert.IsType<ModifyHook>(Find(result, simple.Id));
        Assert.Equal(simple.Id, converted.Id);
        Assert.Equal(simple.Name, converted.Name);
        Assert.Equal(simple.HookName, converted.HookName);
        Assert.Equal(simple.BaseHookName, converted.BaseHookName);
        Assert.Equal(simple.Order, converted.Order);
        Assert.Equal(simple.InjectionIndex, converted.InjectionIndex);
        Assert.Equal(simple.IndexBase, converted.IndexBase);
        Assert.Equal(simple.MsilHash, converted.MsilHash);
        Assert.Equal(instructions, converted.Instructions);
        Assert.Equal(3, converted.RemoveCount);
        Assert.Equal(["A", "B", "C", "Init"], result.Layers[0].Manifests[0].Hooks.Select(static h => h.Name));
    }

    [Fact]
    public void Converting_a_simple_hook_to_modify_drops_its_deprecation_and_a_round_trip_does_not_restore_it()
    {
        var deprecated = Simple("A") with { Deprecation = new Deprecation("NewHook", new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)) };
        var project = Project(Layer("base", false, deprecated));

        var modify = HookEdits.ConvertToModify(project, deprecated.Id, [], 0);
        Assert.IsType<ModifyHook>(Find(modify, deprecated.Id));

        var back = HookEdits.ConvertToSimple(modify, deprecated.Id, deprecated.ReturnBehavior, deprecated.ArgumentBehavior, deprecated.ArgumentString);
        Assert.Null(Assert.IsType<SimpleHook>(Find(back, deprecated.Id)).Deprecation);
    }

    [Fact]
    public void Editing_or_converting_an_already_simple_hook_keeps_its_deprecation()
    {
        var deprecation = new Deprecation("NewHook", new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var deprecated = Simple("A") with { Deprecation = deprecation };
        var project = Project(Layer("base", false, deprecated));

        var updated = HookEdits.UpdateSimple(project, deprecated.Id, static h => h with { InjectionIndex = 1 });
        var converted = HookEdits.ConvertToSimple(project, deprecated.Id, ReturnBehavior.Continue, ArgumentBehavior.JustThis, null);

        Assert.Equal(deprecation, Assert.IsType<SimpleHook>(Find(updated, deprecated.Id)).Deprecation);
        Assert.Equal(deprecation, Assert.IsType<SimpleHook>(Find(converted, deprecated.Id)).Deprecation);
    }

    [Fact]
    public void Convert_round_trip_keeps_injection_index()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "B");
        var original = (ModifyHook)Find(project, id);

        var simple = HookEdits.ConvertToSimple(project, id, ReturnBehavior.Continue, ArgumentBehavior.JustThis, null);
        var back = HookEdits.ConvertToModify(simple, id, original.Instructions, original.RemoveCount);

        var restored = Assert.IsType<ModifyHook>(Find(back, id));
        Assert.Equal(original.InjectionIndex, restored.InjectionIndex);
        Assert.Equal(original.IndexBase, restored.IndexBase);
        Assert.Equal(original.Instructions, restored.Instructions);
        Assert.Equal(original.RemoveCount, restored.RemoveCount);
    }

    [Fact]
    public void Converting_an_initialize_oxide_hook_throws()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "Bootstrap", _hurt, "Init");

        Assert.Throws<ArgumentException>(() => HookEdits.ConvertToSimple(project, id, ReturnBehavior.Continue, ArgumentBehavior.None, null));
        Assert.Throws<ArgumentException>(() => HookEdits.ConvertToModify(project, id, [], 0));
    }

    [Fact]
    public void UpdateInitOxide_edits_the_injection_index_and_only_that_hook()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "Bootstrap", _hurt, "Init");

        var result = HookEdits.UpdateInitOxide(project, id, static hook => hook with { InjectionIndex = 9, IndexBase = IndexBase.Original });

        var edited = Assert.IsType<InitOxideHook>(Find(result, id));
        Assert.Equal((9, IndexBase.Original), (edited.InjectionIndex, edited.IndexBase));
        Assert.Equal(1, ((InitOxideHook)Find(project, id)).InjectionIndex);
        Assert.Equal(project.Layers[0].Manifests[0].Hooks[..3], result.Layers[0].Manifests[0].Hooks[..3]);
        Assert.Same(project, HookEdits.UpdateInitOxide(project, id, static hook => hook with { InjectionIndex = 1 }));
    }

    [Fact]
    public void UpdateInitOxide_refuses_another_kind_and_a_read_only_layer()
    {
        var simple = HookId.From(_assembly, "BasePlayer", _hurt, "A");
        var init = HookId.From(_assembly, "Bootstrap", _hurt, "Init");
        var readOnly = Project(Layer("shipped-base", true, InitOxide()));

        Assert.Throws<ArgumentException>(() => HookEdits.UpdateInitOxide(Standard(), simple, static h => h));
        Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateInitOxide(readOnly, init, static h => h with { InjectionIndex = 9 }));
    }

    [Fact]
    public void Edits_refuse_a_read_only_layer()
    {
        var project = Project(Layer("shipped-base", true, Simple("A"), Modify("B")));
        var simple = HookId.From(_assembly, "BasePlayer", _hurt, "A");
        var modify = HookId.From(_assembly, "BasePlayer", _hurt, "B");

        var errors = new[]
        {
            Assert.Throws<InvalidOperationException>(() => HookEdits.ReplaceHook(project, simple, Simple("A") with { Description = "x" })),
            Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateSimple(project, simple, static h => h with { InjectionIndex = 1 })),
            Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateModify(project, modify, static h => h with { RemoveCount = 1 })),
            Assert.Throws<InvalidOperationException>(() => HookEdits.ConvertToSimple(project, modify, ReturnBehavior.Continue, ArgumentBehavior.None, null)),
            Assert.Throws<InvalidOperationException>(() => HookEdits.ConvertToModify(project, simple, [], 0)),

            // The layer check comes before the kind check.
            Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateSimple(project, modify, static h => h)),
        };

        Assert.All(errors, error => Assert.Contains("shipped-base", error.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void An_unchanged_edit_returns_the_same_project_instance()
    {
        var project = Standard();
        var simple = (SimpleHook)Find(project, HookId.From(_assembly, "BasePlayer", _hurt, "A"));
        var modify = (ModifyHook)Find(project, HookId.From(_assembly, "BasePlayer", _hurt, "B"));

        Assert.Same(project, HookEdits.ReplaceHook(project, simple.Id, simple with { }));
        Assert.Same(project, HookEdits.ReplaceHook(project, modify.Id, modify with { Instructions = [.. modify.Instructions] }));
        Assert.Same(project, HookEdits.UpdateSimple(project, simple.Id, static h => h));
        Assert.Same(project, HookEdits.UpdateSimple(project, simple.Id, static h => h with { }));
        Assert.Same(project, HookEdits.UpdateModify(project, modify.Id, static h => h));
        Assert.Same(
            project,
            HookEdits.ConvertToSimple(project, simple.Id, simple.ReturnBehavior, simple.ArgumentBehavior, simple.ArgumentString));
        Assert.Same(project, HookEdits.ConvertToModify(project, modify.Id, modify.Instructions, modify.RemoveCount));
    }

    [Fact]
    public void A_changed_edit_returns_a_different_project()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.UpdateSimple(project, id, static h => h with { InjectionIndex = 99 });

        Assert.NotSame(project, result);
        Assert.NotEqual(project, result);
    }

    [Fact]
    public void Moving_a_hook_drops_its_context()
    {
        var hook = Simple("A", index: 3);
        var project = Project(Layer("base", false, hook));

        var result = HookEdits.UpdateSimple(project, hook.Id, static h => h with { InjectionIndex = 4 });

        Assert.Null(Find(result, hook.Id).ContextFingerprint);
    }

    [Fact]
    public void Moving_a_hook_to_another_method_drops_its_context()
    {
        var hook = Simple("A");
        var project = Project(Layer("base", false, hook));
        HookDefinition[] moved =
        [
            hook with { TypeName = "BaseNpc" },
            hook with { Signature = _hurt with { Parameters = ["System.Int32"] } },
            hook with { AssemblyName = "Other.dll" },
        ];

        Assert.All(moved, replacement => Assert.Null(Find(HookEdits.ReplaceHook(project, hook.Id, replacement), hook.Id).ContextFingerprint));
    }

    [Fact]
    public void Changing_the_index_base_drops_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.UpdateSimple(project, id, static h => h with { IndexBase = IndexBase.Modified });

        Assert.Null(Find(result, id).ContextFingerprint);
    }

    [Fact]
    public void Changing_how_much_a_Modify_hook_removes_drops_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "B");

        var result = HookEdits.UpdateModify(project, id, static h => h with { RemoveCount = 3 });

        Assert.Null(Find(result, id).ContextFingerprint);
    }

    [Fact]
    public void Changing_the_argument_string_keeps_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.UpdateSimple(project, id, static h => h with { ArgumentString = "this.owner" });

        Assert.Equal("fp", Find(result, id).ContextFingerprint);
    }

    [Fact]
    public void Converting_to_Modify_at_the_same_place_keeps_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.ConvertToModify(project, id, [], 0);

        Assert.Equal("fp", Assert.IsType<ModifyHook>(Find(result, id)).ContextFingerprint);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Converting_between_Simple_and_a_Modify_hook_that_covers_one_instruction_keeps_it(int removeCount)
    {
        var simple = Simple("A");
        var project = Project(Layer("base", false, simple));

        var modify = HookEdits.ConvertToModify(project, simple.Id, [], removeCount);
        var back = HookEdits.ConvertToSimple(modify, simple.Id, ReturnBehavior.Continue, ArgumentBehavior.None, null);

        Assert.Equal("fp", Assert.IsType<ModifyHook>(Find(modify, simple.Id)).ContextFingerprint);
        Assert.Equal("fp", Assert.IsType<SimpleHook>(Find(back, simple.Id)).ContextFingerprint);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Removing_one_instruction_or_none_covers_as_much_and_keeps_it(int from, int to)
    {
        var modify = Modify("B") with { RemoveCount = from };
        var project = Project(Layer("base", false, modify));

        var result = HookEdits.UpdateModify(project, modify.Id, h => h with { RemoveCount = to });

        Assert.Equal("fp2", Find(result, modify.Id).ContextFingerprint);
    }

    [Fact]
    public void Converting_a_Modify_hook_that_removes_two_to_Simple_drops_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "B");

        var result = HookEdits.ConvertToSimple(project, id, ReturnBehavior.Continue, ArgumentBehavior.None, null);

        Assert.Null(Assert.IsType<SimpleHook>(Find(result, id)).ContextFingerprint);
    }

    [Fact]
    public void Converting_a_Simple_hook_to_a_Modify_hook_that_removes_two_drops_it()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var result = HookEdits.ConvertToModify(project, id, [], 2);

        Assert.Null(Assert.IsType<ModifyHook>(Find(result, id)).ContextFingerprint);
    }

    [Fact]
    public void A_context_set_after_the_hook_moved_is_kept()
    {
        var project = Standard();
        var id = HookId.From(_assembly, "BasePlayer", _hurt, "A");
        var moved = HookEdits.UpdateSimple(project, id, static h => h with { InjectionIndex = 9 });

        var result = HookEdits.UpdateSimple(moved, id, static h => h with { ContextFingerprint = "new" });

        Assert.Equal("new", Find(result, id).ContextFingerprint);
    }

    [Fact]
    public void An_unknown_hook_id_and_null_arguments_throw()
    {
        var project = Standard();
        var unknown = new HookId("nope-nope");
        var known = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        var error = Assert.Throws<ArgumentException>(() => HookEdits.UpdateSimple(project, unknown, static h => h));
        Assert.Contains("nope-nope", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => HookEdits.ReplaceHook(project, unknown, Simple("A")));
        Assert.Throws<ArgumentException>(() => HookEdits.ConvertToSimple(project, unknown, ReturnBehavior.Continue, ArgumentBehavior.None, null));

        Assert.Throws<ArgumentNullException>(() => HookEdits.ReplaceHook(null!, known, Simple("A")));
        Assert.Throws<ArgumentNullException>(() => HookEdits.ReplaceHook(project, known, null!));
        Assert.Throws<ArgumentNullException>(() => HookEdits.UpdateSimple(project, known, null!));
        Assert.Throws<ArgumentNullException>(() => HookEdits.UpdateModify(project, known, null!));
        Assert.Throws<ArgumentNullException>(() => HookEdits.ConvertToSimple(null!, known, ReturnBehavior.Continue, ArgumentBehavior.None, null));
        Assert.Throws<ArgumentNullException>(() => HookEdits.NewInstruction(null!, OpType.None, null));
        Assert.Throws<ArgumentNullException>(() => HookEdits.KindOf(null!));
    }

    [Fact]
    public void ReplaceHook_refuses_a_replacement_with_a_different_id_and_an_edit_that_changes_the_id()
    {
        var project = Standard();
        var a = HookId.From(_assembly, "BasePlayer", _hurt, "A");

        Assert.Throws<ArgumentException>(() => HookEdits.ReplaceHook(project, a, Simple("Other")));
        Assert.Throws<ArgumentException>(() => HookEdits.UpdateSimple(project, a, static h => h with { Id = new HookId("changed") }));
        Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateSimple(project, a, static _ => null!));
    }

    [Fact]
    public void A_hook_in_several_layers_is_edited_in_the_highest_priority_layer()
    {
        var baseHook = Simple("A");
        var project = Project(Layer("base", false, baseHook), Layer("custom", false, baseHook with { Description = "override" }));

        var result = HookEdits.UpdateSimple(project, baseHook.Id, static h => h with { InjectionIndex = 50 });

        Assert.Equal(4, ((SimpleHook)Find(result, baseHook.Id, 0)).InjectionIndex);
        Assert.Equal(50, ((SimpleHook)Find(result, baseHook.Id, 1)).InjectionIndex);
        Assert.Equal("override", ((SimpleHook)Find(result, baseHook.Id, 1)).Description);
    }

    [Fact]
    public void A_hook_in_a_read_only_base_and_a_custom_layer_edits_the_custom_one_and_leaves_the_base_alone()
    {
        var baseHook = Simple("A");
        var project = Project(Layer("shipped", true, baseHook), Layer("custom", false, baseHook));

        var result = HookEdits.UpdateSimple(project, baseHook.Id, static h => h with { InjectionIndex = 50 });

        Assert.Same(project.Layers[0], result.Layers[0]);
        Assert.Equal(50, ((SimpleHook)Find(result, baseHook.Id, 1)).InjectionIndex);

        // When the topmost occurrence is read-only the edit is refused even if a lower layer could take it.
        var reversed = Project(Layer("custom", false, baseHook), Layer("shipped", true, baseHook));
        var error = Assert.Throws<InvalidOperationException>(() => HookEdits.UpdateSimple(reversed, baseHook.Id, static h => h with { InjectionIndex = 1 }));
        Assert.Contains("shipped", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_hook_in_a_second_manifest_is_found()
    {
        var other = Simple("A") with { AssemblyName = "Other.dll" };
        var layer = new Layer("base", LayerRole.Base, false, null, [new Manifest(_assembly, [Simple("B")], [], []), new Manifest("Other.dll", [other], [], [])]);
        var project = Project(layer);

        var result = HookEdits.UpdateSimple(project, other.Id, static h => h with { InjectionIndex = 77 });

        Assert.Equal(77, ((SimpleHook)result.Layers[0].Manifests[1].Hooks[0]).InjectionIndex);
        Assert.Same(project.Layers[0].Manifests[0], result.Layers[0].Manifests[0]);
    }

    [Fact]
    public void KindOf_names_the_kind_of_each_hook()
    {
        Assert.Equal(HookKind.Simple, HookEdits.KindOf(Simple("A")));
        Assert.Equal(HookKind.Modify, HookEdits.KindOf(Modify("B")));
        Assert.Equal(HookKind.InitializeOxide, HookEdits.KindOf(InitOxide()));
        Assert.Equal(HookKind.CSharp, HookEdits.KindOf(EditorCorpus.CSharp("C", "A.dll", "T", EditorCorpus.Init)));
    }

    [Fact]
    public void KnownOpCodes_contains_ldfld_ldelem_any_box_and_stloc_2()
    {
        var known = HookEdits.KnownOpCodes;

        Assert.Contains("ldfld", known);
        Assert.Contains("ldelem_any", known);
        Assert.Contains("box", known);
        Assert.Contains("stloc_2", known);
        Assert.Contains("ldarg_0", known);
        Assert.Contains("stloc_s", known);
        Assert.DoesNotContain("ldelem.any", known);
        Assert.DoesNotContain(known, static name => name.Contains('.', StringComparison.Ordinal));
        Assert.Equal(known.Order(StringComparer.Ordinal), known);
        Assert.Equal(known.Count, known.Distinct().Count());
        Assert.Same(known, HookEdits.KnownOpCodes);
    }

    [Fact]
    public void KnownOpCodes_uses_the_engines_names_including_the_prefix_opcodes()
    {
        var known = HookEdits.KnownOpCodes;

        // Cecil's OpCode.Name has a trailing dot for these ("constrained."); the engine knows them by the lower-cased field name.
        foreach (var name in new[] { "unaligned", "volatile", "tail", "constrained", "readonly", "no" })
        {
            Assert.Contains(name, known);
            Assert.DoesNotContain(name + "_", known);
        }

        // The same names as the engine's table: the lower-cased public OpCodes field names (re-derived here).
        var derived = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static f => f.FieldType == typeof(OpCode))
            .Select(static f => f.Name.ToLowerInvariant())
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(derived, known);
    }

    [Fact]
    public void Every_known_opcode_resolves_in_the_engines_opcode_table()
    {
        // OpCodeTable is internal to Core; it is reached by reflection so no InternalsVisibleTo is needed.
        var table = typeof(PatchEngine).Assembly.GetType("Oxide.Patcher.Patching.Weaving.OpCodeTable");
        Assert.NotNull(table);
        var tryGet = table!.GetMethod("TryGet", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(tryGet);

        foreach (var name in HookEdits.KnownOpCodes)
        {
            var arguments = new object?[] { name, null };
            Assert.True((bool)tryGet!.Invoke(null, arguments)!, $"The engine does not accept the opcode '{name}'.");
        }
    }

    [Fact]
    public void NewInstruction_builds_an_instruction_and_rejects_an_unknown_opcode()
    {
        var instruction = HookEdits.NewInstruction("ldelem_any", OpType.Type, "Assembly-CSharp|IOEntity/IOSlot");

        Assert.Equal(new InstructionData("ldelem_any", OpType.Type, "Assembly-CSharp|IOEntity/IOSlot", false), instruction);

        // The operand is not validated.
        Assert.Equal("not a number", HookEdits.NewInstruction("ldc_i4", OpType.Int32, "not a number").Operand);
        Assert.Null(HookEdits.NewInstruction("nop", OpType.None, null).Operand);

        var error = Assert.Throws<ArgumentException>(() => HookEdits.NewInstruction("ldelem.any", OpType.None, null));
        Assert.Contains("ldelem.any", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => HookEdits.NewInstruction("frobnicate", OpType.None, null));
        Assert.Throws<ArgumentException>(() => HookEdits.NewInstruction("LDARG_0", OpType.None, null));
    }

    [Fact]
    public void NewInstruction_stores_the_operand_in_the_shape_the_legacy_files_use()
    {
        // The legacy editor wrote a number for the combo-box kinds (Instruction, Variable, Parameter) and the text box content for every other kind.
        Assert.Equal(5L, HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "5").Operand);
        Assert.Equal(2L, HookEdits.NewInstruction("ldloc_s", OpType.Variable, "2").Operand);
        Assert.Equal(-1L, HookEdits.NewInstruction("ldloc_s", OpType.Variable, "-1").Operand);
        Assert.Equal(3L, HookEdits.NewInstruction("ldarg_s", OpType.Parameter, " 3 ").Operand);
        Assert.Equal(12L, HookEdits.NewInstruction("brtrue_s", OpType.Instruction, "+12").Operand);
        Assert.Equal("abc", HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "abc").Operand);
        Assert.Equal("0x10", HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "0x10").Operand);
        Assert.Equal("1.5", HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "1.5").Operand);
        Assert.Equal("99999999999999999999", HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "99999999999999999999").Operand);
        Assert.Null(HookEdits.NewInstruction("brfalse_s", OpType.Instruction, null).Operand);

        // Every other kind keeps the text, as in the real files ("VariableIndex": "5", "SByte": "10").
        Assert.Equal("5", HookEdits.NewInstruction("stloc", OpType.VariableIndex, "5").Operand);
        Assert.Equal("5", HookEdits.NewInstruction("ldc_i4", OpType.Int32, "5").Operand);
        Assert.Equal("10", HookEdits.NewInstruction("ldc_i4_s", OpType.SByte, "10").Operand);
        Assert.Equal("5", HookEdits.NewInstruction("ldc_i8", OpType.Int64, "5").Operand);
        Assert.Equal("5", HookEdits.NewInstruction("ldstr", OpType.String, "5").Operand);
        Assert.Equal("0.0", HookEdits.NewInstruction("ldc_r4", OpType.Single, "0.0").Operand);
    }

    [Fact]
    public void NewInstruction_is_value_equal_to_the_instruction_the_importer_reads_from_the_same_json()
    {
        const string json = """
            {"Name":"P","TargetDirectory":"t","Manifests":[{"AssemblyName":"Assembly-CSharp.dll","Hooks":[{"Type":"Modify","Hook":{
              "InjectionIndex":37,"RemoveCount":0,
              "Instructions":[
                {"OpCode":"brfalse_s","OpType":"Instruction","Operand":37},
                {"OpCode":"ldloc_s","OpType":"Variable","Operand":3},
                {"OpCode":"ldarg_s","OpType":"Parameter","Operand":1},
                {"OpCode":"stloc","OpType":"VariableIndex","Operand":"5"},
                {"OpCode":"ldc_i4","OpType":"Int32","Operand":"7"},
                {"OpCode":"ldstr","OpType":"String","Operand":"5"},
                {"OpCode":"nop","OpType":"None"}],
              "HookTypeName":"Modify","Name":"Loaded","HookName":"Loaded","AssemblyName":"Assembly-CSharp.dll","TypeName":"SleepingBag","Flagged":false,
              "Signature":{"Exposure":2,"Name":"DestroyBag","ReturnType":"System.Boolean","Parameters":["System.UInt64"]},"MSILHash":"h","HookCategory":"Entity"}}],
              "Modifiers":[],"Fields":[]}]}
            """;
        var (project, diagnostics) = LegacyOpjReader.Read(Encoding.UTF8.GetBytes(json));
        Assert.NotNull(project);
        Assert.Empty(diagnostics);
        var loaded = Assert.IsType<ModifyHook>(project!.Layers[0].Manifests[0].Hooks.Single()).Instructions;

        ImmutableArray<InstructionData> built =
        [
            HookEdits.NewInstruction("brfalse_s", OpType.Instruction, "37"),
            HookEdits.NewInstruction("ldloc_s", OpType.Variable, "3"),
            HookEdits.NewInstruction("ldarg_s", OpType.Parameter, "1"),
            HookEdits.NewInstruction("stloc", OpType.VariableIndex, "5"),
            HookEdits.NewInstruction("ldc_i4", OpType.Int32, "7"),
            HookEdits.NewInstruction("ldstr", OpType.String, "5"),
            HookEdits.NewInstruction("nop", OpType.None, null),
        ];

        Assert.Equal(loaded.Length, built.Length);
        for (var i = 0; i < built.Length; i++)
        {
            Assert.Equal(loaded[i], built[i]);
        }
    }

    [Fact]
    public void The_two_documented_fixes_are_expressible()
    {
        var originalPath = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        var fixedPath = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_FIXED");
        Assert.SkipWhen(string.IsNullOrEmpty(originalPath) || !File.Exists(originalPath), "OXIDE_TEST_RUST_OPJ is not set.");
        Assert.SkipWhen(string.IsNullOrEmpty(fixedPath) || !File.Exists(fixedPath), "OXIDE_TEST_RUST_FIXED is not set.");
        var original = Read(originalPath!);
        var expected = Read(fixedPath!);

        var hooks = original.Layers.SelectMany(static l => l.Manifests).SelectMany(static m => m.Hooks).ToList();
        var project = original;

        // Fix 1: the five VehicleEngineController`1 Modify hooks become Simple hooks.
        var vehicle = new Dictionary<string, (ReturnBehavior Return, string Arguments)>
        {
            ["OnEngineStart"] = (ReturnBehavior.ExitWhenValidType, "this.owner, a0"),
            ["OnEngineStarted"] = (ReturnBehavior.Continue, "this.owner, a0"),
            ["OnEngineStop"] = (ReturnBehavior.ExitWhenValidType, "this.owner"),
            ["OnEngineStopped"] = (ReturnBehavior.Continue, "this.owner"),
            ["OnEngineStartFinished"] = (ReturnBehavior.Continue, "this.owner"),
        };
        var vehicleHooks = hooks.OfType<ModifyHook>().Where(static h => h.TypeName == "VehicleEngineController`1").ToList();
        Assert.Equal(vehicle.Count, vehicleHooks.Count);
        foreach (var hook in vehicleHooks)
        {
            var (returnBehavior, arguments) = vehicle[hook.HookName];
            project = HookEdits.ConvertToSimple(project, hook.Id, returnBehavior, ArgumentBehavior.UseArgumentString, arguments);
        }

        // Fix 2: OnWireClear [patch] (Modify) and OnWireClear (Simple) on WireTool.
        var patch = hooks.OfType<ModifyHook>().Single(static h => h.Name == "OnWireClear [patch]");
        var slot = HookEdits.NewInstruction("ldelem_any", OpType.Type, "Assembly-CSharp|IOEntity/IOSlot");
        project = HookEdits.UpdateModify(project, patch.Id, hook =>
        {
            Assert.Equal("ldelem_ref", hook.Instructions[5].OpCode);
            Assert.Equal("ldelem_ref", hook.Instructions[10].OpCode);
            Assert.Equal("stloc_1", hook.Instructions[25].OpCode);

            return hook with
            {
                Instructions = hook.Instructions
                    .SetItem(5, slot)
                    .SetItem(10, slot)
                    .SetItem(25, hook.Instructions[25] with { OpCode = "stloc_2" }),
            };
        });
        var wire = hooks.OfType<SimpleHook>().Single(static h => h.Name == "OnWireClear" && h.TypeName == "WireTool");
        Assert.Equal("a1, l0, a2, l1, a3", wire.ArgumentString);
        project = HookEdits.UpdateSimple(project, wire.Id, static hook => hook with { ArgumentString = "a1, l0, a2, l2, a3" });

        // The whole project is compared by value (Project, layers, manifests, every hook in order).
        Assert.Equal(expected.Layers.Length, project.Layers.Length);
        Assert.Equal(expected.Layers.Sum(static l => l.Manifests.Length), project.Layers.Sum(static l => l.Manifests.Length));
        var expectedHooks = expected.Layers.SelectMany(static l => l.Manifests).SelectMany(static m => m.Hooks).ToList();
        var actualHooks = project.Layers.SelectMany(static l => l.Manifests).SelectMany(static m => m.Hooks).ToList();
        Assert.Equal(expectedHooks.Count, actualHooks.Count);
        for (var i = 0; i < expectedHooks.Count; i++)
        {
            Assert.True(expectedHooks[i].Equals(actualHooks[i]), $"Hook {i} ({expectedHooks[i].Name}) differs from Rust.fixed.opj.");
        }

        Assert.Equal(expected, project);
        Assert.NotEqual(original, project);
    }

    private static Project Read(string path)
    {
        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(path));
        Assert.NotNull(project);
        Assert.DoesNotContain(diagnostics, static d => d.Severity == Oxide.Patcher.Diagnostics.Severity.Error);

        return project!;
    }
}
