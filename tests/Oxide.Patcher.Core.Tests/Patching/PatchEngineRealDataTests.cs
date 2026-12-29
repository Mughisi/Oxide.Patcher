using System.Diagnostics;
using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Golden;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The whole engine over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>), the vanilla folder (<c>OXIDE_TEST_RUST_MANAGED</c>) and the
/// Oxide.Core of the patched folder (<c>OXIDE_TEST_RUST_PATCHED</c>), fully in memory: the real folders are only read, every write goes to an
/// <see cref="InMemoryAssemblyStore"/>.
/// </summary>
public sealed class PatchEngineRealDataTests
{
    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    [Fact]
    public async Task The_real_Rust_project_patches_completely_in_memory_and_re_patching_gives_the_same_bytes()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);
        var hooks = resolved.Manifests.SelectMany(m => m.Hooks).ToDictionary(h => h.Hook.Id, h => h.Hook);
        var log = new CapturingLogger<PatchEngine>();
        var engine = new PatchEngine([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()], new ModifierApplier(), new FieldInjector(), log);

        // The vanilla folder with the Oxide.Core of the patched folder on top; nothing is ever written to either.
        var input = new OverlaySource(new DiskAssemblyStore(managed), ("Oxide.Core.dll", new DiskAssemblyStore(patched)));
        var output = new InMemoryAssemblyStore();
        var clock = Stopwatch.StartNew();
        // Verify is explicit: legacy-vs-new comparisons are about the patch itself, not verification (IlVerifierRealDataTests verifies).
        var report = await engine.PatchAsync(resolved, new PatchOptions(Verify: false), input, output, null, TestContext.Current.CancellationToken);
        var elapsed = clock.Elapsed;
        clock.Restart();
        var firstLog = log.Lines.Select(l => l.Message).ToList();

        // Every hook applies, including the 18 Simple hooks that fail when applied alone on the vanilla body (their index only exists after
        // the Modify hook before them): the engine applies them in merged order on one weaver.
        var byKind = report.Hooks
            .GroupBy(h => $"{hooks[h.Id].GetType().Name} {h.Outcome}")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        Assert.Equal(["InitOxideHook Applied 1", "ModifyHook Applied 95", "SimpleHook Applied 771"], byKind);
        Assert.Empty(report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => $"{h.Name}: {h.Outcome}: {h.Reason}"));
        Assert.Equal(1508, report.Modifiers.Count(m => m.Outcome == HookOutcome.Applied));
        Assert.Equal(1508, report.Modifiers.Length);
        Assert.Equal(4, report.Fields.Count(f => f.Outcome == HookOutcome.Applied));
        Assert.Equal(4, report.Fields.Length);
        Assert.Equal(0, report.Problems);

        // No warnings either: no hook is injected at a switch target, and the 20 at the edge of a try or handler run there.
        Assert.Empty(report.Diagnostics);

        var assemblies = resolved.Manifests.Select(m => m.AssemblyName).ToList();
        Assert.Equal(7, assemblies.Count);
        Assert.Equal([.. assemblies.Select(a => a[..^4] + "_Original.dll"), .. assemblies], report.WrittenFiles);
        Assert.False(File.Exists(Path.Combine(managed, "Assembly-CSharp_Original.dll")));

        // Re-patching: the output of the first run (patched X.dll and X_Original.dll) over the same folders, into a fresh output. The
        // assemblies the project changes without Oxide calls (Facepunch.Sqlite, Facepunch.UnityEngine) equal this run's output, so no OXP2202 either.
        var again = new InMemoryAssemblyStore();
        var second = await engine.PatchAsync(resolved, new PatchOptions(Verify: false), new OverlaySource(input, output), again, null, TestContext.Current.CancellationToken);
        Assert.Equal(0, second.Problems);
        Assert.Equal(report.Hooks.Select(h => h.Outcome), second.Hooks.Select(h => h.Outcome));
        Assert.Empty(second.StaleOriginals);
        Assert.Equal(report.Diagnostics.Select(d => d.Code), second.Diagnostics.Select(d => d.Code));
        Assert.All(assemblies, name => Assert.Equal(Read(output, name), Read(again, name)));
        Assert.Equal(assemblies, second.WrittenFiles);
        // The re-patch weaves the _Original copies again, so it moves the returns of the same methods as the first run.
        Assert.Equal(ReturnRelocation.Reported(firstLog), ReturnRelocation.Reported(log.Lines.Skip(firstLog.Count).Select(l => l.Message)));

        // Every method with a hook, against the same method in the legacy-shipped patched assemblies (own-assembly scope spelled as legacy did), with the return relocation run on the
        // shipped method too. All 695 are then identical; the pass changes exactly the 18 shipped methods that return from inside a try block, the 18 the engine reported.
        // The one other difference, rewritten on the shipped side, is the member two argument strings pick (LegacyComparison.AccessibleMemberMethod).
        var (identical, relocated, different) = CompareWithShipped(resolved, report, output, patched);
        Assert.Empty(different);
        Assert.Equal(695, identical);
        Assert.Equal(18, relocated.Count);
        Assert.Equal(ReturnRelocation.Reported(firstLog).Order(StringComparer.Ordinal), relocated.Order(StringComparer.Ordinal));

        TestContext.Current.TestOutputHelper?.WriteLine($"Patched the real Rust project in {elapsed.TotalSeconds:F1} s.");
    }

    /// <summary>
    /// Compares the body of every method with an applied hook against the same method in the shipped patched assembly, after the engine's
    /// return relocation ran on the shipped method (<see cref="ReturnRelocation"/>); returns the names of the shipped methods it changed.
    /// </summary>
    private static (int Identical, List<string> Relocated, List<string> Different) CompareWithShipped(ResolvedProject resolved, PatchReport report, InMemoryAssemblyStore output, string patched)
    {
        var applied = report.Hooks.Where(h => h.Outcome == HookOutcome.Applied).Select(h => h.Id).ToHashSet();
        var identical = 0;
        var relocated = new List<string>();
        var different = new List<string>();
        foreach (var manifest in resolved.Manifests)
        {
            var name = manifest.AssemblyName;
            using var mine = AssemblyDefinition.ReadAssembly(new MemoryStream(Read(output, name)));
            using var shipped = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(patched, name))));
            var mineIndex = new AssemblyIndex(mine);
            var shippedIndex = new AssemblyIndex(shipped);
            var assemblyName = mine.Name.Name;
            var methods = manifest.Hooks.Where(h => applied.Contains(h.Hook.Id)).Select(h => (h.Hook.TypeName, h.Hook.Signature)).Distinct();
            foreach (var (type, signature) in methods)
            {
                var ours = mineIndex.FindMethodByNameAndParameters(type, signature);
                var theirs = shippedIndex.FindMethodByNameAndParameters(type, signature);
                var label = $"{type}::{signature.Name}";
                if (ours.Count != 1 || theirs.Count != 1)
                {
                    different.Add($"{label}: found {ours.Count} / {theirs.Count}");
                    continue;
                }

                if (ReturnRelocation.Apply(theirs[0]))
                {
                    relocated.Add(ReturnRelocation.Label(theirs[0]));
                }

                var expected = string.Join('\n', IlAssert.DumpFull(theirs[0]).Split('\n').Select(l => LegacyComparison.SelfReferenceScope(l, assemblyName, mine.MainModule.Name)));
                if (label == LegacyComparison.AccessibleMemberMethod)
                {
                    var rewritten = LegacyComparison.AccessibleMember(expected);
                    Assert.NotEqual(expected, rewritten);
                    expected = rewritten;
                }

                var actual = IlAssert.DumpFull(ours[0]);
                if (expected == actual)
                {
                    identical++;
                }
                else
                {
                    different.Add(label + ": " + FirstDifference(expected, actual));
                }
            }
        }

        return (identical, relocated, different);
    }

    private static string FirstDifference(string expected, string actual)
    {
        var e = expected.Split('\n');
        var a = actual.Split('\n');
        for (var i = 0; i < Math.Max(e.Length, a.Length); i++)
        {
            var left = i < e.Length ? e[i] : "<end>";
            var right = i < a.Length ? a[i] : "<end>";
            if (left != right)
            {
                return string.Create(CultureInfo.InvariantCulture, $"line {i}: shipped [{left}] engine [{right}]");
            }
        }

        return "same lines";
    }

    internal static byte[] Read(InMemoryAssemblyStore source, string path)
    {
        using var stream = source.OpenRead(path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }

    /// <summary>
    /// A source whose files come from the first layer that has them: the overrides, then the base.
    /// </summary>
    internal sealed class OverlaySource : IAssemblySource
    {
        private readonly IAssemblySource _base;
        private readonly Func<string, IAssemblySource?> _over;

        public OverlaySource(IAssemblySource baseSource, (string Path, IAssemblySource Source) file)
        {
            _base = baseSource;
            _over = path => string.Equals(path, file.Path, StringComparison.OrdinalIgnoreCase) ? file.Source : null;
        }

        public OverlaySource(IAssemblySource baseSource, IAssemblySource top)
        {
            _base = baseSource;
            _over = path => top.Exists(path) ? top : null;
        }

        public bool Exists(string relativePath) => (_over(relativePath) ?? _base).Exists(relativePath);

        public Stream OpenRead(string relativePath) => (_over(relativePath) ?? _base).OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => _base.EnumerateFiles(searchPattern);
    }
}
