using System.Collections.Immutable;
using System.Diagnostics;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Golden;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The engine with verification on over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>, <c>OXIDE_TEST_RUST_MANAGED</c>, Oxide.Core from
/// <c>OXIDE_TEST_RUST_PATCHED</c>), all in memory. The references of every assembly resolve to the game's own managed folder.
/// </summary>
public sealed class IlVerifierRealDataTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    [Fact]
    public async Task With_verification_on_the_real_Rust_project_rolls_back_exactly_the_methods_with_new_ILVerify_errors()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);
        var hooks = resolved.Manifests.SelectMany(m => m.Hooks).ToDictionary(h => h.Hook.Id, h => h.Hook);
        var recorder = new RecordingFactory(new IlVerifierFactory());
        var log = new CapturingLogger<PatchEngine>();
        var engine = new PatchEngine([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()], new ModifierApplier(), new FieldInjector(), recorder, log);
        var input = new OneFileOverlay(new DiskAssemblyStore(managed), "Oxide.Core.dll", new DiskAssemblyStore(patched));

        var clock = Stopwatch.StartNew();
        var output = new InMemoryAssemblyStore();
        var report = await engine.PatchAsync(resolved, new PatchOptions(Verify: true), input, output, null, TestContext.Current.CancellationToken);
        var elapsed = clock.Elapsed;

        // 695 hooked methods are verified, one call per assembly. 4 have errors their unpatched version does not have, all from the hook data in Rust.opj and present in the
        // legacy-shipped assemblies too: 3 Modify hooks of VehicleEngineController`1 pass the generic TOwner field to CallHook without a `box`, and the WireTool Modify hook
        // stores an IOEntity into an IOSlot local. The culprit of each is found by weaving one hook less and verifying again.
        // The 49 methods whose tiny header gained a local (no init-locals flag) are verified as if the flag were set. The 18 methods that return from inside a try block have
        // their returns moved out of it, and the two hooks of BasePlayer::StopServerDemoRecording read the public property RecordFilename, so these verify clean.
        var patchedCalls = recorder.Calls.Where(c => c.Patched).ToList();
        var first = patchedCalls.GroupBy(c => c.Assembly).Select(g => g.First()).ToList();
        Assert.Equal(695, first.Sum(c => c.Methods));
        Assert.Equal([4, 3], patchedCalls.Except(first).Select(c => c.Methods));
        Assert.Equal(
            ["StackUnexpected 5 in 4"],
            first.SelectMany(c => c.Errors).GroupBy(e => e.Code).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()} in {g.Select(e => e.Method).Distinct().Count()}"));
        Assert.Equal(4, recorder.Calls.Where(c => !c.Patched).Sum(c => c.Methods));
        Assert.Empty(recorder.Calls.Where(c => !c.Patched).SelectMany(c => c.Errors));

        var rolledBack = report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => hooks[h.Id]).Select(h => $"{h.TypeName}::{h.Signature.Name}").Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(
        [
            "VehicleEngineController`1::FinishStartingEngine", "VehicleEngineController`1::StopEngine", "VehicleEngineController`1::TryStartEngine",
            "WireTool::AttemptClearSlot",
        ],
            rolledBack);

        // Their 7 hooks fail (a rolled back method loses every hook on it): 6 Modify hooks (the 5 on the three VehicleEngineController`1
        // methods and OnWireClear [patch] of WireTool::AttemptClearSlot) and 1 Simple hook (OnWireClear on the same WireTool method, which is
        // itself valid). Every other hook, modifier and field applies, and nothing is left unverified.
        var byKind = report.Hooks
            .GroupBy(h => $"{hooks[h.Id].GetType().Name} {h.Outcome}")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        Assert.Equal(["InitOxideHook Applied 1", "ModifyHook Applied 89", "ModifyHook Failed 6", "SimpleHook Applied 770", "SimpleHook Failed 1"], byKind);
        Assert.Equal(
            ["ModifyHook VehicleEngineController`1::FinishStartingEngine", "ModifyHook VehicleEngineController`1::StopEngine", "ModifyHook VehicleEngineController`1::StopEngine",
             "ModifyHook VehicleEngineController`1::TryStartEngine", "ModifyHook VehicleEngineController`1::TryStartEngine", "ModifyHook WireTool::AttemptClearSlot",
             "SimpleHook WireTool::AttemptClearSlot"],
            report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => hooks[h.Id]).Select(h => $"{h.GetType().Name} {h.TypeName}::{h.Signature.Name}").Order(StringComparer.Ordinal));

        // One culprit per method, told the instruction and what is wrong there; the other 3 hooks are told which hook it was.
        var reasons = report.Hooks.Where(h => h.Outcome == HookOutcome.Failed).ToList();
        TestContext.Current.TestOutputHelper?.WriteLine(string.Join("\n", reasons.Select(h => h.Name + ": " + h.Reason)));
        Assert.Equal(
            ["OnEngineStart", "OnEngineStartFinished", "OnEngineStop", "OnWireClear [patch]"],
            reasons.Where(h => h.Reason!.StartsWith("This hook makes ", StringComparison.Ordinal)).Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, reasons.Count(h => h.Reason!.StartsWith("Not applied because hook '", StringComparison.Ordinal)));
        Assert.Equal(
            "Not applied because hook 'OnWireClear [patch]' on the same method failed verification, so WireTool::AttemptClearSlot keeps its original code.",
            Assert.Single(reasons, h => h.Name == "OnWireClear").Reason);
        Assert.StartsWith(
            "This hook makes WireTool::AttemptClearSlot invalid, so the method keeps its original code. At `stloc_1` (instruction ",
            Assert.Single(reasons, h => h.Name == "OnWireClear [patch]").Reason,
            StringComparison.Ordinal);

        // One OXP3030 per failed hook, nothing else.
        Assert.Equal(
            [$"{DiagnosticCodes.VerifierRejectedMethod} 7"],
            report.Diagnostics.GroupBy(d => d.Code).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"));
        Assert.Equal(1508, report.Modifiers.Count(m => m.Outcome == HookOutcome.Applied));
        Assert.Equal(4, report.Fields.Count(f => f.Outcome == HookOutcome.Applied));
        // One problem per failed hook (the 7 hooks of the 4 rolled back methods), nothing else.
        Assert.Equal(7, report.Problems);

        // The written output: every method that kept its hooks is identical to the legacy-shipped one (691 = 695 - 4) once the engine's return
        // relocation has been run on the shipped method too (new output = legacy output + the same relocation pass; it changes exactly the 18
        // methods the engine reported moving returns in, none of them rolled back), and every rolled back method is identical to the vanilla
        // one, after the assembly was serialised once more.
        var (shippedIdentical, vanillaIdentical, relocated, different) = Compare(resolved, report, output, patched, managed);
        Assert.Empty(different);
        Assert.Equal(691, shippedIdentical);
        Assert.Equal(4, vanillaIdentical);
        Assert.Equal(18, relocated.Count);
        Assert.Equal(ReturnRelocation.Reported(log.Lines.Select(l => l.Message)).Order(StringComparer.Ordinal), relocated.Order(StringComparer.Ordinal));

        TestContext.Current.TestOutputHelper?.WriteLine($"Patched and verified the real Rust project in {elapsed.TotalSeconds:F1} s.");
    }

    /// <summary>
    /// Compares every hooked method of the output: methods with an applied hook against the shipped patched assembly after the engine's
    /// return relocation ran on the shipped method (<see cref="ReturnRelocation"/>), methods whose hooks all failed against the vanilla
    /// assembly. Returns the names of the shipped methods the relocation changed.
    /// </summary>
    private static (int Shipped, int Vanilla, List<string> Relocated, List<string> Different) Compare(ResolvedProject resolved, PatchReport report, InMemoryAssemblyStore output, string patched, string managed)
    {
        var outcome = report.Hooks.ToDictionary(h => h.Id, h => h.Outcome);
        var (shipped, vanilla) = (0, 0);
        var relocated = new List<string>();
        var different = new List<string>();
        foreach (var manifest in resolved.Manifests)
        {
            var name = manifest.AssemblyName;
            using var stream = output.OpenRead(name);
            using var mine = AssemblyDefinition.ReadAssembly(stream);
            using var legacy = AssemblyDefinition.ReadAssembly(Path.Combine(patched, name));
            using var original = AssemblyDefinition.ReadAssembly(Path.Combine(managed, name));
            var (mineIndex, legacyIndex, originalIndex) = (new AssemblyIndex(mine), new AssemblyIndex(legacy), new AssemblyIndex(original));
            foreach (var method in manifest.Hooks.GroupBy(h => (h.Hook.TypeName, h.Hook.Signature)))
            {
                var applied = method.Any(h => outcome[h.Hook.Id] == HookOutcome.Applied);
                var ours = mineIndex.FindMethodByNameAndParameters(method.Key.TypeName, method.Key.Signature);
                var theirs = (applied ? legacyIndex : originalIndex).FindMethodByNameAndParameters(method.Key.TypeName, method.Key.Signature);
                var label = $"{method.Key.TypeName}::{method.Key.Signature.Name}";
                if (ours.Count != 1 || theirs.Count != 1)
                {
                    different.Add($"{label}: found {ours.Count} / {theirs.Count}");
                    continue;
                }

                if (applied && ReturnRelocation.Apply(theirs[0]))
                {
                    relocated.Add(ReturnRelocation.Label(theirs[0]));
                }

                var expected = string.Join('\n', IlAssert.DumpFull(theirs[0]).Split('\n').Select(l => LegacyComparison.SelfReferenceScope(l, mine.Name.Name, mine.MainModule.Name)));
                if (applied && label == LegacyComparison.AccessibleMemberMethod)
                {
                    expected = LegacyComparison.AccessibleMember(expected);
                }

                if (expected != IlAssert.DumpFull(ours[0]))
                {
                    different.Add(label + (applied ? " differs from the shipped method" : " differs from the vanilla method"));
                }
                else if (applied)
                {
                    shipped++;
                }
                else
                {
                    vanilla++;
                }
            }
        }

        return (shipped, vanilla, relocated, different);
    }

    /// <summary>
    /// Wraps a factory and records every verification: the first verifier it makes checks the patched methods, later ones the baseline.
    /// </summary>
    private sealed class RecordingFactory(IMethodVerifierFactory inner) : IMethodVerifierFactory
    {
        public List<(bool Patched, string Assembly, int Methods, ImmutableArray<VerifierError> Errors)> Calls { get; } = [];

        public IMethodVerifier Create(IAssemblySource references) => new Recording(inner.Create(references), Calls, _created++ == 0);

        private int _created;

        private sealed class Recording(IMethodVerifier verifier, List<(bool, string, int, ImmutableArray<VerifierError>)> calls, bool patched) : IMethodVerifier
        {
            public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default)
            {
                var list = methods.ToList();
                var errors = verifier.Verify(assembly, list, ct);
                calls.Add((patched, assembly.Name.Name, list.Count, errors));

                return errors;
            }
        }
    }

    /// <summary>
    /// The base source with one file taken from another source.
    /// </summary>
    private sealed class OneFileOverlay(IAssemblySource baseSource, string path, IAssemblySource source) : IAssemblySource
    {
        private IAssemblySource For(string relativePath) => string.Equals(relativePath, path, StringComparison.OrdinalIgnoreCase) ? source : baseSource;

        public bool Exists(string relativePath) => For(relativePath).Exists(relativePath);

        public Stream OpenRead(string relativePath) => For(relativePath).OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => baseSource.EnumerateFiles(searchPattern);
    }
}
