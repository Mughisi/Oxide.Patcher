using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The Modify, Initialize Oxide and Simple appliers over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>), the vanilla assemblies
/// (<c>OXIDE_TEST_RUST_MANAGED</c>) and the Oxide.Core of the patched folder (<c>OXIDE_TEST_RUST_PATCHED</c>), compared with the legacy
/// appliers (<see cref="LegacySimple"/>) on every method that carries a Modify or Initialize Oxide hook: all the hooks of the method, in
/// merged order, on one weaver for the new code, and one fresh weaver per hook written back to the body for the legacy code, as the legacy
/// patcher did it. Read only: output stays in memory, the folders are only read (the legacy code gets a copy of the vanilla folder).
/// </summary>
public sealed class ModifyHookApplierRealDataTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    /// <summary>
    /// Adds the new fields of a manifest to an assembly as the first pass of the legacy patcher did (<c>InjectCustomFields</c>), before any hook runs.
    /// </summary>
    private static void InjectFields(IEnumerable<NewField> fields, AssemblyDefinition target, Func<string, string, TypeDefinition?> findType)
    {
        foreach (var field in fields)
        {
            var parts = field.FieldType.Split('|');
            var type = findType(parts[0], parts[1]) ?? throw new InvalidOperationException($"The field type '{field.FieldType}' of {field.TypeName}::{field.Name} was not found.");
            var definition = new FieldDefinition(field.Name, FieldAttributes.Public | FieldAttributes.NotSerialized, target.MainModule.ImportReference(type));
            target.MainModule.GetType(field.TypeName).Fields.Add(definition);
        }
    }

    [Fact]
    public void Every_method_with_a_Modify_or_Initialize_Oxide_hook_gets_all_its_hooks_applied_in_merged_order_with_the_instructions_of_the_legacy_code()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the comparison with the legacy code runs on Windows only");

        var (legacy, why) = LegacySimple.Instance;
        Assert.SkipWhen(legacy is null, "the legacy sources are not available: " + why);
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);

        // The legacy Modify hook reads the assemblies its operands name from the target directory, Oxide.Core among them: give it a copy of the
        // vanilla folder with the Oxide.Core of the patched folder added (the two real folders are never written to).
        using var target = new TempDirectory();
        foreach (var file in Directory.EnumerateFiles(managed, "*.dll"))
        {
            File.Copy(file, target.Combine(Path.GetFileName(file)));
        }

        // Overwrite: the vanilla folder may hold an Oxide.Core.dll of its own; the one of the patched folder is the one this test is about.
        File.Copy(Path.Combine(patched, "Oxide.Core.dll"), target.Combine("Oxide.Core.dll"), overwrite: true);

        // Two copies of the vanilla assemblies: the new appliers work on one (the body stays vanilla until the weaver is applied, as the
        // engine does it), the legacy code on the other (it applied each hook to the body before the next one).
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), diagnostics);
        var legacyLoader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var oxideCore = new AssemblyLoader(new DiskAssemblyStore(patched), new DiagnosticList()).LoadOriginal("Oxide.Core.dll", null);
        Assert.NotNull(oxideCore);
        var oxide = OxideInterface.Load(oxideCore);
        var indexes = new Dictionary<AssemblyDefinition, AssemblyIndex>();

        TypeDefinition? FindType(AssemblyLoader assemblies, string assembly, string type)
        {
            var found = assembly == "Oxide.Core" ? oxideCore : assemblies.LoadOriginal(assembly + ".dll", null);
            if (found is null)
            {
                return null;
            }

            if (!indexes.TryGetValue(found, out var index))
            {
                indexes[found] = index = new AssemblyIndex(found);
            }

            return index.FindType(type);
        }

        // What the legacy Patcher.PatchSingleAssembly gave Modify hooks: the original of an assembly read again, with its new fields.
        var fieldsByAssembly = resolved.Manifests.ToDictionary(m => m.AssemblyName, m => m.Fields, StringComparer.OrdinalIgnoreCase);
        AssemblyDefinition PatchSingleAssembly(string assemblyName)
        {
            var assembly = AssemblyDefinition.ReadAssembly(
                new MemoryStream(File.ReadAllBytes(target.Combine(assemblyName))),
                new ReaderParameters { AssemblyResolver = new SourceAssemblyResolver(new DiskAssemblyStore(target.Path)), MetadataImporterProvider = new FacadeImporterProvider() });
            InjectFields(fieldsByAssembly[assemblyName], assembly, (a, t) => FindType(legacyLoader, a, t));

            return assembly;
        }

        var appliers = new IHookApplier[] { new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier() }.ToDictionary(a => a.HookType);

        var methods = 0;
        var hooks = 0;
        var modifyHooks = 0;
        var initHooks = 0;
        var simpleHooks = 0;
        var methodsWithSimple = 0;
        var applied = 0;
        var writtenAssemblies = 0;
        var identicalMethods = 0;
        var corlibOnlyMethods = new List<string>();
        var selfReferenceOnlyMethods = new List<string>();
        var staleTargetsResolved = new List<string>();
        var assembliesWithSelfReference = new List<string>();
        var differences = new List<string>();
        var bothFailed = new List<string>();
        var onlyNewFailed = new List<string>();
        var onlyLegacyFailed = new List<string>();
        var dirtyAfterFailure = new List<string>();
        var warnings = new List<string>();
        var unresolvedMethods = new List<string>();

        foreach (var manifest in resolved.Manifests)
        {
            var assembly = loader.LoadOriginal(manifest.AssemblyName, null)!;
            var legacyAssembly = legacyLoader.LoadOriginal(manifest.AssemblyName, null)!;
            InjectFields(manifest.Fields, assembly, (a, t) => FindType(loader, a, t));
            InjectFields(manifest.Fields, legacyAssembly, (a, t) => FindType(legacyLoader, a, t));
            var index = new AssemblyIndex(assembly);
            var legacyIndex = new AssemblyIndex(legacyAssembly);
            var byId = manifest.Hooks.ToDictionary(h => h.Hook.Id, h => h.Hook);

            var groups = manifest.Hooks
                .Select(h => (h.Hook, Method: index.FindMethod(h.Hook.TypeName, h.Hook.Signature)))
                .GroupBy(h => h.Method)
                .Where(g => g.Any(h => h.Hook is ModifyHook or InitOxideHook));
            foreach (var group in groups)
            {
                var methodHooks = group.Select(g => g.Hook).ToArray();
                if (group.Key is null)
                {
                    unresolvedMethods.AddRange(methodHooks.Select(h => h.Name));
                    continue;
                }

                var method = group.Key;
                var legacyMethod = legacyIndex.FindMethod(methodHooks[0].TypeName, methodHooks[0].Signature)!;
                var name = method.DeclaringType.FullName + "::" + method.Name;
                var weaver = new ILWeaver(method.Body, method.Module);
                var context = new HookApplyContext(assembly, method, weaver, oxide, loader, byId, diagnostics);
                methods++;
                methodsWithSimple += methodHooks.Any(h => h is SimpleHook) ? 1 : 0;

                foreach (var hook in methodHooks)
                {
                    hooks++;
                    modifyHooks += hook is ModifyHook ? 1 : 0;
                    initHooks += hook is InitOxideHook ? 1 : 0;
                    simpleHooks += hook is SimpleHook ? 1 : 0;

                    var before = IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);
                    var diagnosticsBefore = diagnostics.Items.Count;
                    var result = appliers[hook.GetType()].Apply(hook, context);
                    warnings.AddRange(diagnostics.Items.Skip(diagnosticsBefore).Where(d => d.Severity == Severity.Warning).Select(d => d.Code + " " + hook.Name));
                    var run = legacy!.Apply(hook, oxideCore, target.Path, legacyMethod, writeBack: true, PatchSingleAssembly);

                    var newApplied = result.Outcome == HookOutcome.Applied;
                    applied += newApplied && run.Applied ? 1 : 0;
                    if (!newApplied && !run.Applied)
                    {
                        bothFailed.Add($"{hook.Name} ({name}): applier {result.Reason}; legacy {run.Problem ?? string.Join("; ", run.Messages)}");
                        if (IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers) != before)
                        {
                            dirtyAfterFailure.Add(hook.Name);
                        }
                    }
                    else if (!newApplied)
                    {
                        onlyNewFailed.Add($"{hook.Name} ({name}): {result.Reason}");
                    }
                    else if (!run.Applied)
                    {
                        onlyLegacyFailed.Add($"{hook.Name} ({name}): legacy {run.Problem ?? string.Join("; ", run.Messages)}");
                    }
                }

                weaver.Apply(method.Body);
                var ours = IlAssert.DumpFull(method).Split('\n');
                var resolvedStale = LegacyComparison.ResolveStaleTargets(legacyMethod.Body);
                if (resolvedStale > 0)
                {
                    staleTargetsResolved.Add($"{name}: {resolvedStale}");
                }

                var theirs = IlAssert.DumpFull(legacyMethod).Split('\n');
                var ownScope = manifest.AssemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? manifest.AssemblyName[..^4] : manifest.AssemblyName;
                if (ours.SequenceEqual(theirs))
                {
                    identicalMethods++;
                }
                else if (ours.SequenceEqual(theirs.Select(LegacyComparison.BoxedBooleanScope)))
                {
                    // Only the scope of a boxed System.Boolean differs: legacy imported it with typeof(bool), which names the runtime this test runs
                    // on (System.Private.CoreLib); the legacy tool ran on .NET Framework, where that is mscorlib, the module's own.
                    corlibOnlyMethods.Add(name);
                }
                else if (ours.SequenceEqual(theirs.Select(LegacyComparison.BoxedBooleanScope).Select(l => LegacyComparison.SelfReferenceScope(l, ownScope, manifest.AssemblyName))))
                {
                    // Only how a member of the assembly being patched is referenced differs: legacy re-read the assembly for each operand, so it
                    // referred to its members through an assembly reference to the assembly itself ("@Assembly-CSharp"); the new code refers to
                    // them directly, as the module's own ("@Assembly-CSharp.dll"). The same member, the same instruction.
                    selfReferenceOnlyMethods.Add(name);
                }
                else
                {
                    var line = Enumerable.Range(0, Math.Min(ours.Length, theirs.Length)).FirstOrDefault(i => ours[i] != theirs[i]);
                    differences.Add($"{name} ({string.Join(", ", methodHooks.Select(h => h.Name))}): line {line}: new [{ours[line]}] legacy [{theirs[line]}]");
                }
            }

            if (assembly.MainModule.AssemblyReferences.Any(r => r.Name == assembly.Name.Name))
            {
                assembliesWithSelfReference.Add(manifest.AssemblyName);
            }

            // Cecil refuses to write an instruction whose operand is not of the kind its opcode takes (a local given as a number, say).
            if (groups.Any(g => g.Key is not null))
            {
                using var output = new MemoryStream();
                assembly.Write(output);
                writtenAssemblies++;
            }
        }

        var report = string.Join("\n", differences.Concat(bothFailed).Concat(onlyNewFailed).Concat(onlyLegacyFailed));
        Assert.True(differences.Count == 0 && onlyNewFailed.Count == 0 && onlyLegacyFailed.Count == 0, report);
        Assert.Empty(dirtyAfterFailure);
        Assert.Empty(unresolvedMethods);

        // The real project: 95 Modify hooks, the Initialize Oxide hook and 59 Simple hooks (the ones that sit on a method with a Modify or
        // Initialize Oxide hook; with the 712 on Simple-only methods compared in SimpleHookApplierRealDataTests that is all 771) on 78 methods.
        // Every one of the 155 applies, in merged order and on one weaver, with the new appliers and, hook by hook on the body as the previous
        // hook left it, with the legacy appliers: no hook fails in either. That includes the 18 Simple hooks whose index only exists once an
        // earlier hook has added instructions and OnCowMilk, whose argument l1 is a local that the Modify hook before it creates.
        Assert.Equal(78, methods);
        Assert.Equal(155, hooks);
        Assert.Equal(95, modifyHooks);
        Assert.Equal(1, initHooks);
        Assert.Equal(59, simpleHooks);
        Assert.Equal(41, methodsWithSimple);
        Assert.Equal(155, applied);
        Assert.True(writtenAssemblies > 0);
        Assert.Empty(bothFailed);

        // 51 methods have exactly the instructions, operands (with the scope each is imported from), locals and exception handlers of the legacy tool. The other 27 differ only in how
        // a member of the assembly being patched is referenced: the shipped legacy assembly has a reference from Assembly-CSharp to itself, the new output refers to its own members directly.
        Assert.Equal(51, identicalMethods);
        Assert.Empty(corlibOnlyMethods);
        Assert.Equal(27, selfReferenceOnlyMethods.Count);
        Assert.Empty(assembliesWithSelfReference);

        // ConVar.Debugging::invis (hook OnPlayerUnvanished [Patch]: six instructions out, six in) has two jumps elsewhere in the method that
        // target the second removed instruction; legacy left them pointing at it and the shipped binary lands them on the second inserted
        // instruction, the same place. The oracle resolves them the way the written binary does; the new code retargets them itself, and the
        // method is then identical up to the scope spelling counted above.
        Assert.Equal(["ConVar.Debugging::invis: 2"], staleTargetsResolved);

        // None of the 155 is injected at an instruction that a switch case jumps to.
        Assert.Empty(warnings);
    }
}
