using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The modifier applier and the field injector over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>) and the vanilla assemblies
/// (<c>OXIDE_TEST_RUST_MANAGED</c>), in memory: every modifier and new field of the project is applied, then the result is compared member by
/// member with the assemblies the legacy tool shipped (<c>OXIDE_TEST_RUST_PATCHED</c>, read with Cecil, never written to).
/// </summary>
public sealed class ModifierApplierRealDataTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    [Fact]
    public void Every_modifier_and_new_field_of_the_real_project_applies_and_matches_the_shipped_patched_assemblies()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");

        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);

        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), diagnostics);
        var oxideCore = new AssemblyLoader(new DiskAssemblyStore(patched), new DiagnosticList()).LoadOriginal("Oxide.Core.dll", null);
        Assert.NotNull(oxideCore);

        var modifierApplier = new ModifierApplier();
        var fieldInjector = new FieldInjector();
        var assemblies = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
        var fieldResults = new List<(NewField Field, FieldResult Result)>();
        var modifierResults = new List<(ModifierDefinition Modifier, ModifierResult Result)>();

        // As the engine will: every assembly's fields first, then the modifiers.
        foreach (var manifest in resolved.Manifests)
        {
            var assembly = loader.LoadOriginal(manifest.AssemblyName, null);
            Assert.NotNull(assembly);
            assemblies[manifest.AssemblyName] = assembly;
            foreach (var field in manifest.Fields)
            {
                fieldResults.Add((field, fieldInjector.Inject(field, assembly, oxideCore.MainModule, diagnostics)));
            }
        }

        // A modifier that makes a method static clears HasThis (legacy left it set): the output equals the legacy tool's only if no real modifier
        // makes an instance method or accessor static.
        var instanceMethods = assemblies.Values.SelectMany(a => a.MainModule.GetTypes()).SelectMany(t => t.Methods).Where(m => !m.IsStatic).ToList();

        foreach (var manifest in resolved.Manifests)
        {
            foreach (var modifier in manifest.Modifiers)
            {
                modifierResults.Add((modifier, modifierApplier.Apply(modifier, assemblies[manifest.AssemblyName], diagnostics)));
            }
        }

        Assert.Empty(instanceMethods.Where(m => m.IsStatic).Select(m => m.FullName));

        string Items(IEnumerable<string> items) => string.Join("\n", items);
        var notApplied = modifierResults.Where(r => r.Result.Outcome != HookOutcome.Applied).Select(r => $"{r.Modifier.AssemblyName} {r.Modifier.Name}: {r.Result.Outcome} {r.Result.Reason}").ToList();
        var fieldsNotApplied = fieldResults.Where(r => r.Result.Outcome != HookOutcome.Applied).Select(r => $"{r.Field.AssemblyName} {r.Result.Name}: {r.Result.Outcome} {r.Result.Reason}").ToList();
        Assert.True(
            modifierResults.Count == 1508 && notApplied.Count == 0 && fieldResults.Count == 4 && fieldsNotApplied.Count == 0,
            $"modifiers {modifierResults.Count} (not applied {notApplied.Count}), fields {fieldResults.Count} (not applied {fieldsNotApplied.Count})\n{Items(notApplied)}\n{Items(fieldsNotApplied)}\n{Items(diagnostics.Items.Select(d => d.Code + " " + d.Message))}");

        // Exactly: all 1,508 modifiers and all 4 new fields of the project apply; none is skipped or fails.
        Assert.Equal(
            (1508, 0, 0, 4, 0, 0),
            (
                modifierResults.Count(r => r.Result.Outcome == HookOutcome.Applied),
                modifierResults.Count(r => r.Result.Outcome == HookOutcome.Skipped),
                modifierResults.Count(r => r.Result.Outcome == HookOutcome.Failed),
                fieldResults.Count(r => r.Result.Outcome == HookOutcome.Applied),
                fieldResults.Count(r => r.Result.Outcome == HookOutcome.Skipped),
                fieldResults.Count(r => r.Result.Outcome == HookOutcome.Failed)));

        // Cecil can write what was changed (in memory).
        foreach (var assembly in assemblies.Values)
        {
            using var output = new MemoryStream();
            assembly.Write(output);
            Assert.True(output.Length > 0);
        }

        // Compare with the assemblies the legacy tool shipped.
        var shipped = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assemblies.Keys)
        {
            shipped[name] = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(patched, name))));
        }

        var ours = assemblies.ToDictionary(p => p.Key, p => new AssemblyIndex(p.Value), StringComparer.OrdinalIgnoreCase);
        var theirs = shipped.ToDictionary(p => p.Key, p => new AssemblyIndex(p.Value), StringComparer.OrdinalIgnoreCase);
        var differences = new List<string>();
        foreach (var (modifier, _) in modifierResults)
        {
            var mine = ModifierView.Describe(modifier, ours[modifier.AssemblyName]);
            var legacy = ModifierView.Describe(modifier, theirs[modifier.AssemblyName]);
            if (mine != legacy)
            {
                differences.Add($"{modifier.AssemblyName} {modifier.Type} {modifier.Name}: new [{mine}] shipped [{legacy}]");
            }
        }

        foreach (var (field, _) in fieldResults)
        {
            var mine = ModifierView.DescribeField(field, ours[field.AssemblyName]);
            var legacy = ModifierView.DescribeField(field, theirs[field.AssemblyName]);
            if (mine != legacy)
            {
                differences.Add($"{field.AssemblyName} field {field.TypeName}::{field.Name}: new [{mine}] shipped [{legacy}]");
            }
        }

        Assert.True(differences.Count == 0, $"{differences.Count} differences\n{Items(differences)}");

        // The comparison has teeth: 1,482 of the 1,508 modifiers change their target (the vanilla member is not in the shipped state), so the
        // zero differences above are not an artefact of both sides being untouched. The other 26 change nothing in this vanilla build: the
        // modifier asks for the exposure the member already has (a member that is already static, or one recorded with the same target as its
        // signature), so legacy leaves them alone as well.
        var vanillaLoader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var vanilla = assemblies.Keys.ToDictionary(n => n, n => new AssemblyIndex(vanillaLoader.LoadOriginal(n, null)!), StringComparer.OrdinalIgnoreCase);
        var unchanged = modifierResults.Where(r => ModifierView.Describe(r.Modifier, vanilla[r.Modifier.AssemblyName]) == ModifierView.Describe(r.Modifier, ours[r.Modifier.AssemblyName])).Select(r => r.Modifier.Name).ToList();
        Assert.Equal(26, unchanged.Count);
        Assert.Equal([903, 448, 130, 27], [
            modifierResults.Count(r => r.Modifier.Type == ModifierType.Field),
            modifierResults.Count(r => r.Modifier.Type == ModifierType.Method),
            modifierResults.Count(r => r.Modifier.Type == ModifierType.Property),
            modifierResults.Count(r => r.Modifier.Type == ModifierType.Type)]);
        Assert.DoesNotContain(diagnostics.Items, d => d.Code.StartsWith("OXP3", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_modifier_of_the_real_project_gives_the_same_attributes_as_the_legacy_code()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the comparison with the legacy code runs on Windows only");
        var (legacy, why) = LegacyModifiers.Instance;
        Assert.SkipWhen(legacy is null, "the legacy sources are not available: " + why);

        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);

        // Two copies of the vanilla assemblies, the same modifiers in the same order: one through the new applier, one through the legacy code.
        var diagnostics = new DiagnosticList();
        var newLoader = new AssemblyLoader(new DiskAssemblyStore(managed), diagnostics);
        var legacyLoader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var applier = new ModifierApplier();
        var differences = new List<string>();
        var legacyApplied = 0;
        var newApplied = 0;
        var compared = 0;
        foreach (var manifest in resolved.Manifests)
        {
            var mine = newLoader.LoadOriginal(manifest.AssemblyName, null)!;
            var theirs = legacyLoader.LoadOriginal(manifest.AssemblyName, null)!;
            var mineIndex = new AssemblyIndex(mine);
            var theirsIndex = new AssemblyIndex(theirs);
            foreach (var modifier in manifest.Modifiers)
            {
                var result = applier.Apply(modifier, mine, diagnostics);
                var run = legacy!.Apply(modifier, theirs);
                newApplied += result.Outcome == HookOutcome.Applied ? 1 : 0;
                legacyApplied += run.Applied ? 1 : 0;
                compared++;
                var after = ModifierView.Raw(modifier, mineIndex);
                var legacyAfter = ModifierView.Raw(modifier, theirsIndex);
                if (after != legacyAfter)
                {
                    differences.Add($"{manifest.AssemblyName} {modifier.Name}: new [{after}] legacy [{legacyAfter}]");
                }
            }
        }

        Assert.True(differences.Count == 0, $"{differences.Count} differences\n{string.Join("\n", differences)}");
        Assert.Equal(1508, compared);
        Assert.Equal(1508, newApplied);
        Assert.Equal(1508, legacyApplied);
    }

    /// <summary>
    /// What a modifier changes of its target, as text: visibility, static, abstract, sealed, virtual and final flags.
    /// </summary>
    private static class ModifierView
    {
        public static string Describe(ModifierDefinition modifier, AssemblyIndex index)
        {
            var type = index.FindType(modifier.TypeName);
            if (type is null)
            {
                return "type missing";
            }

            return modifier.Type switch
            {
                ModifierType.Type => Type(type),
                ModifierType.Field => Join(type.Fields.Where(f => f.Name == modifier.Signature.Name).Select(Field)),
                ModifierType.Method => Join(Methods(index, type, modifier).Select(Method)),
                ModifierType.Property => Join(type.Properties.Where(p => p.Name == modifier.Signature.Name).Select(p => "get " + Method(p.GetMethod) + " set " + Method(p.SetMethod))),
                _ => "unknown kind",
            };
        }

        /// <summary>
        /// The raw attribute words of the target (and of both accessors of a property): everything the modifier can have changed.
        /// </summary>
        public static string Raw(ModifierDefinition modifier, AssemblyIndex index)
        {
            var type = index.FindType(modifier.TypeName);
            if (type is null)
            {
                return "type missing";
            }

            return modifier.Type switch
            {
                ModifierType.Type => ((uint)type.Attributes).ToString("x8", CultureInfo.InvariantCulture),
                ModifierType.Field => Join(type.Fields.Where(f => f.Name == modifier.Signature.Name).Select(f => ((ushort)f.Attributes).ToString("x4", CultureInfo.InvariantCulture))),
                ModifierType.Method => Join(Methods(index, type, modifier).Select(m => ((ushort)m.Attributes).ToString("x4", CultureInfo.InvariantCulture))),
                ModifierType.Property => Join(type.Properties.Where(p => p.Name == modifier.Signature.Name).Select(p => $"{(p.GetMethod is null ? "none" : ((ushort)p.GetMethod.Attributes).ToString("x4", CultureInfo.InvariantCulture))} {(p.SetMethod is null ? "none" : ((ushort)p.SetMethod.Attributes).ToString("x4", CultureInfo.InvariantCulture))}")),
                _ => "unknown kind",
            };
        }

        public static string DescribeField(NewField field, AssemblyIndex index)
        {
            var type = index.FindType(field.TypeName);
            if (type is null)
            {
                return "type missing";
            }

            return Join(type.Fields.Where(f => f.Name == field.Name).Select(f => $"{f.FieldType.FullName} in {f.FieldType.Scope.Name} {f.Attributes}"));
        }

        private static string Join(IEnumerable<string> items)
        {
            var list = items.ToList();

            return list.Count == 0 ? "member missing" : string.Join(" | ", list);
        }

        private static IEnumerable<MethodDefinition> Methods(AssemblyIndex index, TypeDefinition type, ModifierDefinition modifier)
        {
            var wanted = new MethodSignature(MethodExposure.Public, modifier.Signature.FullTypeName, modifier.Signature.Name, modifier.Signature.Parameters);
            var methods = index.FindMethodByNameAndParameters(type.FullName, wanted);

            return methods.Count > 1 ? methods.Where(m => m.ReturnType.FullName == modifier.Signature.FullTypeName) : methods;
        }

        private static string Type(TypeDefinition type) =>
            $"{type.Attributes & TypeAttributes.VisibilityMask}{(type.IsAbstract ? " abstract" : string.Empty)}{(type.IsSealed ? " sealed" : string.Empty)}";

        private static string Field(FieldDefinition field) =>
            $"{field.Attributes & FieldAttributes.FieldAccessMask}{(field.IsStatic ? " static" : string.Empty)}";

        private static string Method(MethodDefinition? method) =>
            method is null
                ? "none"
                : $"{method.Attributes & MethodAttributes.MemberAccessMask}{(method.IsStatic ? " static" : string.Empty)}{(method.IsAbstract ? " abstract" : string.Empty)}{(method.IsVirtual ? " virtual" : string.Empty)}{(method.IsFinal ? " final" : string.Empty)}";
    }
}
