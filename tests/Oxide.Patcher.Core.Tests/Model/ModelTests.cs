using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Model;

public class ModelTests
{
    private static MethodSignature Signature(params string[] parameters) =>
        new(MethodExposure.Public, "System.Void", "Run", [.. parameters]);

    [Fact]
    public void MethodSignature_equality_compares_parameters_by_value()
    {
        var a = Signature("System.Int32", "System.String");
        var b = Signature("System.Int32", "System.String");
        var c = Signature("System.Int32", "System.Object");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.NotEqual(Signature(), Signature("System.Int32"));
        Assert.Equal(Signature(), new MethodSignature(MethodExposure.Public, "System.Void", "Run", default));
    }

    [Fact]
    public void HookId_From_is_stable_and_depends_on_all_four_parts()
    {
        var signature = Signature("System.Int32");
        var id = HookId.From("Assembly-CSharp", "Outer/Inner", signature, "OnThing");

        Assert.Equal(id, HookId.From("Assembly-CSharp", "Outer/Inner", signature, "OnThing"));
        Assert.Equal(16, id.Value.Length);
        Assert.Matches("^[0-9a-f]{16}$", id.Value);

        Assert.NotEqual(id, HookId.From("Other", "Outer/Inner", signature, "OnThing"));
        Assert.NotEqual(id, HookId.From("Assembly-CSharp", "Outer", signature, "OnThing"));
        Assert.NotEqual(id, HookId.From("Assembly-CSharp", "Outer/Inner", Signature("System.String"), "OnThing"));
        Assert.NotEqual(id, HookId.From("Assembly-CSharp", "Outer/Inner", signature, "OnOther"));
    }

    [Fact]
    public void HookId_From_does_not_confuse_parts_that_share_a_joined_spelling()
    {
        var signature = Signature();

        Assert.NotEqual(
            HookId.From("ab", "c", signature, "n"),
            HookId.From("a", "bc", signature, "n"));
    }

    [Fact]
    public void DiagnosticList_HasErrors_is_true_only_for_Error_severity()
    {
        var list = new DiagnosticList();
        Assert.False(list.HasErrors);

        list.Report(new Diagnostic("OXP0000", Severity.Info, "info"));
        list.Report(new Diagnostic("OXP0000", Severity.Warning, "warning"));
        Assert.False(list.HasErrors);
        Assert.Equal(2, list.Items.Count);

        list.Report(new Diagnostic("OXP0000", Severity.Error, "error"));
        Assert.True(list.HasErrors);
        Assert.Equal(3, list.Items.Count);
    }

    [Fact]
    public void Hooks_carry_their_kind_specific_properties_and_Disabled_defaults_to_false()
    {
        var signature = Signature();
        var id = HookId.From("A", "T", signature, "H");
        var hook = new SimpleHook(id, "H", "OnH", null, null, "A", "T", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 4,
            ReturnBehavior = ReturnBehavior.ExitWhenNonNull,
        };

        Assert.False(hook.Disabled);
        Assert.Equal(IndexBase.Modified, hook.IndexBase);
        Assert.Equal(ArgumentBehavior.None, hook.ArgumentBehavior);
        Assert.True((hook with { Disabled = true }).Disabled);
        Assert.IsAssignableFrom<HookDefinition>(hook);
    }

    [Fact]
    public void ModifierSignature_equality_compares_sequences_by_value()
    {
        var a = new ModifierSignature([Exposure.Public, Exposure.Static], "Name", "System.Int32", ["System.String"]);
        var b = new ModifierSignature([Exposure.Public, Exposure.Static], "Name", "System.Int32", ["System.String"]);
        var c = new ModifierSignature([Exposure.Public], "Name", "System.Int32", ["System.String"]);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void Enums_keep_the_numeric_values_of_the_legacy_files()
    {
        Assert.Equal(3, (int)MethodExposure.Internal);
        Assert.Equal(5, (int)Exposure.Null);
        Assert.Equal(3, (int)ModifierType.Type);
        Assert.Equal(4, (int)ReturnBehavior.ExitWhenNonNull);
        Assert.Equal(4, (int)ArgumentBehavior.UseArgumentString);
        Assert.Equal(16, (int)OpType.VariableIndex);
    }

    [Fact]
    public void Model_composes_into_a_project()
    {
        var manifest = new Manifest("A", ImmutableArray<HookDefinition>.Empty, ImmutableArray<ModifierDefinition>.Empty, ImmutableArray<NewField>.Empty);
        var layer = new Layer("base", LayerRole.Base, true, null, [manifest]);
        var project = new Project("P", "Managed", null, [layer]);

        Assert.Single(project.Layers);
        Assert.Equal("A", project.Layers[0].Manifests[0].AssemblyName);
    }
}
