using System.Diagnostics;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Stamping and re-anchoring over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>), the vanilla install (<c>OXIDE_TEST_RUST_MANAGED</c>) and the Oxide.Core
/// of the patched folder (<c>OXIDE_TEST_RUST_PATCHED</c>, needed to replay Simple hooks), all read only. Skipped when a variable is unset.
/// </summary>
public sealed class ReanchorRealDataTests
{
    /// <summary>
    /// The real hooks whose 3/3 window is not distinct in their method, with the width the stamper widened them to (pinned from the run).
    /// </summary>
    private const string _widenedHooks = "OnAnimalDungProduce [RidableHorse] 5, OnClanDisbanded 4, OnClientDisconnect 4, OnCrateSpawned [BradleyAPC] 9, OnCrateSpawned [PatrolHelicopter] 9";

    /// <summary>
    /// How many methods hold the 81 hooks whose legacy index is past the vanilla body (pinned from the run).
    /// </summary>
    private const int _replayedMethods = 79;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static int Width(string fingerprint) => int.Parse(fingerprint.Split(';')[1], System.Globalization.CultureInfo.InvariantCulture);

    private static (IAssemblySource Input, ResolvedProject Project) Load()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        var patched = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(patched), "OXIDE_TEST_RUST_PATCHED is not set");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));

        return (new OxideCoreOverlay(new DiskAssemblyStore(managed), new DiskAssemblyStore(patched)), new LayerMerger().Merge(project!));
    }

    private static ResolvedProject MapHooks(ResolvedProject project, Func<HookDefinition, HookDefinition> map) =>
        project with { Manifests = [.. project.Manifests.Select(m => m with { Hooks = [.. m.Hooks.Select(h => h with { Hook = map(h.Hook) })] })] };

    private static Dictionary<HookId, string> CurrentHashes(ResolvedProject project, IAssemblySource input)
    {
        var loader = new AssemblyLoader(input, new DiagnosticList());
        var hashes = new Dictionary<HookId, string>();
        foreach (var manifest in project.Manifests.Where(m => m.Hooks.Length > 0))
        {
            var index = new AssemblyIndex(loader.LoadOriginal(manifest.AssemblyName, null)!);
            foreach (var hook in manifest.Hooks.Select(h => h.Hook))
            {
                hashes[hook.Id] = MethodHasher.Hash(index.FindMethod(hook.TypeName, hook.Signature)!);
            }
        }

        return hashes;
    }

    // The 12 hooks, on 7 methods, whose stored MsilHash is stale: their bodies are the ones the shipped patched output was built from.
    private static readonly string[] _staleHashHooks =
    [
        "IOnBasePlayerHurt",
        "OnBoatPathGenerate",
        "OnItemRecycle",
        "OnItemRecycle [2]",
        "OnItemRecycleAmount",
        "OnLivestockAnimalFamiliarityAdd",
        "OnLivestockAnimalFamiliarityAdded",
        "OnLivestockAnimalFamiliarityAdded [new]",
        "OnLivestockAnimalFamiliarityAdded [probation]",
        "OnRunPlayerMetabolism",
        "OnTreeMarkerHit",
        "OnTurretTarget",
    ];

    [Fact]
    public void Real_Rust_stamp_gives_855_fingerprints_counted_as_the_engine_counts_and_skips_exactly_the_12_stale_hash_hooks()
    {
        var (input, project) = Load();
        var diagnostics = new DiagnosticList();

        var stamped = FingerprintStamper.Stamp(project, input, diagnostics, TestContext.Current.CancellationToken);

        var hooks = project.Manifests.SelectMany(m => m.Hooks).Select(h => h.Hook).ToDictionary(h => h.Id);
        Assert.Equal(867, hooks.Count);
        Assert.Equal(855, stamped.Length);
        Assert.All(diagnostics.Items, d => Assert.Equal(DiagnosticCodes.FingerprintNotStamped, d.Code));
        Assert.Equal(_staleHashHooks, diagnostics.Items.Select(d => hooks[d.Hook!.Value].Name).Order(StringComparer.Ordinal));
        Assert.All(diagnostics.Items, d => Assert.Contains("stored hash", d.Message, StringComparison.Ordinal));
        Assert.All(stamped, s => Assert.True(ContextFingerprint.IsReadable(s.Fingerprint)));

        // 81 legacy indexes lie beyond the end of the vanilla body (they count the instructions earlier hooks added): only the replay can stamp them.
        var loader = new AssemblyLoader(input, new DiagnosticList());
        var beyond = 0;
        foreach (var manifest in project.Manifests.Where(m => m.Hooks.Length > 0))
        {
            var index = new AssemblyIndex(loader.LoadOriginal(manifest.AssemblyName, null)!);
            beyond += manifest.Hooks.Select(h => h.Hook).Count(h => HookAnchors.TryGet(h, out var at, out _, out _) && at >= index.FindMethod(h.TypeName, h.Signature)!.Body.Instructions.Count);
        }

        Assert.Equal(81, beyond);
    }

    [Fact]
    public async Task Real_Rust_every_hook_reanchors_to_its_stored_index_against_the_same_vanilla_build()
    {
        var (input, project) = Load();

        // The 12 stale stored hashes refreshed (what a person confirming them would store), so every hook is stamped; then every hook is flagged, so the
        // review re-anchors each one instead of taking the unchanged hash as the answer.
        var hashes = CurrentHashes(project, input);
        var refreshed = MapHooks(project, h => h with { MsilHash = hashes[h.Id] });
        var stamped = FingerprintStamper.Stamp(refreshed, input, new DiagnosticList(), TestContext.Current.CancellationToken).ToDictionary(s => s.Id, s => s.Fingerprint);
        Assert.Equal(867, stamped.Count);
        var flagged = MapHooks(refreshed, h => h with { ContextFingerprint = stamped[h.Id], Flagged = true, FlagReason = "test" });
        var watch = Stopwatch.StartNew();

        var report = await new GameUpdateReview().ReviewAsync(flagged, input, new ReviewOptions(), null, Token);

        watch.Stop();
        var counts = report.Hooks.GroupBy(h => h.Status).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}");
        var summary = $"{string.Join(", ", counts)} in {watch.Elapsed}; diagnostics: {string.Join(" | ", report.Diagnostics.Select(d => d.Code))}";
        Assert.Equal(867, report.Hooks.Length);
        Assert.All(report.Hooks, h => Assert.Equal(h.StoredIndex, h.Proposals.FirstOrDefault()?.InjectionIndex));
        Assert.All(report.Hooks, h => Assert.Equal(1.0, h.Proposals[0].Match));
        // All 867 are confirmed: the stamper widened the windows that were not distinct in their method (the two OnCrateSpawned hooks have an identical 3/3
        // window at two positions), none up to the cap.
        Assert.Equal(867, report.Hooks.Count(h => h.Status == ReviewStatus.Confirmed));
        Assert.All(report.Hooks, h => Assert.True(h.Proposals.Length == 1 || AnchorScoring.HasMargin(h.Proposals[0].Match, h.Proposals[1].Match), h.Name));
        Assert.All(report.Hooks, h => Assert.Equal(h.CurrentHash, hashes[h.Id]));
        var byName = flagged.Manifests.SelectMany(m => m.Hooks).Select(h => h.Hook).ToDictionary(h => h.Id);
        var widths = stamped.ToDictionary(s => byName[s.Key].Name + "#" + s.Key, s => Width(s.Value));
        var widened = widths.Where(w => w.Value > ContextFingerprint.WindowBefore).OrderBy(w => w.Key, StringComparer.Ordinal).ToList();
        var widenedText = string.Join(", ", widened.Select(w => $"{w.Key.Split('#')[0]} {w.Value}"));
        Assert.Equal(_widenedHooks, widenedText);
        Assert.All(widths.Values, w => Assert.True(w < ContextFingerprint.MaxWindow, widenedText));
        Assert.All(report.Hooks.Where(h => _staleHashHooks.Contains(h.Name)), h => Assert.Equal(ReviewStatus.Confirmed, h.Status)); // the 12 stale-hash hooks too
        Assert.Empty(report.Diagnostics);
        Assert.Empty(report.StaleOriginals);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), summary);
    }

    [Fact]
    public async Task Real_Rust_review_of_the_project_as_shipped_finds_855_unchanged_and_the_12_stale_hash_hooks_without_a_fingerprint()
    {
        var (input, project) = Load();
        var stamped = FingerprintStamper.Stamp(project, input, new DiagnosticList(), TestContext.Current.CancellationToken).ToDictionary(s => s.Id, s => s.Fingerprint);
        var withFingerprints = MapHooks(project, h => stamped.TryGetValue(h.Id, out var fingerprint) ? h with { ContextFingerprint = fingerprint } : h);

        var report = await new GameUpdateReview().ReviewAsync(withFingerprints, input, new ReviewOptions(), null, Token);

        // The 12 cannot be stamped, so they are reported, never guessed: the 7 first hooks of their methods have no fingerprint, the 5 clones built on them wait for their base.
        Assert.Equal(855, report.Hooks.Count(h => h.Status == ReviewStatus.Unchanged));
        Assert.Equal(
            ["IOnBasePlayerHurt", "OnBoatPathGenerate", "OnItemRecycle", "OnLivestockAnimalFamiliarityAdd", "OnRunPlayerMetabolism", "OnTreeMarkerHit", "OnTurretTarget"],
            report.Hooks.Where(h => h.Status == ReviewStatus.NoFingerprint).Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["OnItemRecycle [2]", "OnItemRecycleAmount", "OnLivestockAnimalFamiliarityAdded", "OnLivestockAnimalFamiliarityAdded [new]", "OnLivestockAnimalFamiliarityAdded [probation]"],
            report.Hooks.Where(h => h.Status == ReviewStatus.BaseUnresolved).Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.Equal(_staleHashHooks, report.Hooks.Where(h => h.Status != ReviewStatus.Unchanged).Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public void Real_Rust_replay_of_the_methods_with_a_legacy_index_past_the_vanilla_body_matches_the_shipped_patched_output()
    {
        var (input, project) = Load();
        var patchedFolder = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED")!;
        var loader = new AssemblyLoader(input, new DiagnosticList());
        var services = ReplayServices.Create(HookApplierRegistry.Create(ReplayServices.DefaultAppliers()), project, input, loader, new DiagnosticList());
        var beyond = 0;
        var methods = 0;
        var differing = new List<string>();
        foreach (var manifest in project.Manifests.Where(m => m.Hooks.Length > 0))
        {
            var vanilla = loader.LoadOriginal(manifest.AssemblyName, null)!;
            using var patched = Mono.Cecil.AssemblyDefinition.ReadAssembly(Path.Combine(patchedFolder, manifest.AssemblyName), new Mono.Cecil.ReaderParameters { ReadWrite = false });
            var patchedIndex = new AssemblyIndex(patched);
            foreach (var group in MethodGroup.Of(manifest.Hooks, new AssemblyIndex(vanilla), []))
            {
                var vanillaCount = group.Method.Body.Instructions.Count;
                var past = group.Positions.Select(p => manifest.Hooks[p].Hook).Count(h => HookAnchors.TryGet(h, out var at, out _, out _) && at >= vanillaCount);
                if (past == 0)
                {
                    continue;
                }

                // The whole method replayed (every hook, in resolved order) against the method of the shipped output: equal normalised tokens everywhere
                // means equal windows around each of these anchors, with the hook's own call in place.
                beyond += past;
                methods++;
                var replay = MethodReplay.Begin(vanilla, manifest.Fields, group.Method, services, out _)!;
                foreach (var position in group.Positions)
                {
                    if (replay.Apply(manifest.Hooks[position].Hook) is { } reason)
                    {
                        differing.Add($"{manifest.Hooks[position].Hook.Name} not replayed: {reason}");
                    }
                }

                var first = manifest.Hooks[group.Positions[0]].Hook;
                var shipped = Assert.Single(patchedIndex.FindMethodByNameAndParameters(first.TypeName, first.Signature)); // modifiers may have changed its exposure
                var replayed = replay.BodyFor(IndexBase.Modified).Tokens;
                var expected = AnchorBody.Of(shipped).Tokens;
                if ($"{first.TypeName}::{first.Signature.Name}" == LegacyComparison.AccessibleMemberMethod && replayed.Length == expected.Length)
                {
                    // The two hooks of this method read the public property where the shipped output reads the protected field.
                    var picked = Enumerable.Range(0, replayed.Length).Where(i => replayed[i] != expected[i]).ToList();
                    Assert.Equal(2, picked.Count);
                    Assert.All(picked, i => Assert.Equal(("ldfld", "callvirt"), (expected[i].Split(':')[0], replayed[i].Split(':')[0])));
                    continue;
                }

                if (!replayed.SequenceEqual(expected))
                {
                    var at = Enumerable.Range(0, Math.Min(replayed.Length, expected.Length)).FirstOrDefault(i => replayed[i] != expected[i]);
                    differing.Add($"{first.TypeName}::{first.Signature.Name}: {replayed.Length}/{expected.Length} instructions, first difference at {at}");
                }
            }
        }

        Assert.Equal(81, beyond);
        Assert.Equal(_replayedMethods, methods);
        Assert.Empty(differing);
    }

    /// <summary>
    /// The vanilla folder with Oxide.Core.dll read from the patched folder; nothing is ever written.
    /// </summary>
    private sealed class OxideCoreOverlay(IAssemblySource vanilla, IAssemblySource patched) : IAssemblySource
    {
        private const string _oxideCore = "Oxide.Core.dll";

        public bool Exists(string relativePath) => IsOxideCore(relativePath) ? patched.Exists(relativePath) : vanilla.Exists(relativePath);

        public Stream OpenRead(string relativePath) => IsOxideCore(relativePath) ? patched.OpenRead(relativePath) : vanilla.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => vanilla.EnumerateFiles(searchPattern);

        private static bool IsOxideCore(string path) => string.Equals(path, _oxideCore, StringComparison.OrdinalIgnoreCase);
    }
}
