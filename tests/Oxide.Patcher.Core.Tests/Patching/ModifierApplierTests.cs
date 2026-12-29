using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.Models.Exposure;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The modifier applier against the legacy algorithm (<c>Patcher.ApplyModifier</c> and <c>ReplaceExposure</c> in <c>legacy/src/Patching/Patcher.cs</c>).
/// </summary>
public sealed class ModifierApplierTests
{
    private const string _source = """
        public class Holder
        {
            private int PrivField;
            public int PubField;
            protected int ProtField;
            internal int IntField;
            private static int StaticField;
            protected internal int ProtInternalField;
            private protected int PrivProtField;

            private void PrivMethod() { }
            public void PubMethod(int a, string b) { }
            public void PubMethod(int a) { }
            public static void StaticMethod() { }
            private void ToStatic() { }
            protected internal void ProtInternalMethod() { }
            private protected void PrivProtMethod() { }

            public int Both { get; private set; }
            public int ReadOnly { get; }
            public static int StaticBoth { get; set; }
            public static int StaticReadOnly { get; }
            public int InternalGetter { internal get; set; }

            private class NestedPriv { }
            public class NestedPub { }
            public class NestedToStatic { }
        }

        internal class InternalType { }
        public class PublicType { }
        public static class StaticType { }
        public class PlainType { }
        """;

    private const ModifierType _typeKind = ModifierType.Type;

    private static string Snapshot(ModifierFixture fixture) =>
        string.Join(
            "\n",
            fixture.Assembly.MainModule.GetTypes().SelectMany(t => new[] { $"{t.FullName} {t.Attributes}" }
                .Concat(t.Fields.Select(f => $"{t.FullName}::{f.Name} {f.Attributes}"))
                .Concat(t.Methods.Select(m => $"{t.FullName}::{m.Name} {m.Attributes}"))));

    private static ModifierResult Apply(ModifierFixture fixture, ModifierDefinition modifier) =>
        new ModifierApplier().Apply(modifier, fixture.Assembly, fixture.Diagnostics);

