using System.Diagnostics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Verification and hashing over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>) and the vanilla install (<c>OXIDE_TEST_RUST_MANAGED</c>, read only).
/// Skipped when the variables are unset.
/// </summary>
public sealed class ProjectVerifierRealDataTests
{
    // The 12 hooks, on 7 methods, whose stored MsilHash no longer matches the vanilla method: every hook of those methods.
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

    private static readonly string[] _staleMethods =
    [
        "AutoTurret::SetTarget",
        "BaseBoat::GenerateOceanPatrolPath",
        "BasePlayer::Hurt",
        "PlayerMetabolism::RunMetabolism",
        "Recycler::RecycleThink",
        "Rust.Ai.Gen2.LivestockAnimal::AddFamiliarity",
        "TreeEntity::DidHitMarker",
    ];

    // The 13 hooks whose stored return type is stale (void or bool stored, bool, int or a class returned): they resolve, are not flagged, and are information.
    private static readonly string[] _staleReturnTypeHooks =
    [
        "CanUseFuel",
        "OnApartmentRoomCheckedout",
        "OnApartmentRoomCheckout",
        "OnEntityBuilt",
        "OnInterferenceUpdate",
        "OnLootEntity",
        "OnLootEntity [patch]",
        "OnPlayerMetabolize",
        "OnPlayerSpawn",
        "OnServerInitialize",
        "OnTerrainCreate",
        "OnWireClear",
        "OnWireClear [patch]",
    ];

