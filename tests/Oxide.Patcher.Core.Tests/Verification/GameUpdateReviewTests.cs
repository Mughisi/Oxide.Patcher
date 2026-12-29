using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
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
/// The game update review: every hook of a project re-anchored against the new build, counted as the engine counts (earlier hooks of a method replayed),
/// with the stale <c>X_Original.dll</c> case (OXP2202) refused or, when the caller asks, compared old against new.
/// </summary>
public sealed class GameUpdateReviewTests
{
    private const string _run = "A(); B(); C(); Anchor(); D(); E(); F();";
    private const string _moved = "X(); " + _run;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<ReviewReport> Review(ResolvedProject project, IAssemblySource store, ReviewOptions? options = null) =>
        new GameUpdateReview().ReviewAsync(project, store, options ?? new ReviewOptions(), null, Token);

    private static MethodDefinition Vanilla(EngineStore store, string file = Assembly, string name = "Run") =>
        store.Assembly(file).MainModule.GetType("Game").Methods.Single(m => m.Name == name);

    /// <summary>
    /// The hooks with the fingerprints the stamper gives them in <paramref name="store"/> (the build before the update).
    /// </summary>
    private static HookDefinition[] Stamped(EngineStore store, params HookDefinition[] hooks)
    {
        var stamped = FingerprintStamper.Stamp(Project(Manifest(Assembly, hooks)), store, new DiagnosticList(), TestContext.Current.CancellationToken).ToDictionary(s => s.Id, s => s.Fingerprint);

        return [.. hooks.Select(h => stamped.TryGetValue(h.Id, out var fingerprint) ? h with { ContextFingerprint = fingerprint } : h)];
    }

    /// <summary>
    /// Where <paramref name="callee"/> is called in <c>Run</c> after <paramref name="earlier"/> was woven in (a legacy, Modified index).
    /// </summary>
    private static int IndexAfter(EngineStore store, SimpleHook earlier, string callee)
    {
        var loader = new AssemblyLoader(store, new DiagnosticList());
        var assembly = loader.LoadOriginal(Assembly, null)!;
        var method = assembly.MainModule.GetType("Game").Methods.Single(m => m.Name == "Run");
        var weaver = new ILWeaver(method.Body, method.Module);
        var oxide = OxideInterface.Load(loader.LoadOriginal("Oxide.Core.dll", null)!);
        var result = new SimpleHookApplier().Apply(earlier, new HookApplyContext(assembly, method, weaver, oxide, loader, new Dictionary<HookId, HookDefinition>(), new DiagnosticList()));
        Assert.Equal(HookOutcome.Applied, result.Outcome);

        return IndexOfCall(weaver.Instructions, callee);
    }

    private static SimpleHook RunHook(EngineStore store, string name, string callee, int order = 0, string? baseHook = null) =>
        Simple(Assembly, "Game", Signature("Run"), name, IndexOfCall(Vanilla(store), callee), order, baseHook) with { MsilHash = MethodHasher.Hash(Vanilla(store)) };

    private static EngineStore StaleOriginal(string oldRun, string newRun)
    {
        var store = Store((Assembly, Game(newRun)));
        store.Seed("Game_Original.dll", CorpusCompiler.Compile(Game(oldRun), "Game"));

        return store;
    }

