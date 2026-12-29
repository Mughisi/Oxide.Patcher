using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Model;

public class ModelEqualityTests
{
    private static readonly MethodSignature _signature = new(MethodExposure.Public, "System.Void", "Run", ["System.Int32"]);

    private static SimpleHook Simple(int index = 4) =>
        new(HookId.From("A.dll", "T", _signature, "H"), "H", "OnH", null, null, "A.dll", "T", _signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = index
        };

    private static ModifyHook Modify(string opCode = "nop") =>
        new(HookId.From("A.dll", "T", _signature, "M"), "M", "OnM", null, null, "A.dll", "T", _signature, "hash", false, null, null, 1, null)
        {
            InjectionIndex = 2,
            Instructions = [new InstructionData(opCode, OpType.None, null, false), new InstructionData("ldc_i4", OpType.None, 7L, false)]
        };

    private static ModifierDefinition Modifier(Exposure last = Exposure.Public) =>
        new("Mod", "A.dll", "T", ModifierType.Field, [Exposure.Private, last],
            new ModifierSignature([Exposure.Private], "f", "System.Int32", []), "h", false, null);

    private static Layer BuildLayer(int simpleIndex = 4, string opCode = "nop", Exposure exposure = Exposure.Public) =>
        new("main", LayerRole.Base, false, "build-1",
        [
            new Manifest(
                "A.dll",
                [Simple(simpleIndex), Modify(opCode)],
                [Modifier(exposure)],
                [new NewField("NewF", "A.dll", "T", "System.Int32", false, null)])
        ]);

    [Fact]
    public void Layers_built_from_separate_arrays_are_equal_and_have_equal_hash_codes()
    {
        var a = BuildLayer();
        var b = BuildLayer();

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void Layers_differ_when_one_hook_differs()
    {
        Assert.NotEqual(BuildLayer(), BuildLayer(simpleIndex: 5));
        Assert.NotEqual(BuildLayer(), BuildLayer(opCode: "pop"));
        Assert.NotEqual(BuildLayer(), BuildLayer(exposure: Exposure.Internal));
    }

    [Fact]
    public void Default_and_empty_arrays_are_equal_everywhere()
    {
        var withDefault = new Manifest("A.dll", default, default, default);
        var withEmpty = new Manifest("A.dll", [], [], []);

        Assert.Equal(withEmpty, withDefault);
        Assert.Equal(withEmpty.GetHashCode(), withDefault.GetHashCode());
        Assert.Equal(new Layer("l", LayerRole.Base, false, null, default), new Layer("l", LayerRole.Base, false, null, []));
        Assert.Equal(new Project("p", "d", null, default), new Project("p", "d", null, []));
    }

    [Fact]
    public void Projects_compare_their_layers_by_value()
    {
        var a = new Project("p", "dir", null, [BuildLayer()]);
        var b = new Project("p", "dir", null, [BuildLayer()]);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, new Project("p", "dir", null, [BuildLayer(simpleIndex: 9)]));
    }

    [Fact]
    public void Hooks_of_different_kinds_are_never_equal_even_with_the_same_base_values()
    {
        HookDefinition simple = Simple();
        HookDefinition init = new InitOxideHook(
            simple.Id, simple.Name, simple.HookName, null, null, simple.AssemblyName, simple.TypeName, simple.Signature,
            simple.MsilHash, false, null, null, 0, null)
        {
            InjectionIndex = 4
        };

        Assert.False(simple.Equals(init));
        Assert.False(init.Equals(simple));
        Assert.False(simple.Equals((object)init));
    }

    [Fact]
    public void ModifyHook_equality_compares_instructions_by_value()
    {
        Assert.Equal(Modify(), Modify());
        Assert.Equal(Modify().GetHashCode(), Modify().GetHashCode());
        Assert.NotEqual(Modify(), Modify("pop"));
        Assert.NotEqual(Modify(), Modify() with { Instructions = default });
        Assert.Equal(Modify() with { Instructions = default }, Modify() with { Instructions = [] });
    }

    [Fact]
    public void HookId_From_matches_the_pinned_value_because_ids_are_stored_in_files()
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Boolean", "DoThing", ["System.Int32", "System.String"]);

        // Ids are persisted in .opj v2 files: a change to the hashing must fail here and needs a file format decision.
        Assert.Equal("fddbbeb246d5ee33", HookId.From("Assembly-CSharp.dll", "Outer/Inner", signature, "OnThing").Value);
    }
}
