using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// The new engine against the frozen legacy tool (<c>OxidePatcher.exe</c>, run headless by <see cref="LegacyRunner"/>), on Windows only.
/// </summary>
/// <remarks>
/// The outputs must be equivalent, not byte-identical: <see cref="IlComparer"/> spells a self-referencing assembly scope as the module, <see cref="_intended"/> lists the other
/// allowed differences (how often each occurs is asserted), and any other difference fails a test. The new engine also moves returns out of try and catch blocks in every hooked
/// method (<see cref="ProtectedRegions.LeaveProtectedRegionsBeforeReturning"/>), the legacy tool only in assemblies that reference <c>System.Runtime</c>;
/// for Rust the legacy output is compared after the same pass (<see cref="ReturnRelocation"/>).
/// </remarks>
[Collection(GoldenSerial.Name)]
public sealed partial class GoldenTests(LegacyRustRun rust) : IClassFixture<LegacyRustRun>
{
    private readonly LegacyRustRun _rust = rust;

    private const string _byRef = "by-ref argument uses the element type";
    private const string _genericBox = "generic argument is boxed";
    private const string _dateTime = "DateTime from the corlib of the module";
    private const string _nestedNull = "nested type recorded Null made public";
    private const string _accessibleMember = "argument string picks the accessible member";

    /// <summary>
    /// The intended text rewrites. On the real Rust project only <see cref="_accessibleMember"/> occurs, in one method (its other difference is the
    /// return relocation, see the remarks).
    /// </summary>
    private static readonly ImmutableArray<KnownDifference> _intended =
    [
        // Legacy loaded and boxed a by-ref parameter with the by-ref type itself (`ldobj int32&`, `box int32&`), which is invalid IL; the new engine uses the element type.
        new(_byRef, "body", (legacy, current) => (ByRefLoads(legacy), current)),

        // An argument whose type is a generic parameter is boxed (`box T`); legacy passed it unboxed as object, invalid when T is a value type. The rewrite drops from the new body
        // only a `box <generic parameter>` line that directly follows a load where the legacy body goes on with the next line and the bodies agree up to there
        // (a dropped line shifts later branch targets, so it explains only bodies where that does not matter).
        new(_genericBox, "body", (legacy, current) => (legacy, GenericBoxesDropped(legacy, current))),

        // For CallDeprecatedHook legacy imported DateTime from the core library of the runtime the tool runs on (mscorlib), adding that reference; the new engine takes DateTime
        // from the CallDeprecatedHook parameter. Identical where the game's core library is mscorlib (Rust), different for the corpus (System.Runtime).
        new(_dateTime, "body", (legacy, current) => (DateTimeScope(legacy, current), current)),
        new(_dateTime, "references", (legacy, current) => (ReferenceDropped(legacy, current, "mscorlib"), current)),

        // A nested internal type whose modifier records its exposure as Null (as the legacy tool does) and targets Public: legacy's attribute arithmetic made it
        // NestedFamORAssem (wrong visibility), the new engine makes it NestedPublic.
        new(_nestedNull, "attributes", (legacy, current) => (legacy.Replace("NestedFamORAssem", "NestedPublic", StringComparison.Ordinal), current)),

        // A name of an argument string does not pick a member the hooked method may not access while another of that name may be used
        // (LegacyComparison.AccessibleMemberMethod, the only case in the real Rust project: two hooks, two loads, one method).
        new(_accessibleMember, "body", (legacy, current) => (LegacyComparison.AccessibleMember(legacy), current)),
    ];

    /// <summary>
    /// How often each intended difference occurs per corpus case (absent: never).
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, int>> _expectedPerCase = new(StringComparer.Ordinal)
    {
        // OnScore passes `ref int b` (by-ref), OnBoxPut passes `T item` (generic), OnTick is deprecated (DateTime in the body and the reference list).
        ["simple"] = new(StringComparer.Ordinal) { [_byRef] = 1, [_genericBox] = 1, [_dateTime] = 2 },
        // Hidden/Deep: nested internal, recorded Null.
        ["modifiers-and-fields"] = new(StringComparer.Ordinal) { [_nestedNull] = 1 },
    };

