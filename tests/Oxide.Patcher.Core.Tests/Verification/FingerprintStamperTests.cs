using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;
using static Oxide.Patcher.Verification.ReanchorFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Stamping context fingerprints onto hooks (ruling R9): from the vanilla method, only where the stored hash still matches, counted as the engine counts.
/// </summary>
public sealed class FingerprintStamperTests
{
    private const string _run = "A(); B(); C(); Anchor(); D(); E(); F();";

    private static readonly string _source = Game(_run, "public void Changed() { A(); B(); }");

    private static MethodDefinition Vanilla(EngineStore store, string name = "Run") =>
        store.Assembly(Assembly).MainModule.GetType("Game").Methods.Single(m => m.Name == name);

    [Fact]
    public void Stamp_honours_a_cancelled_token()
    {
        var store = Store((Assembly, _source));
        var run = Vanilla(store);
        var hook = Simple(Assembly, "Game", Signature("Run"), "Current", IndexOfCall(run, "Anchor")) with { MsilHash = MethodHasher.Hash(run) };

        Assert.Throws<OperationCanceledException>(() => FingerprintStamper.Stamp(Project(Manifest(Assembly, [hook])), store, new DiagnosticList(), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Stamp_only_hooks_whose_MsilHash_still_matches_the_method()
    {
        var store = Store((Assembly, _source));
        var run = Vanilla(store);
        var index = IndexOfCall(run, "Anchor");
        var current = Simple(Assembly, "Game", Signature("Run"), "Current", index) with { MsilHash = MethodHasher.Hash(run) };
        var stale = Simple(Assembly, "Game", Signature("Changed"), "Stale", 1) with { MsilHash = "a hash of another body" };
        var diagnostics = new DiagnosticList();

        var stamped = FingerprintStamper.Stamp(Project(Manifest(Assembly, [current, stale])), store, diagnostics, TestContext.Current.CancellationToken);

        var (id, fingerprint) = Assert.Single(stamped);
        Assert.Equal(current.Id, id);
        Assert.Equal(ContextFingerprint.Compute(run, index), fingerprint);
        var info = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.FingerprintNotStamped, info.Code);
        Assert.Equal(Severity.Info, info.Severity);
        Assert.Equal(stale.Id, info.Hook);
        Assert.Contains("hash", info.Message, StringComparison.Ordinal);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public void Stamp_counts_a_later_hook_in_the_body_as_the_earlier_hooks_of_its_method_changed_it()
    {
        var store = Store((Assembly, _source));
        var run = Vanilla(store);
        var hash = MethodHasher.Hash(run);
        var first = Simple(Assembly, "Game", Signature("Run"), "First", IndexOfCall(run, "Anchor"), order: 0) with { MsilHash = hash };

        // Where the engine's weaver is after the first hook: the second hook's legacy (Modified) index counts that body.
        var loader = new AssemblyLoader(store, new DiagnosticList());
        var assembly = loader.LoadOriginal(Assembly, null)!;
        var method = assembly.MainModule.GetType("Game").Methods.Single(m => m.Name == "Run");
        var weaver = new ILWeaver(method.Body, method.Module);
        var oxide = OxideInterface.Load(loader.LoadOriginal("Oxide.Core.dll", null)!);
        Assert.Equal(HookOutcome.Applied, new SimpleHookApplier().Apply(first, new HookApplyContext(assembly, method, weaver, oxide, loader, new Dictionary<HookId, HookDefinition>(), new DiagnosticList())).Outcome);
        var secondIndex = IndexOfCall(weaver.Instructions, "Anchor");
        var second = Simple(Assembly, "Game", Signature("Run"), "Second", secondIndex, order: 1) with { MsilHash = hash };
        var original = Simple(Assembly, "Game", Signature("Run"), "Original", IndexOfCall(run, "D"), order: 2) with { MsilHash = hash, IndexBase = IndexBase.Original };

        var stamped = FingerprintStamper.Stamp(Project(Manifest(Assembly, [first, second, original])), store, new DiagnosticList(), TestContext.Current.CancellationToken).ToDictionary(s => s.Id, s => s.Fingerprint);

        Assert.Equal(3, stamped.Count);
        Assert.Equal(ContextFingerprint.Compute(AnchorBody.Of(weaver, method), secondIndex), stamped[second.Id]);
        Assert.NotEqual(ContextFingerprint.Compute(run, secondIndex), stamped[second.Id]);
        Assert.Equal(ContextFingerprint.Compute(run, IndexOfCall(run, "D")), stamped[original.Id]); // an Original index counts the vanilla body
    }

    [Fact]
    public void Stamp_gives_a_Modify_hook_an_anchor_as_long_as_what_it_removes()
    {
        var store = Store((Assembly, _source));
        var run = Vanilla(store);
        var index = IndexOfCall(run, "Anchor");
        var modify = Modify(Assembly, "Game", Signature("Run"), "Removes", index, [new InstructionData("nop", OpType.None, null, false)]) with
        {
            MsilHash = MethodHasher.Hash(run),
            RemoveCount = 4,
        };

        var (_, fingerprint) = Assert.Single(FingerprintStamper.Stamp(Project(Manifest(Assembly, [modify])), store, new DiagnosticList(), TestContext.Current.CancellationToken));

        Assert.Equal(ContextFingerprint.Compute(AnchorBody.Of(run), index, 4), fingerprint);
    }

    [Fact]
    public void Stamp_reports_hooks_it_cannot_stamp_and_goes_on()
    {
        var store = Store((Assembly, _source));
        var run = Vanilla(store);
        var hash = MethodHasher.Hash(run);
        var outside = Simple(Assembly, "Game", Signature("Run"), "Outside", 999) with { MsilHash = hash };
        var missing = Simple(Assembly, "Game", Signature("Gone"), "Missing", 0) with { MsilHash = hash };
        var kindless = Fake(Assembly, "Game", Signature("Run"), "Kindless");
        var good = Simple(Assembly, "Game", Signature("Run"), "Good", IndexOfCall(run, "Anchor")) with { MsilHash = hash };
        var nowhere = Simple("Nowhere.dll", "Game", Signature("Run"), "Nowhere", 0) with { MsilHash = hash };
        var diagnostics = new DiagnosticList();

        var stamped = FingerprintStamper.Stamp(Project(Manifest(Assembly, [outside, missing, kindless, good]), Manifest("Nowhere.dll", [nowhere])), store, diagnostics, TestContext.Current.CancellationToken);

        Assert.Equal([good.Id], stamped.Select(s => s.Id));
        var notStamped = diagnostics.Items.Where(d => d.Code == DiagnosticCodes.FingerprintNotStamped).Select(d => d.Hook!.Value.Value).Order(StringComparer.Ordinal);
        Assert.Equal(new[] { outside.Id, missing.Id, kindless.Id }.Select(i => i.Value).Order(StringComparer.Ordinal), notStamped);
        Assert.Contains(diagnostics.Items, d => d.Code == DiagnosticCodes.AssemblyMissing); // the loader's own diagnostic is passed on
    }

    [Fact]
    public void Stamp_does_not_stamp_a_later_hook_when_an_earlier_hook_of_its_method_cannot_be_replayed()
    {
        // No Oxide.Core: the first (Simple) hook cannot be applied, so the second hook's legacy index cannot be counted as the engine counts it.
        var store = new EngineStore();
        store.Seed(Assembly, CorpusCompiler.Compile(_source, "Game"));
        var run = Vanilla(store);
        var hash = MethodHasher.Hash(run);
        var first = Simple(Assembly, "Game", Signature("Run"), "First", IndexOfCall(run, "Anchor"), order: 0) with { MsilHash = hash };
        var second = Simple(Assembly, "Game", Signature("Run"), "Second", IndexOfCall(run, "E"), order: 1) with { MsilHash = hash };
        var above = Simple(Assembly, "Game", Signature("Run"), "Above", IndexOfCall(run, "A"), order: 2) with { MsilHash = hash };
        var diagnostics = new DiagnosticList();

        var stamped = FingerprintStamper.Stamp(Project(Manifest(Assembly, [first, second, above])), store, diagnostics, TestContext.Current.CancellationToken);

        Assert.Equal([first.Id, above.Id], stamped.Select(s => s.Id)); // a hook above the one that failed does not depend on it
        var skipped = Assert.Single(diagnostics.Items, d => d.Code == DiagnosticCodes.FingerprintNotStamped);
        Assert.Equal(second.Id, skipped.Hook);
        Assert.Contains("First", skipped.Message, StringComparison.Ordinal);
    }
}