    [Fact]
    public async Task New_vanilla_X_beside_a_stale_X_Original_verifies_clean_but_the_review_refuses_it_by_default()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, RunHook(old, "OnAnchor", "Anchor"));
        var store = StaleOriginal(_run, _moved);
        var project = Project(Manifest(Assembly, hooks));

        // The pinned combination: the verifier reads the old X_Original.dll, so nothing is flagged and only the loader's warning tells.
        var verification = await new ProjectVerifier().VerifyAsync(project, store, null, Token);
        Assert.True(verification.IsClean);
        Assert.Contains(verification.Diagnostics, d => d.Code == DiagnosticCodes.OriginalMayBeStale);

        var report = await Review(project, store);

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.NotReviewed, review.Status);
        Assert.Empty(review.Proposals);
        var refused = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.ReviewRefusedStaleOriginal);
        Assert.Equal(Severity.Error, refused.Severity);
        Assert.Equal(Assembly, refused.Assembly);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.Equal([Assembly], report.StaleOriginals);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task Compare_with_current_assembly_reanchors_a_legacy_hook_from_the_old_build_and_writes_nothing()
    {
        var old = Store((Assembly, Game(_run)));
        var legacy = RunHook(old, "OnAnchor", "Anchor"); // never stamped: no fingerprint
        var store = StaleOriginal(_run, _moved);
        var updated = Vanilla(store);

        var report = await Review(Project(Manifest(Assembly, [legacy])), store, new ReviewOptions(StaleOriginalPolicy.CompareWithCurrentAssembly));

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.Moved, review.Status);
        Assert.Equal(legacy.InjectionIndex, review.StoredIndex);
        Assert.Equal(IndexOfCall(updated, "Anchor"), review.Proposals[0].InjectionIndex);
        Assert.Equal(1.0, review.Proposals[0].Confidence);
        Assert.Equal(MethodHasher.Hash(updated), review.CurrentHash);
        Assert.Equal(ContextFingerprint.Compute(updated, IndexOfCall(updated, "Anchor")), review.Fingerprint);
        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.ReviewedAgainstCurrentAssembly);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal([Assembly], report.StaleOriginals);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task A_hook_whose_method_is_unchanged_is_Unchanged_and_a_flagged_one_at_the_same_place_is_Confirmed()
    {
        var store = Store((Assembly, Game(_run)));
        var hooks = Stamped(store, RunHook(store, "Plain", "Anchor"), RunHook(store, "Flagged", "F", order: 1));
        hooks[1] = hooks[1] with { Flagged = true, FlagReason = "Referenced method has changed" };

        var report = await Review(Project(Manifest(Assembly, hooks)), store);

        Assert.Equal(["Plain", "Flagged"], report.Hooks.Select(h => h.Name));
        Assert.Equal(ReviewStatus.Unchanged, report.Hooks[0].Status);
        Assert.Empty(report.Hooks[0].Proposals);
        Assert.Equal(ReviewStatus.Confirmed, report.Hooks[1].Status);
        Assert.Equal(report.Hooks[1].StoredIndex, report.Hooks[1].Proposals[0].InjectionIndex);
        Assert.Empty(report.StaleOriginals);
    }

    [Fact]
    public async Task A_body_change_without_a_fingerprint_is_reported_not_guessed()
    {
        var old = Store((Assembly, Game(_run)));
        var legacy = RunHook(old, "OnAnchor", "Anchor");

        var report = await Review(Project(Manifest(Assembly, [legacy])), Store((Assembly, Game(_moved))));

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.NoFingerprint, review.Status);
        Assert.Empty(review.Proposals);
        Assert.NotNull(review.CurrentHash);
    }

    [Fact]
    public async Task A_stored_fingerprint_this_version_cannot_read_is_reported_and_treated_as_missing()
    {
        var old = Store((Assembly, Game(_run)));
        var hook = RunHook(old, "OnAnchor", "Anchor") with { ContextFingerprint = "not-a-fingerprint" };

        var report = await Review(Project(Manifest(Assembly, [hook])), Store((Assembly, Game(_moved))));

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.NoFingerprint, review.Status);
        Assert.Empty(review.Proposals);
        var diagnostic = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.InvalidContextFingerprint);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal(hook.Id, diagnostic.Hook);
    }

    [Fact]
    public async Task A_clone_moves_with_its_base_and_counts_the_body_after_its_base()
    {
        var old = Store((Assembly, Game(_run)));
        var baseHook = RunHook(old, "Base", "Anchor");
        var clone = Simple(Assembly, "Game", Signature("Run"), "Clone", IndexAfter(old, baseHook, "Anchor"), order: 1, baseHook: "Base") with { MsilHash = baseHook.MsilHash };
        var hooks = Stamped(old, baseHook, clone);
        var store = Store((Assembly, Game(_moved)));

        var report = await Review(Project(Manifest(Assembly, hooks)), store);

        Assert.Equal([ReviewStatus.Moved, ReviewStatus.Moved], report.Hooks.Select(h => h.Status));
        var newBase = report.Hooks[0].Proposals[0].InjectionIndex;
        Assert.Equal(IndexOfCall(Vanilla(store), "Anchor"), newBase);
        Assert.Equal(IndexAfter(store, baseHook with { InjectionIndex = newBase }, "Anchor"), report.Hooks[1].Proposals[0].InjectionIndex);
        Assert.Equal(clone.InjectionIndex + 2, report.Hooks[1].Proposals[0].InjectionIndex);
    }

    [Fact]
    public async Task A_clone_of_a_base_that_did_not_resolve_is_BaseUnresolved()
    {
        var old = Store((Assembly, Game(_run)));
        var baseHook = RunHook(old, "Base", "Anchor");
        var clone = Simple(Assembly, "Game", Signature("Run"), "Clone", IndexAfter(old, baseHook, "E"), order: 1, baseHook: "Base") with { MsilHash = baseHook.MsilHash };
        var hooks = Stamped(old, baseHook, clone);

        var report = await Review(Project(Manifest(Assembly, hooks)), Store((Assembly, Game("A(); B(); C(); X(); Y(); D(); E(); F();"))));

        // Anchor() is gone: call X() and call Y() fit its context equally badly, so the base is ambiguous (never a confident guess).
        Assert.Equal(ReviewStatus.Ambiguous, report.Hooks[0].Status);
        Assert.Equal(ReviewStatus.BaseUnresolved, report.Hooks[1].Status);
        Assert.Contains("Base", report.Hooks[1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ambiguous_and_not_found_hooks_are_reported_with_their_proposals_and_without_a_guess()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, RunHook(old, "OnAnchor", "Anchor"));

        var ambiguous = await Review(Project(Manifest(Assembly, hooks)), Store((Assembly, Game(_run + " " + _run))));
        var notFound = await Review(Project(Manifest(Assembly, hooks)), Store((Assembly, Game("X(); Y();"))));

        Assert.Equal(ReviewStatus.Ambiguous, ambiguous.Hooks[0].Status);
        Assert.True(ambiguous.Hooks[0].Proposals.Length >= 2);
        Assert.Contains("2 positions", ambiguous.Hooks[0].Reason, StringComparison.Ordinal);
        Assert.Equal(ReviewStatus.NotFound, notFound.Hooks[0].Status);
        Assert.Empty(notFound.Hooks[0].Proposals);
        Assert.Null(notFound.Hooks[0].Fingerprint);
    }

    [Fact]
    public async Task A_hook_whose_method_is_gone_gets_candidates()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, RunHook(old, "OnAnchor", "Anchor"));
        var moved = Store((Assembly, Game("A();").Replace("public void Run()", "public void Walk()", StringComparison.Ordinal) + "public class Runner { public void Run() { Game.A(); Game.B(); Game.C(); Game.Anchor(); Game.D(); Game.E(); Game.F(); } }"));

        var report = await Review(Project(Manifest(Assembly, hooks)), moved);

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.MethodMissing, review.Status);
        Assert.Equal("Runner", review.Candidates[0].TypeName);
        Assert.Null(review.CurrentHash);
    }

    [Fact]
    public async Task Initialize_Oxide_and_Modify_hooks_are_reanchored_and_a_kind_without_an_index_is_not_applicable()
    {
        var old = Store((Assembly, Game(_run)));
        var run = Vanilla(old);
        var hash = MethodHasher.Hash(run);
        var signature = Signature("Run");
        var initialize = new InitOxideHook(HookId.From(Assembly, "Game", signature, "Init"), "Init", "Init", null, null, Assembly, "Game", signature, hash, false, null, null, 0, null)
        {
            InjectionIndex = IndexOfCall(run, "A"),
        };
        // A legacy index counts the body after the earlier Initialize call: the nop after F() is one further down than in the vanilla body.
        var modify = Modify(Assembly, "Game", signature, "Modify", IndexOfCall(run, "F") + 2, [new InstructionData("nop", OpType.None, null, false)], order: 1) with { MsilHash = hash };
        var kindless = Fake(Assembly, "Game", signature, "Kindless", order: 2);
        var hooks = Stamped(old, initialize, modify, kindless);
        var store = Store((Assembly, Game(_moved)));

        var report = await Review(Project(Manifest(Assembly, hooks)), store);

        var byName = report.Hooks.ToDictionary(h => h.Name);
        Assert.Equal(ReviewStatus.Moved, byName["Init"].Status);
        Assert.Equal(IndexOfCall(Vanilla(store), "A"), byName["Init"].Proposals[0].InjectionIndex);
        Assert.Equal(ReviewStatus.Moved, byName["Modify"].Status);
        Assert.Equal(modify.InjectionIndex + 2, byName["Modify"].Proposals[0].InjectionIndex); // X() and its nop were added above
        Assert.Equal(ReviewStatus.NotApplicable, byName["Kindless"].Status);
        Assert.Null(byName["Kindless"].StoredIndex);
    }

    [Fact]
    public async Task Unusable_assemblies_and_unreadable_bodies_are_not_reviewed_and_the_rest_goes_on()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, RunHook(old, "OnAnchor", "Anchor"));
        var other = Simple("Gone.dll", "Game", Signature("Run"), "Gone", 0) with { MsilHash = "h" };
        var store = Store();
        store.Seed(Assembly, CorruptFirstOpcode(CorpusCompiler.Compile(Game(_moved), "Game"), "Game", "Run"));

        var report = await Review(Project(Manifest(Assembly, hooks), Manifest("Gone.dll", [other])), store);

        Assert.Equal([ReviewStatus.NotReviewed, ReviewStatus.NotReviewed], report.Hooks.Select(h => h.Status));
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.HookNotReviewable && d.Hook == hooks[0].Id);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyMissing);
    }

    [Fact]
    public async Task The_review_can_be_cancelled_and_reports_progress_per_manifest()
    {
        var store = Store((Assembly, Game(_run)));
        var project = Project(Manifest(Assembly, Stamped(store, RunHook(store, "OnAnchor", "Anchor"))));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var progress = new List<PatchProgress>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GameUpdateReview().ReviewAsync(project, store, new ReviewOptions(), null, cancelled.Token));
        await new GameUpdateReview().ReviewAsync(project, store, new ReviewOptions(), new SynchronousProgress(progress), Token);

        Assert.Equal([new PatchProgress(GameUpdateReview.ReviewStage, 1, 1)], progress);
    }

    [Fact]
    public async Task A_hook_on_the_second_of_two_identical_copies_is_not_moved_to_the_first_when_the_second_changes()
    {
        const string copy = "A(); Use(1); Anchor(); D(); E();";
        var old = Store((Assembly, Game(copy + " " + copy)));
        var run = Vanilla(old);
        var onSecond = Simple(Assembly, "Game", Signature("Run"), "OnSecond", IndexOfCall(run, "Anchor", 1)) with { MsilHash = MethodHasher.Hash(run) };
        var stamped = Stamped(old, onSecond);
        var legacyWindow = onSecond with { ContextFingerprint = ContextFingerprint.Compute(run, onSecond.InjectionIndex) }; // the plain 3/3 window, not unique in its body
        var store = Store((Assembly, Game(copy + " A(); Use(2); Anchor(); D(); E();")));
        var first = IndexOfCall(Vanilla(store), "Anchor");
        var second = IndexOfCall(Vanilla(store), "Anchor", 1);

        foreach (var hook in new[] { stamped[0], legacyWindow })
        {
            var review = (await Review(Project(Manifest(Assembly, [hook])), store)).Hooks[0];

            if (review.Status is ReviewStatus.Confirmed or ReviewStatus.Moved)
            {
                Assert.Equal(second, review.Proposals[0].InjectionIndex);
            }
            else
            {
                Assert.Contains(review.Status, new[] { ReviewStatus.Ambiguous, ReviewStatus.LowConfidence });
            }

            Assert.False(review.Status is ReviewStatus.Confirmed or ReviewStatus.Moved && review.Proposals[0].InjectionIndex == first, $"{review.Status}: {review.Reason}");
        }

        Assert.Equal(ReviewStatus.Ambiguous, (await Review(Project(Manifest(Assembly, [legacyWindow])), store)).Hooks[0].Status);
    }

    [Fact]
    public async Task A_deleted_anchor_is_not_moved_to_a_look_alike_elsewhere()
    {
        // The 3/3 window of the first Anchor() is identical at the second one; the update deletes the first.
        var old = Store((Assembly, Game("A(); B(); C(); Anchor(); D(); E(); F(); X(); B(); C(); Anchor(); D(); E(); Y();")));
        var hooks = Stamped(old, RunHook(old, "OnAnchor", "Anchor"));
        var store = Store((Assembly, Game("A(); B(); C(); D(); E(); F(); X(); B(); C(); Anchor(); D(); E(); Y();")));

        var review = (await Review(Project(Manifest(Assembly, hooks)), store)).Hooks[0];

        Assert.DoesNotContain(review.Status, new[] { ReviewStatus.Confirmed, ReviewStatus.Moved });
    }

    [Fact]
    public async Task A_missing_Oxide_Core_is_reported_once_when_hooks_need_it_for_the_replay()
    {
        var store = new EngineStore();
        store.Seed(Assembly, CorpusCompiler.Compile(Game(_run), "Game"));
        var run = Vanilla(store);
        var hooks = new HookDefinition[]
        {
            RunHook(store, "First", "Anchor"),
            RunHook(store, "Second", "E", order: 1),
        };

        var report = await Review(Project(Manifest(Assembly, hooks)), store);
        var stampDiagnostics = new DiagnosticList();
        FingerprintStamper.Stamp(Project(Manifest(Assembly, hooks)), store, stampDiagnostics, TestContext.Current.CancellationToken);

        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Single(stampDiagnostics.Items, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
        var notStamped = Assert.Single(stampDiagnostics.Items, d => d.Code == DiagnosticCodes.FingerprintNotStamped);
        Assert.Contains("Oxide.Core", notStamped.Message, StringComparison.Ordinal); // the replay failure reason is in the message
        Assert.NotNull(run);
    }

    private sealed class SynchronousProgress(List<PatchProgress> items) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => items.Add(value);
    }
}