    public static TheoryData<string> CorpusCases() => [.. GoldenCorpus.Cases().Select(c => c.Name)];

    [WindowsOnlyTheory]
    [MemberData(nameof(CorpusCases))]
    public async Task Corpus_projects_patch_to_the_same_IL_with_legacy_and_new_engine(string name)
    {
        var comparison = await PatchCorpusWithBoth(GoldenCorpus.Cases().Single(c => c.Name == name));
        Assert.True(comparison.Diffs.IsEmpty, string.Join("\n", comparison.Diffs));
        Assert.Equal(Expected(name), comparison.Explained.OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    [WindowsOnlyFact]
    public async Task Several_hooks_on_one_method_match_the_legacy_result()
    {
        var golden = GoldenCorpus.SeveralHooksOnOneMethod();
        var comparison = await PatchCorpusWithBoth(golden);
        Assert.True(comparison.Diffs.IsEmpty, string.Join("\n", comparison.Diffs));
        Assert.Empty(comparison.Explained);
    }

    private static IEnumerable<KeyValuePair<string, int>> Expected(string name) =>
        _expectedPerCase.TryGetValue(name, out var counts) ? counts.OrderBy(e => e.Key, StringComparer.Ordinal) : [];

    private static string ByRefLoads(string body) =>
        ByRefLoad().Replace(body, "$1 $2 @");

    /// <summary>
    /// The new body without each <c>box</c> of a generic parameter that the legacy body lacks at that exact place: the lines before agree,
    /// the line before is a load and the legacy body's next line is the one after the box. At the first other disagreement it stops.
    /// </summary>
    private static string GenericBoxesDropped(string legacy, string current)
    {
        var theirs = legacy.Split('\n');
        var ours = current.Split('\n');
        var kept = new List<string>(ours.Length);
        var j = 0;
        var agreeing = true;
        for (var i = 0; i < ours.Length; i++)
        {
            if (agreeing && j < theirs.Length && ours[i] == theirs[j])
            {
                kept.Add(ours[i]);
                j++;
                continue;
            }

            if (agreeing && GenericBox().IsMatch(ours[i]) && i > 0 && ours[i - 1].StartsWith("ld", StringComparison.Ordinal) && i + 1 < ours.Length &&
                j < theirs.Length && theirs[j] == ours[i + 1])
            {
                continue;
            }

            agreeing = false;
            kept.Add(ours[i]);
        }

        return string.Join('\n', kept);
    }

    /// <summary>
    /// The legacy body with the declaring scope of the DateTime constructor and of DateTime locals spelled as the new body spells it.
    /// </summary>
    private static string DateTimeScope(string legacy, string current)
    {
        var scope = DateTimeConstructor().Match(current);
        if (!scope.Success)
        {
            return legacy;
        }

        var corlib = scope.Groups[1].Value;
        legacy = LegacyDateTimeConstructor().Replace(legacy, "${1}" + corlib + "|");

        return LegacyDateTimeLocal().Replace(legacy, "${1}" + corlib);
    }

    [GeneratedRegex(@"^(ldobj|box) (\S+)& @", RegexOptions.Multiline)]
    private static partial Regex ByRefLoad();

    [GeneratedRegex(@"^box \S+ @!$")]
    private static partial Regex GenericBox();

    [GeneratedRegex(@"^call System\.Void System\.DateTime::\.ctor\(System\.Int32,System\.Int32,System\.Int32\) @([^|\n]+)\|", RegexOptions.Multiline)]
    private static partial Regex DateTimeConstructor();

    [GeneratedRegex(@"^(call System\.Void System\.DateTime::\.ctor\(System\.Int32,System\.Int32,System\.Int32\) @)mscorlib\|", RegexOptions.Multiline)]
    private static partial Regex LegacyDateTimeConstructor();

    [GeneratedRegex(@"^(local \d+ System\.DateTime @)mscorlib$", RegexOptions.Multiline)]
    private static partial Regex LegacyDateTimeLocal();

    /// <summary>
    /// The legacy reference list without the named reference, when the new list has none of that name.
    /// </summary>
    private static string ReferenceDropped(string legacy, string current, string name)
    {
        var entries = legacy.Split("; ");

        return current.Split("; ").Any(e => e.StartsWith(name + ",", StringComparison.Ordinal))
            ? legacy
            : string.Join("; ", entries.Where(e => !e.StartsWith(name + ",", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Writes the corpus folder and the case's project, patches a copy of the folder with the legacy tool and the folder itself (read only,
    /// output to memory) with the new engine, checks every hook, modifier and field applied in both, and compares <c>Game.dll</c>.
    /// </summary>
    private static async Task<AssemblyComparison> PatchCorpusWithBoth(GoldenCase golden)
    {
        LegacyRunner.Build();
        using var scratch = new TempDirectory();
        var folder = scratch.Combine("corpus");
        var oxideCore = GoldenCorpus.WriteFolder(folder);
        var opj = scratch.Combine("golden.opj");
        File.WriteAllBytes(opj, GoldenCorpus.WriteOpj(golden));
        var legacyFolder = scratch.Combine("legacy");
        LegacyRunner.CopyDirectory(folder, legacyFolder);

        var run = LegacyRunner.Execute(opj, legacyFolder, oxideCore);
        Assert.True(run.ExitCode == 0, $"legacy tool failed on {golden.Name}:\n{run.Output}");

        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        Assert.Empty(diagnostics);
        var resolved = new LayerMerger().Merge(project);
        var output = new InMemoryAssemblyStore();
        // Verify is explicit: legacy-vs-new comparisons are about the patch itself, not verification.
        var report = await PatchEngineFixture.Engine().PatchAsync(resolved, new PatchOptions(Verify: false), new DiskAssemblyStore(folder), output, null, TestContext.Current.CancellationToken);
        Assert.True(report.Problems == 0, string.Join("\n", report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => $"{h.Name}: {h.Outcome} {h.Reason}").Concat(report.Diagnostics.Select(d => d.ToString()))));
        Assert.Equal(golden.Hooks.Count, report.Hooks.Count(h => h.Outcome == HookOutcome.Applied));
        Assert.Equal(golden.Modifiers.Count, report.Modifiers.Count(m => m.Outcome == HookOutcome.Applied));
        Assert.Equal(golden.Fields.Count, report.Fields.Count(f => f.Outcome == HookOutcome.Applied));

        using var legacy = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(legacyFolder, GoldenCorpus.AssemblyFile))));
        using var mine = AssemblyDefinition.ReadAssembly(new MemoryStream(Read(output, GoldenCorpus.AssemblyFile)));
        Assert.DoesNotContain(mine.MainModule.AssemblyReferences, r => r.Name == mine.Name.Name);
        var comparison = IlComparer.CompareAssemblies(legacy, mine, _intended);
        TestContext.Current.TestOutputHelper?.WriteLine(IlComparer.Summary(golden.Name, comparison));

        return comparison;
    }

    [WindowsOnlyFact]
    public async Task Real_Rust_patch_matches_the_legacy_tool_for_all_changed_methods()
    {
        var run = await _rust.GetAsync();
        var output = TestContext.Current.TestOutputHelper;
        var summary = new StringBuilder();
        var differences = new List<string>();
        var relocated = new List<(string Assembly, string Label)>();
        // The project patches these seven assemblies; each is compared below.
        Assert.Equal(_rustAssemblies, run.Assemblies.Order(StringComparer.Ordinal));
        var compared = new List<string>();
        foreach (var name in run.Assemblies)
        {
            var manifest = run.Project.Manifests.Single(m => m.AssemblyName == name);
            var legacyBytes = File.ReadAllBytes(Path.Combine(run.LegacyFolder, name));
            var shippedBytes = File.ReadAllBytes(Path.Combine(run.Patched, name));
            using var legacy = AssemblyDefinition.ReadAssembly(new MemoryStream(legacyBytes));
            using var mine = AssemblyDefinition.ReadAssembly(new MemoryStream(Read(run.Output, name)));
            using var shipped = AssemblyDefinition.ReadAssembly(new MemoryStream(shippedBytes));

            // The new engine against the legacy tool run on the same inputs: every member of the assembly, not only the hooked methods. The
            // only differences are the method bodies the return relocation changes (checked below), so no text rewrite is used.
            var comparison = IlComparer.CompareAssemblies(legacy, mine, _intended);
            summary.AppendLine(IlComparer.Summary(name, comparison));
            // The protected field read by two hooks of one method of Assembly-CSharp is the only rewrite that applies.
            var intended = name == "Assembly-CSharp.dll" ? new[] { KeyValuePair.Create(_accessibleMember, 1) } : [];
            Assert.Equal(intended, comparison.Explained);
            Assert.DoesNotContain(mine.MainModule.AssemblyReferences, r => r.Name == mine.Name.Name);
            Assert.Equal(0, comparison.NewSelfScopes);
            summary.AppendLine("  references: legacy " + References(legacy) + " | new " + References(mine));

            // New output = legacy output + the same relocation pass: the engine's pass run on every hooked method of a fresh copy of the legacy
            // output changes exactly the method bodies that differ (no other member, no other aspect), and after it nothing differs at all.
            var (legacyRelocated, legacyMoved) = Relocate(legacyBytes, manifest);
            using (legacyRelocated)
            {
                Assert.Equal(legacyMoved.Select(m => "M:" + m.FullName + " body"), comparison.Diffs.Select(d => d.Member + " " + d.Aspect).Order(StringComparer.Ordinal));
                AssertReturnsLeftTheProtectedRanges(legacy, mine, legacyMoved.Select(m => m.FullName), summary);
                var relocatedComparison = IlComparer.CompareAssemblies(legacyRelocated, mine, _intended);
                summary.AppendLine("  legacy + relocation vs new: " + IlComparer.Summary(name, relocatedComparison));
                differences.AddRange(relocatedComparison.Diffs.Select(d => name + " (legacy + relocation) " + d));
                Assert.Equal(intended, relocatedComparison.Explained);
                AssertEveryMemberCompared(name + " legacy + relocation vs new", relocatedComparison, legacyRelocated, mine);
            }

            // The legacy tool run here against the binary the legacy tool shipped: the shipped file was built from these inputs, and the new
            // output equals it too, with the same relocation pass run on the shipped methods (it changes the same methods).
            var legacyVsShipped = IlComparer.CompareAssemblies(shipped, legacy);
            summary.AppendLine("  fresh legacy vs shipped: " + IlComparer.Summary(name, legacyVsShipped));
            differences.AddRange(legacyVsShipped.Diffs.Select(d => name + " (fresh legacy vs shipped) " + d));
            var newVsShipped = IlComparer.CompareAssemblies(shipped, mine, _intended);
            Assert.Equal(intended, newVsShipped.Explained);
            Assert.Equal(legacyMoved.Select(m => "M:" + m.FullName + " body"), newVsShipped.Diffs.Select(d => d.Member + " " + d.Aspect).Order(StringComparer.Ordinal));
            var (shippedRelocated, shippedMoved) = Relocate(shippedBytes, manifest);
            using (shippedRelocated)
            {
                Assert.Equal(legacyMoved, shippedMoved);
                var relocatedVsShipped = IlComparer.CompareAssemblies(shippedRelocated, mine, _intended);
                Assert.Equal(intended, relocatedVsShipped.Explained);
                summary.AppendLine("  new vs shipped + relocation: " + IlComparer.Summary(name, relocatedVsShipped));
                differences.AddRange(relocatedVsShipped.Diffs.Select(d => name + " (new vs shipped + relocation) " + d));
                AssertEveryMemberCompared(name + " new vs shipped + relocation", relocatedVsShipped, shippedRelocated, mine);
            }

            relocated.AddRange(legacyMoved.Select(m => (name, m.Label)));

            // Nothing compared was left out: each comparison looked at as many members of each kind as Cecil lists in each of its assemblies.
            AssertEveryMemberCompared(name + " legacy vs new", comparison, legacy, mine);
            AssertEveryMemberCompared(name + " fresh legacy vs shipped", legacyVsShipped, shipped, legacy);
            AssertEveryMemberCompared(name + " new vs shipped", newVsShipped, shipped, mine);
            if (name == "Assembly-CSharp.dll")
            {
                // Pinned for this Rust build (GamePhysics declares CheckSphere, CheckOBB and CheckBounds twice each with the same full name).
                Assert.Equal(7912, comparison.Members['T']);
                Assert.Equal(47655, comparison.Members['M']);
                Assert.Equal(50967, comparison.Members['F']);
                Assert.Equal(51, comparison.LegacySelfScopes);
            }

            compared.Add(name);

            // What the project changes: vanilla against shipped (informational; shows the comparison sees every change).
            using var vanilla = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(run.Managed, name))));
            var changes = IlComparer.CompareAssemblies(vanilla, shipped);
            var changedBodies = changes.Diffs.Where(d => d.Aspect == "body").Select(d => d.Member).ToHashSet(StringComparer.Ordinal);
            var stillDifferent = newVsShipped.Diffs.Count(d => changedBodies.Contains(d.Member));
            summary.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  vanilla vs shipped: {changes.Diffs.Length} changed aspects ({string.Join(", ", changes.Diffs.GroupBy(d => d.Aspect).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}"))}); of the {changedBodies.Count} changed method bodies {changedBodies.Count - stillDifferent} are identical in the new output, the other {stillDifferent} once the relocation pass ran on the shipped ones"));
            if (name == "Assembly-CSharp.dll")
            {
                // Pinned for this Rust build: the project changes 681 method bodies; the new output equals the shipped one in all but the 18
                // the relocation changes.
                Assert.Equal(681, changedBodies.Count);
                Assert.Equal(18, stillDifferent);
            }

            // The _Original copies: both are the vanilla bytes.
            var original = name[..^4] + "_Original.dll";
            var vanillaBytes = File.ReadAllBytes(Path.Combine(run.Managed, name));
            Assert.Equal(vanillaBytes, File.ReadAllBytes(Path.Combine(run.LegacyFolder, original)));
            Assert.Equal(vanillaBytes, Read(run.Output, original));
        }