    private static (string Managed, ResolvedProject Project) Load()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));

        return (managed, new LayerMerger().Merge(project!));
    }

    [Fact]
    public async Task Real_Rust_verify_finishes_within_60_seconds_and_flags_nothing_unexpected()
    {
        var (managed, project) = Load();
        var watch = Stopwatch.StartNew();

        // Oxide.Core.dll is deliberately absent from the input, whether or not the real folder happens to hold one: the test pins how the verifier behaves without it.
        var input = new WithoutFile(new DiskAssemblyStore(managed), "Oxide.Core.dll");
        var report = await new ProjectVerifier().VerifyAsync(project, input, null, TestContext.Current.CancellationToken);

        watch.Stop();
        var hooks = project.Manifests.Sum(m => m.Hooks.Length);
        var flaggedNames = report.Flagged.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();
        var summary = $"{hooks} hooks, {report.Flagged.Length} flagged: {string.Join(", ", flaggedNames)}; diagnostics: {string.Join(" | ", report.Diagnostics.Select(d => d.Code + " " + d.Message))}";

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"verification took {watch.Elapsed}");
        Assert.Equal(867, hooks);
        Assert.Equal(1508, project.Manifests.Sum(m => m.Modifiers.Length));
        Assert.Equal(4, project.Manifests.Sum(m => m.Fields.Length));

        // Hooks: 855 verify clean (13 of them with the informational stale return type), 12 are flagged for a changed body, none is missing.
        Assert.True(report.Flagged.All(f => f.ItemKind == FlaggedItemKinds.Hook && f.Kind == FlagKind.BodyChanged), summary);
        Assert.Equal(_staleHashHooks, flaggedNames);
        Assert.Equal(855, hooks - report.Flagged.Length);
        Assert.Equal(0, report.Flagged.Count(f => f.Kind is FlagKind.MethodRemoved or FlagKind.TypeRemoved or FlagKind.AssemblyMissing or FlagKind.SignatureChanged));

        // Every flagged hook item names its hook and carries the hash the method has now (not the stale stored one).
        var hooksById = project.Manifests.SelectMany(m => m.Hooks).Select(h => h.Hook).ToDictionary(h => h.Id);
        Assert.All(report.Flagged, f =>
        {
            Assert.NotNull(f.Hook);
            Assert.False(string.IsNullOrEmpty(f.CurrentHash));
            Assert.NotEqual(hooksById[f.Hook.Value].MsilHash, f.CurrentHash);
        });

        // Modifier names are not unique: the overloads share one, and only their signatures tell them apart, which is what a flagged item carries.
        var shared = project.Manifests.SelectMany(m => m.Modifiers).GroupBy(m => (m.AssemblyName, m.Name)).Where(g => g.Count() > 1).ToList();
        Assert.Equal(9, shared.Sum(g => g.Count()));
        Assert.All(shared, g => Assert.Equal(g.Count(), g.Select(m => m.Signature).Distinct().Count()));
        Assert.Empty(report.Flagged.Where(f => f.ItemKind == FlaggedItemKinds.Modifier));

        // The input has no Oxide.Core.dll (hidden above), so the new fields of an Oxide.Core type are not judged; one Info (final fix wave) says how many.
        var notChecked = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.FieldsNotChecked);
        Assert.Equal(Severity.Info, notChecked.Severity);
        Assert.StartsWith("1 new field(s) not checked: Oxide.Core.dll not found", notChecked.Message, StringComparison.Ordinal);

        // Informational only: the 13 stale return types are not among the flagged hooks and are the only other diagnostics.
        var returnTypes = report.Diagnostics.Where(d => d.Code != DiagnosticCodes.FieldsNotChecked).ToList();
        Assert.All(returnTypes, d => Assert.Equal(DiagnosticCodes.HookReturnTypeChanged, d.Code));
        var informational = returnTypes.Select(d => project.Manifests.SelectMany(m => m.Hooks).Single(h => h.Hook.Id == d.Hook).Hook.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(_staleReturnTypeHooks, informational);
        Assert.Empty(informational.Intersect(flaggedNames));
    }

    [Fact]
    public void Real_Rust_hashes_match_the_stored_MSILHash_for_unflagged_hooks()
    {
        var (managed, project) = Load();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());

        var hooks = 0;
        var matched = 0;
        var simpleHooks = 0;
        var simpleMatched = 0;
        var mismatchedMethods = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var manifest in project.Manifests.Where(m => m.Hooks.Length > 0))
        {
            var assembly = loader.LoadOriginal(manifest.AssemblyName, null);
            Assert.NotNull(assembly);
            var index = new AssemblyIndex(assembly);
            foreach (var hook in manifest.Hooks.Select(h => h.Hook))
            {
                var method = index.FindMethod(hook.TypeName, hook.Signature);
                Assert.NotNull(method);
                var equal = MethodHasher.Hash(method) == hook.MsilHash; // the production hasher, not the weaver listing
                hooks++;
                matched += equal ? 1 : 0;
                if (hook is SimpleHook && manifest.AssemblyName == "Assembly-CSharp.dll")
                {
                    simpleHooks++;
                    simpleMatched += equal ? 1 : 0;
                }

                if (!equal)
                {
                    mismatchedMethods.Add($"{hook.TypeName}::{method.Name}");
                }
            }
        }

        // 855 of 867 match (748 of the 759 Simple hooks of Assembly-CSharp): the rest are exactly the hooks of the 7 methods whose stored hash is stale,
        // a property of the project file and not of the hasher, which reproduces the other 855 values byte for byte.
        Assert.True(
            hooks == 867 && matched == 855 && simpleHooks == 759,
            $"{matched} of {hooks} hashes match ({simpleMatched} of {simpleHooks} Simple hooks of Assembly-CSharp); mismatched methods: {string.Join(", ", mismatchedMethods)}");
        Assert.Equal(_staleMethods, mismatchedMethods);
    }

    [Fact]
    public void Real_Rust_fingerprints_are_deterministic_and_survive_the_assembly_being_written_and_read_again()
    {
        var (managed, project) = Load();
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());
        var assembly = loader.LoadOriginal("Assembly-CSharp.dll", null)!;
        var index = new AssemblyIndex(assembly);
        var hooked = project.Manifests.Single(m => m.AssemblyName == "Assembly-CSharp.dll").Hooks
            .Select(h => index.FindMethod(h.Hook.TypeName, h.Hook.Signature)!)
            .Distinct()
            .ToList();
        var before = hooked.ToDictionary(m => m, MethodHasher.Fingerprint);
        var tokensBefore = hooked.ToDictionary(m => m, m => m.MetadataToken); // Cecil renumbers the definitions it writes, so keep the old numbers first

        // An unrelated type with a method goes in front of everything else, as an extra method in front of the others would in a recompile: every
        // later type and method gets a new metadata token when the assembly is written.
        var extra = new TypeDefinition("Oxide.Tests", "Unrelated", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, assembly.MainModule.TypeSystem.Object);
        var extraMethod = new MethodDefinition("Extra", MethodAttributes.Public | MethodAttributes.Static, assembly.MainModule.TypeSystem.Void);
        extraMethod.Body.GetILProcessor().Emit(OpCodes.Ret);
        extra.Methods.Add(extraMethod);
        assembly.MainModule.Types.Insert(1, extra);
        using var rewritten = new MemoryStream();
        assembly.Write(rewritten);
        rewritten.Position = 0;
        using var again = AssemblyDefinition.ReadAssembly(rewritten);
        var againIndex = new AssemblyIndex(again);

        var tokensMoved = 0;
        foreach (var (method, fingerprint) in before)
        {
            var twin = againIndex.FindMethod(method.DeclaringType.FullName, MethodSignatures.Of(method))!;
            tokensMoved += twin.MetadataToken == tokensBefore[method] ? 0 : 1;
            Assert.Equal(fingerprint, MethodHasher.Fingerprint(twin));
            Assert.NotEqual(string.Empty, fingerprint);
        }

        Assert.True(hooked.Count > 600, $"expected the hooked methods of Assembly-CSharp, found {hooked.Count}");
        Assert.True(tokensMoved > hooked.Count / 2, $"only {tokensMoved} of {hooked.Count} tokens moved: the test would prove little about tokens");

        // A fingerprint tells methods apart: most hooked methods have a fingerprint of their own.
        Assert.True(before.Values.Distinct().Count() > hooked.Count * 9 / 10);
    }

    /// <summary>
    /// A folder as it is, except that one file is not there.
    /// </summary>
    private sealed class WithoutFile(IAssemblySource inner, string hidden) : IAssemblySource
    {
        public bool Exists(string relativePath) => !IsHidden(relativePath) && inner.Exists(relativePath);

        public Stream OpenRead(string relativePath) =>
            IsHidden(relativePath) ? throw new FileNotFoundException("The file is hidden by the test.", relativePath) : inner.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => inner.EnumerateFiles(searchPattern).Where(file => !IsHidden(file));

        private bool IsHidden(string path) => string.Equals(path, hidden, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(path), hidden, StringComparison.OrdinalIgnoreCase);
    }
}
