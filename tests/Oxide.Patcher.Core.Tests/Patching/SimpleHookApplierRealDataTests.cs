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
/// The Simple hook applier over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>), the vanilla assemblies
/// (<c>OXIDE_TEST_RUST_MANAGED</c>) and the Oxide.Core of the patched folder (<c>OXIDE_TEST_RUST_PATCHED</c>), compared with
/// <see cref="LegacySimple"/>, the legacy code run on the same method. Read only: output stays in memory.
/// </summary>
public sealed class SimpleHookApplierRealDataTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    /// <summary>
    /// One legacy application: the dump of the new body, or the reason the legacy code could not apply the hook.
    /// </summary>
    private static (string? Dump, string? Problem) ApplyLegacy(LegacySimple legacy, SimpleHook hook, AssemblyDefinition oxideCore, string managed, MethodDefinition method, bool writeBack)
    {
        var run = legacy.Apply(hook, oxideCore, managed, method, writeBack);

        return run.Applied
            ? (IlAssert.DumpFull(run.Weaver!.Instructions, run.Weaver.Variables, run.Weaver.Handlers), null)
            : (null, (run.Problem ?? "returned false") + ": " + string.Join("; ", run.Messages));
    }

    [Fact]
    public void Every_Simple_hook_of_the_Rust_project_applies_in_merged_order_with_the_instructions_of_the_legacy_code()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");

        var (legacy, why) = LegacySimple.Instance;
        Assert.SkipWhen(legacy is null, "the legacy sources are not available: " + why);
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);

        // Two copies of the vanilla assemblies: the applier works on one (the body stays vanilla until its weaver is applied, as the
        // engine does it), the legacy code on the other (it applied each hook to the body before the next one).
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), diagnostics);
        var legacyLoader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var oxideCore = new AssemblyLoader(new DiskAssemblyStore(patched), new DiagnosticList()).LoadOriginal("Oxide.Core.dll", null);
        Assert.NotNull(oxideCore);
        var oxide = OxideInterface.Load(oxideCore);

        var simpleTotal = 0;
        var comparedHooks = 0;
        var identicalHooks = 0;
        var accessibleMember = 0;
        var mixedMethodHooks = 0;
        var mixedIdentical = 0;
        var mixedBothFailed = 0;
        var mixedDifferent = new List<string>();
        var legacyFailedToo = new List<string>();
        var differences = new List<string>();
        var runtimeCorlibOnly = new List<string>();
        var applierFailures = new List<string>();
        var warnings = 0;
        var jumpTargetWarnings = 0;
        var mergedJumpTargetWarnings = 0;

        foreach (var manifest in resolved.Manifests)
        {
            var assembly = loader.LoadOriginal(manifest.AssemblyName, null)!;
            var legacyAssembly = legacyLoader.LoadOriginal(manifest.AssemblyName, null)!;
            var index = new AssemblyIndex(assembly);
            var legacyIndex = new AssemblyIndex(legacyAssembly);
            var byId = manifest.Hooks.ToDictionary(h => h.Hook.Id, h => h.Hook);
            simpleTotal += manifest.Hooks.Count(h => h.Hook is SimpleHook);

            var groups = manifest.Hooks
                .Select(h => (h.Hook, Method: index.FindMethod(h.Hook.TypeName, h.Hook.Signature)))
                .GroupBy(h => h.Method);
            foreach (var group in groups)
            {
                var hooks = group.Select(g => g.Hook).ToArray();
                if (group.Key is null || hooks.Any(h => h is not SimpleHook))
                {
                    // Modify and InitOxide hooks change the body between the Simple hooks, so each Simple hook is compared alone on the vanilla body;
                    // one whose index only exists after an earlier hook fails in both.
                    foreach (var alone in hooks.OfType<SimpleHook>())
                    {
                        mixedMethodHooks++;
                        if (group.Key is null)
                        {
                            continue;
                        }

                        var aloneLegacyMethod = legacyIndex.FindMethod(alone.TypeName, alone.Signature)!;
                        var aloneWeaver = new ILWeaver(group.Key.Body, group.Key.Module);
                        var aloneBefore = diagnostics.Items.Count;
                        var aloneResult = new SimpleHookApplier().Apply(alone, new HookApplyContext(assembly, group.Key, aloneWeaver, oxide, loader, byId, diagnostics));
                        jumpTargetWarnings += diagnostics.Items.Skip(aloneBefore).Count(d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
                        var (legacyDump, legacyProblem) = ApplyLegacy(legacy, alone, oxideCore, managed, aloneLegacyMethod, writeBack: false);
                        if (legacyProblem is not null && aloneResult.Outcome == HookOutcome.Failed)
                        {
                            mixedBothFailed++;
                        }
                        else if (legacyDump is not null && aloneResult.Outcome == HookOutcome.Applied && legacyDump == IlAssert.DumpFull(aloneWeaver.Instructions, aloneWeaver.Variables, aloneWeaver.ExceptionHandlers))
                        {
                            mixedIdentical++;
                        }
                        else
                        {
                            mixedDifferent.Add($"{alone.Name}: applier {aloneResult.Outcome} {aloneResult.Reason}; legacy {legacyProblem ?? "applied"}");
                        }
                    }

                    continue;
                }

                var method = group.Key;
                var legacyMethod = legacyIndex.FindMethod(hooks[0].TypeName, hooks[0].Signature)!;
                var weaver = new ILWeaver(method.Body, method.Module);
                var context = new HookApplyContext(assembly, method, weaver, oxide, loader, byId, diagnostics);
                var applier = new SimpleHookApplier();
                var methodName = method.DeclaringType.FullName + "::" + method.Name;

                var allApplied = true;
                var legacyAllApplied = true;
                foreach (var hook in hooks.Cast<SimpleHook>())
                {
                    var before = diagnostics.Items.Count;
                    var result = applier.Apply(hook, context);
                    var raised = diagnostics.Items.Skip(before).Where(d => d.Severity == Severity.Warning).ToArray();
                    warnings += raised.Count(d => d.Code != DiagnosticCodes.InjectionAtJumpTarget);
                    mergedJumpTargetWarnings += raised.Count(d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
                    var (_, problem) = ApplyLegacy(legacy, hook, oxideCore, managed, legacyMethod, writeBack: true);
                    if (problem is not null)
                    {
                        legacyAllApplied = false;
                    }

                    if (result.Outcome != HookOutcome.Applied)
                    {
                        allApplied = false;
                        (problem is null ? applierFailures : legacyFailedToo).Add($"{hook.Name} ({methodName}): applier {result.Reason}" + (problem is null ? string.Empty : "; legacy " + problem));
                        break;
                    }
                }

                comparedHooks += hooks.Length;
                if (!allApplied || !legacyAllApplied)
                {
                    continue;
                }

                weaver.Apply(method.Body);
                var ours = IlAssert.DumpFull(method).Split('\n');
                var theirs = IlAssert.DumpFull(legacyMethod).Split('\n');
                if (ours.SequenceEqual(theirs))
                {
                    identicalHooks += hooks.Length;
                }
                else if (ours.SequenceEqual(theirs.Select(l => l.Replace("@System.Private.CoreLib", "@mscorlib", StringComparison.Ordinal))))
                {
                    // Only the scope of the core library differs: legacy imported System.Boolean with typeof(bool), which names the runtime this
                    // test runs on (System.Private.CoreLib); the legacy tool ran on .NET Framework, where that is mscorlib, the module's own.
                    runtimeCorlibOnly.Add(methodName);
                }
                else if (methodName == LegacyComparison.AccessibleMemberMethod && ours.SequenceEqual(theirs.Select(LegacyComparison.AccessibleMember)))
                {
                    accessibleMember += hooks.Length;
                }
                else
                {
                    var line = Enumerable.Range(0, Math.Min(ours.Length, theirs.Length)).FirstOrDefault(i => ours[i] != theirs[i]);
                    differences.Add($"{methodName} ({string.Join(", ", hooks.Select(h => h.Name))}): new [{ours[line]}] legacy [{theirs[line]}]");
                }
            }
        }

        // 771 Simple hooks. 712 sit on methods with only Simple hooks: all of them apply, in merged order, to exactly the instructions the legacy code produced.
        // The other 59 share a method with Modify or InitOxide hooks, so each is compared alone on the vanilla body: 40 identical, 18 fail in both (their index only
        // exists once an earlier hook has added instructions) and OnCowMilk: its argument l1 is a local that the Modify hook before it creates, so alone the legacy
        // code pushed nothing for it and the applier refuses.
        Assert.Equal(771, simpleTotal);
        Assert.Equal(59, mixedMethodHooks);
        Assert.Equal(40, mixedIdentical);
        Assert.Equal(18, mixedBothFailed);
        Assert.StartsWith("OnCowMilk:", Assert.Single(mixedDifferent), StringComparison.Ordinal);
        Assert.True(differences.Count == 0, string.Join("\n", differences));
        Assert.Equal(712, comparedHooks);
        Assert.Equal(707, identicalHooks);
        // The two hooks of one method whose argument string names a protected field: the public property is read instead.
        Assert.Equal(2, accessibleMember);

        // Besides those two, the three hooks whose argument string has a true or false literal differ from the legacy tool only in the scope of the boxed
        // System.Boolean, as explained above; every other instruction, operand scope, local variable and exception handler is identical.
        Assert.Equal(
            ["DecayEntity::DoDemolish", "DecayEntity::DoImmediateDemolish", "RelationshipManager::sendofflineinvite"],
            runtimeCorlibOnly.Order(StringComparer.Ordinal));
        Assert.Equal(0, warnings);
        // No hook is injected at an instruction that a switch case jumps to.
        Assert.Equal(0, mergedJumpTargetWarnings);
        Assert.Equal(0, jumpTargetWarnings);
        Assert.Empty(differences);
        Assert.Empty(applierFailures);
        Assert.Empty(legacyFailedToo);
    }
}