    [Fact]
    public void Exposure_change_for_field_method_property_getter_and_setter_and_type_and_nested_type()
    {
        var fixture = ModifierFixture.Create(_source);
        var holder = fixture.Type("Holder");

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Private], [Public])).Outcome);
        Assert.True(holder.Fields.Single(f => f.Name == "PrivField").IsPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PubField", [Public], [Private])).Outcome);
        Assert.True(holder.Fields.Single(f => f.Name == "PubField").IsPrivate);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "ProtField", [Protected], [Internal])).Outcome);
        Assert.True(holder.Fields.Single(f => f.Name == "ProtField").IsAssembly);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "IntField", [Internal], [Protected])).Outcome);
        Assert.True(holder.Fields.Single(f => f.Name == "IntField").IsFamily);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "PrivMethod", [Private], [Public])).Outcome);
        Assert.True(holder.Methods.Single(m => m.Name == "PrivMethod").IsPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "Both", [Public, Private], [Private, Public])).Outcome);
        var both = holder.Properties.Single(p => p.Name == "Both");
        Assert.True(both.GetMethod.IsPrivate);
        Assert.True(both.SetMethod.IsPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "InternalType", "InternalType", [Private], [Public])).Outcome);
        Assert.True(fixture.Type("InternalType").IsPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "PublicType", "PublicType", [Public], [Private])).Outcome);
        Assert.True(fixture.Type("PublicType").IsNotPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "Holder/NestedPriv", "NestedPriv", [Private], [Public])).Outcome);
        Assert.True(fixture.Type("Holder/NestedPriv").IsNestedPublic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "Holder/NestedPub", "NestedPub", [Public], [Private])).Outcome);
        Assert.True(fixture.Type("Holder/NestedPub").IsNestedPrivate);
    }

    [Fact]
    public void A_method_overload_is_found_by_its_parameter_types()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "PubMethod", [Public], [Private], ["System.Int32"]));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var overloads = fixture.Type("Holder").Methods.Where(m => m.Name == "PubMethod").ToList();
        Assert.True(overloads.Single(m => m.Parameters.Count == 1).IsPrivate);
        Assert.True(overloads.Single(m => m.Parameters.Count == 2).IsPublic);
    }

    [Fact]
    public void Making_a_method_or_accessor_static_clears_HasThis_and_leaves_ExplicitThis()
    {
        // Legacy set only the Static flag; a static method whose signature still has HasThis is invalid metadata (ECMA-335 II.15.3) that ILVerify cannot see.
        var fixture = ModifierFixture.Create(_source);
        var holder = fixture.Type("Holder");
        Assert.True(holder.Methods.Single(m => m.Name == "ToStatic").HasThis);

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "ToStatic", [Private], [Private, Static]));
        Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "Both", [Public, Private], [Public, Private, Static]));
        Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "ReadOnly", [Public, Null], [Public, Static]));

        var made = new[]
        {
            holder.Methods.Single(m => m.Name == "ToStatic"),
            holder.Properties.Single(p => p.Name == "Both").GetMethod,
            holder.Properties.Single(p => p.Name == "Both").SetMethod,
            holder.Properties.Single(p => p.Name == "ReadOnly").GetMethod,
        };
        Assert.All(made, static m => Assert.True(m.IsStatic));
        Assert.All(made, static m => Assert.False(m.HasThis, m.Name));
        Assert.All(made, static m => Assert.False(m.ExplicitThis, m.Name));
    }

    [Fact]
    public void Static_toggle_and_static_abstract_sealed_on_types()
    {
        var fixture = ModifierFixture.Create(_source);
        var holder = fixture.Type("Holder");

        // A second exposure entry of Static makes the target static; a single entry makes it instance.
        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PubField", [Public], [Public, Static])).Outcome);
        Assert.True(holder.Fields.Single(f => f.Name == "PubField").IsStatic);
        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "StaticField", [Private], [Private])).Outcome);
        Assert.False(holder.Fields.Single(f => f.Name == "StaticField").IsStatic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "ToStatic", [Private], [Private, Static])).Outcome);
        Assert.True(holder.Methods.Single(m => m.Name == "ToStatic").IsStatic);
        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "StaticMethod", [Public], [Public])).Outcome);
        Assert.False(holder.Methods.Single(m => m.Name == "StaticMethod").IsStatic);

        // Properties: [get, set, Static] makes both static, [get, Static] makes a getter-only property static, [get] makes it instance.
        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "Both", [Public, Private], [Public, Private, Static])).Outcome);
        var both = holder.Properties.Single(p => p.Name == "Both");
        Assert.True(both.GetMethod.IsStatic);
        Assert.True(both.SetMethod.IsStatic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "ReadOnly", [Public, Null], [Public, Static])).Outcome);
        Assert.True(holder.Properties.Single(p => p.Name == "ReadOnly").GetMethod.IsStatic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "StaticBoth", [Public, Public], [Public, Public])).Outcome);
        Assert.True(holder.Properties.Single(p => p.Name == "StaticBoth").GetMethod.IsStatic);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "StaticReadOnly", [Public, Null], [Public])).Outcome);
        Assert.False(holder.Properties.Single(p => p.Name == "StaticReadOnly").GetMethod.IsStatic);

        // Types: Static means abstract and sealed together.
        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "PlainType", "PlainType", [Public], [Public, Static])).Outcome);
        var plain = fixture.Type("PlainType");
        Assert.True(plain.IsAbstract);
        Assert.True(plain.IsSealed);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "StaticType", "StaticType", [Public], [Public])).Outcome);
        var unstatic = fixture.Type("StaticType");
        Assert.False(unstatic.IsAbstract);
        Assert.False(unstatic.IsSealed);

        Assert.Equal(HookOutcome.Applied, Apply(fixture, ModifierFixture.Modifier(_typeKind, "Holder/NestedToStatic", "NestedToStatic", [Public], [Public, Static])).Outcome);
        Assert.True(fixture.Type("Holder/NestedToStatic").IsAbstract);
        Assert.True(fixture.Type("Holder/NestedToStatic").IsSealed);
    }

    [Fact]
    public void The_exposure_arithmetic_leaves_the_other_attribute_bits_alone()
    {
        var fixture = ModifierFixture.Create(_source);
        var field = fixture.Type("Holder").Fields.Single(f => f.Name == "StaticField");
        var before = field.Attributes;

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "StaticField", [Private], [Public, Static]));

        Assert.Equal((before & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public, field.Attributes);
    }

    [Fact]
    public void Missing_target_returns_Failed_and_carries_on_instead_of_throwing()
    {
        var fixture = ModifierFixture.Create(_source);
        var missing = new[]
        {
            ModifierFixture.Modifier(ModifierType.Field, "Holder", "NoSuchField", [Private], [Public]),
            ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Public], [Private]), // the recorded exposure no longer matches
            ModifierFixture.Modifier(ModifierType.Field, "NoSuchType", "PrivField", [Private], [Public]),
            ModifierFixture.Modifier(ModifierType.Method, "Holder", "NoSuchMethod", [Private], [Public]),
            ModifierFixture.Modifier(ModifierType.Method, "Holder", "PrivMethod", [Private], [Public], ["System.Int32"]),
            ModifierFixture.Modifier(ModifierType.Method, "Holder", "PrivMethod", [Public], [Private]),
            ModifierFixture.Modifier(ModifierType.Property, "Holder", "NoSuchProperty", [Public, Public], [Private, Private]),
            ModifierFixture.Modifier(ModifierType.Property, "Holder", "Both", [Public, Public], [Private, Private]),
            ModifierFixture.Modifier(_typeKind, "NoSuchType", "NoSuchType", [Private], [Public]),
        };

        var results = missing.Select(m => Apply(fixture, m)).ToList();

        Assert.All(results, r => Assert.Equal(HookOutcome.Failed, r.Outcome));
        Assert.All(results, r => Assert.False(string.IsNullOrEmpty(r.Reason)));
        Assert.Equal(missing.Length, fixture.Diagnostics.Items.Count(d => d.Code == DiagnosticCodes.ModifierTargetMissing && d.Severity == Severity.Error));

        // The next modifier still applies.
        var next = Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Private], [Public]));
        Assert.Equal(HookOutcome.Applied, next.Outcome);
        Assert.True(fixture.Type("Holder").Fields.Single(f => f.Name == "PrivField").IsPublic);
    }

    [Fact]
    public void A_flagged_modifier_is_Skipped_with_a_warning_and_changes_nothing()
    {
        var fixture = ModifierFixture.Create(_source);

        var result = Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Private], [Public], flagged: true));

        Assert.Equal(HookOutcome.Skipped, result.Outcome);
        Assert.True(fixture.Type("Holder").Fields.Single(f => f.Name == "PrivField").IsPrivate);
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.FlaggedItemIgnored && d.Severity == Severity.Warning);
    }

    [Fact]
    public void Exposure_lists_too_short_for_the_target_return_Failed_and_change_nothing()
    {
        var fixture = ModifierFixture.Create(_source);
        var holder = fixture.Type("Holder");
        var invalid = new[]
        {
            ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Private], []),
            ModifierFixture.Modifier(ModifierType.Method, "Holder", "PrivMethod", [Private], []),
            ModifierFixture.Modifier(ModifierType.Property, "Holder", "Both", [Public, Private], [Private]), // has a setter, so two entries are needed
            ModifierFixture.Modifier(_typeKind, "InternalType", "InternalType", [Private], []),
            ModifierFixture.Modifier(_typeKind, "InternalType", "InternalType", [], [Public]),
        };

        var results = invalid.Select(m => Apply(fixture, m)).ToList();

        Assert.All(results, r => Assert.Equal(HookOutcome.Failed, r.Outcome));
        Assert.Equal(invalid.Length, fixture.Diagnostics.Items.Count(d => d.Code == DiagnosticCodes.InvalidModifierExposure));
        Assert.True(holder.Fields.Single(f => f.Name == "PrivField").IsPrivate);
        Assert.True(holder.Properties.Single(p => p.Name == "Both").GetMethod.IsPublic);
        Assert.True(fixture.Type("InternalType").IsNotPublic);
    }

    [Fact]
    public void Applying_a_modifier_twice_is_safe_the_second_finds_the_changed_member_or_fails_without_throwing()
    {
        var fixture = ModifierFixture.Create(_source);
        var modifier = ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivField", [Private], [Public]);

        var first = Apply(fixture, modifier);
        var second = Apply(fixture, modifier);

        Assert.Equal(HookOutcome.Applied, first.Outcome);
        Assert.Equal(HookOutcome.Failed, second.Outcome);
        Assert.True(fixture.Type("Holder").Fields.Single(f => f.Name == "PrivField").IsPublic);
    }

    [Fact]
    public void Visibility_is_replaced_not_subtracted_so_members_legacy_could_not_handle_get_the_requested_exposure()
    {
        // Legacy subtracted the flag of the recorded exposure; for these members that is not their visibility and it wrote invalid bits.
        var fixture = ModifierFixture.Create(_source);
        var holder = fixture.Type("Holder");

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "ProtInternalField", [Protected], [Public]));
        Assert.True(holder.Fields.Single(f => f.Name == "ProtInternalField").IsPublic);

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Field, "Holder", "PrivProtField", [Internal], [Public]));
        Assert.True(holder.Fields.Single(f => f.Name == "PrivProtField").IsPublic);

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "ProtInternalMethod", [Protected], [Public]));
        Assert.True(holder.Methods.Single(m => m.Name == "ProtInternalMethod").IsPublic);

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "PrivProtMethod", [Internal], [Private]));
        Assert.True(holder.Methods.Single(m => m.Name == "PrivProtMethod").IsPrivate);

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Property, "Holder", "InternalGetter", [Protected, Public], [Public, Public]));
        Assert.True(holder.Properties.Single(p => p.Name == "InternalGetter").GetMethod.IsPublic);

        // A type is found by name alone, whatever exposure was recorded for it.
        Apply(fixture, ModifierFixture.Modifier(_typeKind, "InternalType", "InternalType", [Public], [Private]));
        Assert.True(fixture.Type("InternalType").IsNotPublic);
        Apply(fixture, ModifierFixture.Modifier(_typeKind, "PublicType", "PublicType", [Private], [Private]));
        Assert.True(fixture.Type("PublicType").IsPublic);
        Apply(fixture, ModifierFixture.Modifier(_typeKind, "Holder/NestedPub", "NestedPub", [Private], [Public]));
        Assert.True(fixture.Type("Holder/NestedPub").IsNestedPublic);
    }

    [Fact]
    public void Only_visibility_bits_change_when_the_exposure_does_and_nothing_else()
    {
        var fixture = ModifierFixture.Create(_source);
        var method = fixture.Type("Holder").Methods.Single(m => m.Name == "PubMethod" && m.Parameters.Count == 1);
        var before = method.Attributes;

        Apply(fixture, ModifierFixture.Modifier(ModifierType.Method, "Holder", "PubMethod", [Public], [Private], ["System.Int32"]));

        Assert.Equal((before & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Private, method.Attributes);
    }

    [Theory]
    [InlineData(ModifierType.Field, "PrivField", Static)]
    [InlineData(ModifierType.Field, "PrivField", Null)]
    [InlineData(ModifierType.Method, "PrivMethod", Static)]
    [InlineData(ModifierType.Property, "Both", Null)]
    [InlineData(ModifierType.Type, "InternalType", Protected)]
    [InlineData(ModifierType.Type, "InternalType", Internal)]
    public void A_target_exposure_that_is_not_a_visibility_returns_Failed_and_changes_nothing(ModifierType kind, string member, Exposure target)
    {
        var fixture = ModifierFixture.Create(_source);
        var typeName = kind == ModifierType.Type ? member : "Holder";
        var signature = kind == ModifierType.Property ? new[] { Public, Private } : [Private];
        var before = Snapshot(fixture);

        var result = Apply(fixture, ModifierFixture.Modifier(kind, typeName, member, signature, kind == ModifierType.Property ? [target, Public] : [target]));

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains(fixture.Diagnostics.Items, d => d.Code == DiagnosticCodes.InvalidModifierExposure);
        Assert.Equal(before, Snapshot(fixture));
    }

    private const string _differentialSource = """
        public class D
        {
            private int FPrivate; protected int FProtected; public int FPublic; internal int FInternal;
            private static int SFPrivate; protected static int SFProtected; public static int SFPublic; internal static int SFInternal;
            private void MPrivate() { } protected void MProtected() { } public void MPublic() { } internal void MInternal() { }
            private static void SMPrivate() { } protected static void SMProtected() { } public static void SMPublic() { } internal static void SMInternal() { }
            public virtual void MVirtual() { }

            public int PubPub { get; set; }
            public int PubPriv { get; private set; }
            public int PrivPub { private get; set; }
            public int PubProt { get; protected set; }
            protected int ProtProt { get; set; }
            public int PubRead { get; }
            private int PrivRead { get; }
            protected int ProtRead { get; }
            public static int StaticPubPub { get; set; }
            public static int StaticPubRead { get; }

            public class NPub { }
            private class NPriv { }
            public static class NStatic { }
            public sealed class NSealed { }
            public abstract class NAbstract { }
        }

        public class TPub { }
        internal class TInternal { }
        public static class TStatic { }
        public abstract class TAbstract { }
        public sealed class TSealed { }
        """;

    [Fact]
    public void The_result_equals_the_legacy_patcher_for_every_kind_and_exposure_where_the_recorded_exposure_is_the_real_one()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the comparison with the legacy code runs on Windows only");
        var (legacy, why) = LegacyModifiers.Instance;
        Assert.SkipWhen(legacy is null, "the legacy sources are not available: " + why);

        var bytes = ModifierFixture.Compile(_differentialSource);
        Exposure[] visibilities = [Private, Protected, Public, Internal];
        var cases = new List<ModifierDefinition>();

        foreach (var (name, recorded) in new[]
        {
            ("FPrivate", Private), ("FProtected", Protected), ("FPublic", Public), ("FInternal", Internal),
            ("SFPrivate", Private), ("SFProtected", Protected), ("SFPublic", Public), ("SFInternal", Internal),
        })
        {
            foreach (var target in visibilities)
            {
                cases.Add(ModifierFixture.Modifier(ModifierType.Field, "D", name, [recorded], [target]));
                cases.Add(ModifierFixture.Modifier(ModifierType.Field, "D", name, [recorded], [target, Static]));
            }
        }

        foreach (var (name, recorded) in new[]
        {
            ("MPrivate", Private), ("MProtected", Protected), ("MPublic", Public), ("MInternal", Internal), ("MVirtual", Public),
            ("SMPrivate", Private), ("SMProtected", Protected), ("SMPublic", Public), ("SMInternal", Internal),
        })
        {
            foreach (var target in visibilities)
            {
                cases.Add(ModifierFixture.Modifier(ModifierType.Method, "D", name, [recorded], [target]));
                cases.Add(ModifierFixture.Modifier(ModifierType.Method, "D", name, [recorded], [target, Static]));
            }
        }

        foreach (var (name, getter, setter) in new[]
        {
            ("PubPub", Public, Public), ("PubPriv", Public, Private), ("PrivPub", Private, Public), ("PubProt", Public, Protected),
            ("ProtProt", Protected, Protected), ("StaticPubPub", Public, Public),
        })
        {
            foreach (var targetGetter in visibilities)
            {
                foreach (var targetSetter in visibilities)
                {
                    cases.Add(ModifierFixture.Modifier(ModifierType.Property, "D", name, [getter, setter], [targetGetter, targetSetter]));
                    cases.Add(ModifierFixture.Modifier(ModifierType.Property, "D", name, [getter, setter], [targetGetter, targetSetter, Static]));
                }
            }
        }

        foreach (var (name, getter) in new[] { ("PubRead", Public), ("PrivRead", Private), ("ProtRead", Protected), ("StaticPubRead", Public) })
        {
            foreach (var target in visibilities)
            {
                cases.Add(ModifierFixture.Modifier(ModifierType.Property, "D", name, [getter, Null], [target]));
                cases.Add(ModifierFixture.Modifier(ModifierType.Property, "D", name, [getter, Null], [target, Static]));
            }
        }

        foreach (var (name, recorded) in new[]
        {
            ("TPub", Public), ("TInternal", Private), ("TStatic", Public), ("TAbstract", Public), ("TSealed", Public),
            ("D/NPub", Public), ("D/NPriv", Private), ("D/NStatic", Public), ("D/NSealed", Public), ("D/NAbstract", Public),
        })
        {
            foreach (var target in new[] { Private, Public })
            {
                cases.Add(ModifierFixture.Modifier(_typeKind, name, name, [recorded], [target]));
                cases.Add(ModifierFixture.Modifier(_typeKind, name, name, [recorded], [target, Static]));
            }
        }

        var differences = new List<string>();
        foreach (var modifier in cases)
        {
            var mine = ModifierFixture.Create(bytes);
            var theirs = ModifierFixture.Create(bytes);
            var result = Apply(mine, modifier);
            var run = legacy!.Apply(modifier, theirs.Assembly);

            if (result.Outcome != HookOutcome.Applied || !run.Applied || Snapshot(mine) != Snapshot(theirs))
            {
                differences.Add($"{modifier.Type} {modifier.Name} [{string.Join(",", modifier.Signature.Exposure)}] -> [{string.Join(",", modifier.TargetExposure)}]: new {result.Outcome} {result.Reason}; legacy {(run.Applied ? "applied" : run.Problem)}");
            }
        }

        Assert.True(differences.Count == 0, $"{differences.Count} of {cases.Count} differ\n{string.Join("\n", differences)}");
    }
}