        // The relocation changed 18 legacy method bodies, all in Assembly-CSharp.dll: the hooked methods that return from inside a try block
        // in the legacy output; they are exactly the methods the engine reported moving returns in.
        Assert.Equal(18, relocated.Count);
        Assert.All(relocated, m => Assert.Equal("Assembly-CSharp.dll", m.Assembly));
        Assert.Equal(run.Relocated.Order(StringComparer.Ordinal), relocated.Select(m => m.Label).Order(StringComparer.Ordinal));
        output?.WriteLine("relocated: " + string.Join(", ", relocated.Select(m => m.Label)));

        // ConVar.Debugging::invis (OnPlayerUnvanished removes and re-inserts 6 instructions): its two jumps into the replaced range land on
        // the re-inserted instruction (86) as in the shipped binary, not on the first inserted one.
        using (var mine = AssemblyDefinition.ReadAssembly(new MemoryStream(Read(run.Output, "Assembly-CSharp.dll"))))
        using (var shipped = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(run.Patched, "Assembly-CSharp.dll")))))
        {
            var ours = IlAssert.Dump(mine.MainModule.GetType("ConVar.Debugging").Methods.Single(m => m.Name == "invis")).Split('\n');
            var theirs = IlAssert.Dump(shipped.MainModule.GetType("ConVar.Debugging").Methods.Single(m => m.Name == "invis")).Split('\n');
            Assert.Equal(theirs, ours);
            Assert.Equal(2, ours.Count(l => l.EndsWith(" 86", StringComparison.Ordinal) && l.StartsWith('b')));
        }

        Assert.Equal(_rustAssemblies, compared.Order(StringComparer.Ordinal));
        output?.WriteLine(summary.ToString());
        output?.WriteLine(string.Join("\n", differences.Take(400)));
        Assert.True(differences.Count == 0, $"{differences.Count} differences:\n{summary}\n{string.Join("\n", differences.Take(60))}");
    }

    /// <summary>
    /// Re-patching: the new engine run over the folder the legacy tool patched (patched <c>X.dll</c> beside <c>X_Original.dll</c>) gives the same assemblies
    /// as over the vanilla folder, with verification off and on.
    /// </summary>
    [WindowsOnlyFact]
    public async Task Real_Rust_re_patch_of_the_legacy_patched_folder_gives_the_first_patch_with_and_without_verification()
    {
        var run = await _rust.GetAsync();
        var ct = TestContext.Current.CancellationToken;
        var resolved = run.Project;
        var engine = PatchEngineFixture.Engine();

        var again = new InMemoryAssemblyStore();
        // Verify is explicit: this first call compares the patch itself with the legacy output, not verification (the verified runs follow).
        var report = await engine.PatchAsync(resolved, new PatchOptions(Verify: false), new DiskAssemblyStore(run.LegacyFolder), again, null, ct);
        Assert.Equal(0, report.Problems);
        Assert.Equal(run.Assemblies, report.WrittenFiles);
        Assert.All(run.Assemblies, name => Assert.Equal(Read(run.Output, name), Read(again, name)));

        var vanilla = new OverlaySource(new DiskAssemblyStore(run.Managed), "Oxide.Core.dll", new DiskAssemblyStore(run.Patched));
        var first = new InMemoryAssemblyStore();
        var firstReport = await engine.PatchAsync(resolved, new PatchOptions(Verify: true), vanilla, first, null, ct);
        var second = new InMemoryAssemblyStore();
        var secondReport = await engine.PatchAsync(resolved, new PatchOptions(Verify: true), new DiskAssemblyStore(run.LegacyFolder), second, null, ct);
        Assert.Equal(firstReport.Hooks, secondReport.Hooks);
        // The re-patch adds only the neutral OXP2202 for the two assemblies the project changes without any Oxide call (they cannot be told
        // from a vanilla file): the folder holds the legacy tool's output, whose bytes are not this engine's. A re-patch of the engine's own output has none.
        Assert.Equal(Codes(firstReport), Codes(secondReport with { Diagnostics = [.. secondReport.Diagnostics.Where(d => d.Code != DiagnosticCodes.OriginalMayBeStale)] }));
        Assert.Equal(["Facepunch.Sqlite.dll", "Facepunch.UnityEngine.dll"], secondReport.Diagnostics.Where(d => d.Code == DiagnosticCodes.OriginalMayBeStale).Select(d => d.Assembly).Order(StringComparer.Ordinal));
        // One problem per hook of the 4 methods verification rolls back (7 hooks; see IlVerifierRealDataTests).
        Assert.Equal(7, firstReport.Problems);
        Assert.All(run.Assemblies, name => Assert.Equal(Read(first, name), Read(second, name)));
        TestContext.Current.TestOutputHelper?.WriteLine($"verified first patch: {string.Join(", ", Codes(firstReport))}; re-patch: {string.Join(", ", Codes(secondReport))}");

        static IEnumerable<string> Codes(PatchReport report) =>
            report.Diagnostics.GroupBy(d => d.Code).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}");
    }

    /// <summary>
    /// The assemblies the real Rust project patches.
    /// </summary>
    private static readonly string[] _rustAssemblies =
    [
        "Assembly-CSharp.dll", "Facepunch.Console.dll", "Facepunch.Network.dll", "Facepunch.Rcon.dll", "Facepunch.Sqlite.dll", "Facepunch.UnityEngine.dll",
        "Rust.Clans.Local.dll",
    ];

    /// <summary>
    /// Asserts a comparison compared, per member kind, exactly as many members as Cecil lists in each of the two assemblies (nested types
    /// included): no member was dropped or overwritten under a shared key.
    /// </summary>
    private static void AssertEveryMemberCompared(string what, AssemblyComparison comparison, params AssemblyDefinition[] assemblies)
    {
        foreach (var assembly in assemblies)
        {
            var types = assembly.MainModule.GetTypes().ToList();
            var expected = new SortedDictionary<char, int>
            {
                ['A'] = 1,
                ['T'] = types.Count,
                ['M'] = types.Sum(t => t.Methods.Count),
                ['F'] = types.Sum(t => t.Fields.Count),
                ['P'] = types.Sum(t => t.Properties.Count),
                ['E'] = types.Sum(t => t.Events.Count),
            };
            var actual = expected.Keys.ToDictionary(k => k, comparison.Members.GetValueOrDefault);
            Assert.True(expected.SequenceEqual(actual), $"{what} ({assembly.Name.Name}): Cecil lists {string.Join(", ", expected)}, compared {string.Join(", ", actual)}");
        }
    }

    /// <summary>
    /// A copy of a legacy-written assembly, read from <paramref name="bytes"/>, with the engine's return relocation run in memory on every hooked method, and the full name
    /// and log name of each method it changed, ordered by full name.
    /// </summary>
    private static (AssemblyDefinition Assembly, List<(string FullName, string Label)> Moved) Relocate(byte[] bytes, ResolvedManifest manifest)
    {
        var copy = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
        var moved = ReturnRelocation.ApplyToHookedMethods(copy, manifest).Select(m => (m.FullName, ReturnRelocation.Label(m))).OrderBy(m => m.FullName, StringComparer.Ordinal).ToList();

        return (copy, moved);
    }

    /// <summary>
    /// Checks the relocation without using the engine's pass or <see cref="ReturnRelocation"/>: each relocated method has k (at least 1) <c>ret</c>s inside a try,
    /// catch handler or filter range in the legacy body and none in the new one, and the new body is 1 instruction longer for a void method, k + 2 otherwise.
    /// </summary>
    private static void AssertReturnsLeftTheProtectedRanges(AssemblyDefinition legacy, AssemblyDefinition mine, IEnumerable<string> fullNames, StringBuilder summary)
    {
        foreach (var fullName in fullNames)
        {
            var before = legacy.MainModule.GetTypes().SelectMany(t => t.Methods).Single(m => m.FullName == fullName);
            var after = mine.MainModule.GetTypes().SelectMany(t => t.Methods).Single(m => m.FullName == fullName);
            var k = ReturnsInProtectedRanges(before);
            var isVoid = before.ReturnType.MetadataType == MetadataType.Void;
            var extra = isVoid ? 1 : k + 2;
            summary.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"  relocated {fullName}: {(isVoid ? "void" : "value")}, {k} ret in a try/catch range, {before.Body.Instructions.Count} -> {after.Body.Instructions.Count} instructions (expected +{extra})"));
            Assert.True(k >= 1, $"{fullName}: the legacy body has no ret inside a try or catch range");
            Assert.Equal(0, ReturnsInProtectedRanges(after));
            Assert.Equal(before.Body.Instructions.Count + extra, after.Body.Instructions.Count);
        }
    }

    private static int ReturnsInProtectedRanges(MethodDefinition method)
    {
        var instructions = method.Body.Instructions;
        int Position(Mono.Cecil.Cil.Instruction? instruction) => instruction is null ? instructions.Count : instructions.IndexOf(instruction);
        var ranges = new List<(int Start, int End)>();
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            ranges.Add((Position(handler.TryStart), Position(handler.TryEnd)));
            if (handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Catch)
            {
                ranges.Add((Position(handler.HandlerStart), Position(handler.HandlerEnd)));
            }
            else if (handler.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Filter)
            {
                // A filter block runs from FilterStart up to (not including) HandlerStart; the filter's handler body is a catch-like range.
                ranges.Add((Position(handler.FilterStart), Position(handler.HandlerStart)));
                ranges.Add((Position(handler.HandlerStart), Position(handler.HandlerEnd)));
            }
        }

        return Enumerable.Range(0, instructions.Count)
            .Count(i => instructions[i].OpCode == Mono.Cecil.Cil.OpCodes.Ret && ranges.Any(r => i >= r.Start && i < r.End));
    }

    private static string References(AssemblyDefinition assembly) =>
        string.Join(", ", assembly.MainModule.AssemblyReferences.Select(r => r.Name).Order(StringComparer.Ordinal));
    private static byte[] Read(InMemoryAssemblyStore source, string path)
    {
        using var stream = source.OpenRead(path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }
}

/// <summary>
/// The golden tests run alone, after the parallel tests: they start the legacy tool and patch the real project several times, which would
/// otherwise slow the timing-budget tests running beside them.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GoldenSerial
{
    /// <summary>
    /// The collection name.
    /// </summary>
    public const string Name = "Golden comparison";
}
