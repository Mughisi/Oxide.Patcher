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
    public async Task A_flagged_hook_without_a_fingerprint_is_not_said_to_be_in_a_changed_method()
    {
        var store = Store((Assembly, Game(_run)));
        var hook = RunHook(store, "OnAnchor", "Anchor") with { Flagged = true };

        var report = await Review(Project(Manifest(Assembly, [hook])), store);

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.NoFingerprint, review.Status);
        Assert.Equal(
            "The hook is flagged and has no context fingerprint to look for, although the method body has the stored hash; a person keeps the index or picks another.",
            review.Reason);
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

    [Theory]
    [InlineData(IndexBase.Modified)]
    [InlineData(IndexBase.Original)]
    public async Task An_unflagged_hook_whose_index_is_outside_its_unchanged_method_is_not_Unchanged(IndexBase indexBase)
    {
        var store = Store((Assembly, Game(_run)));
        var hook = RunHook(store, "Outside", "Anchor") with { InjectionIndex = 99, IndexBase = indexBase };

        var report = await Review(Project(Manifest(Assembly, [hook])), store);

        var review = Assert.Single(report.Hooks);
        Assert.Equal(ReviewStatus.CannotApply, review.Status);
        Assert.Contains("99", review.Reason, StringComparison.Ordinal);
        Assert.Empty(review.Proposals);
        Assert.Null(review.Fingerprint);
        Assert.Equal(MethodHasher.Hash(Vanilla(store)), review.CurrentHash);
        Assert.Equal(99, Assert.Single(review.Misfits).Index);
    }

    [Fact]
    public async Task A_stored_index_outside_the_new_body_is_listed_as_one_the_hook_does_not_fit()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, RunHook(old, "OnF", "F"));

        var report = await Review(Project(Manifest(Assembly, hooks)), Store((Assembly, Game("Anchor();"))));

        var review = Assert.Single(report.Hooks);
        Assert.Contains(review.Misfits, misfit => misfit.Index == review.StoredIndex && misfit.Problem.Length > 0);
        Assert.DoesNotContain(review.Misfits, misfit => misfit.Index == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hook_behind_one_the_review_cannot_replay_is_not_judged_by_its_index(bool withoutOxideCore)
    {
        var store = new EngineStore();
        if (withoutOxideCore)
        {
            store.Seed(Assembly, CorpusCompiler.Compile(Game(_run), "Game"));
        }
        else
        {
            store = Store((Assembly, Game(_run)));
        }

        // The first hook is replayed neither without Oxide.Core nor, as it reads a field the project adds, with it; the second counts what the first adds.
        InstructionData[] readsAddedField = [new("ldsfld", OpType.Field, "Game|Game|Added", false), new("pop", OpType.None, null, false)];
        HookDefinition first = withoutOxideCore
            ? RunHook(store, "First", "Anchor")
            : Modify(Assembly, "Game", Signature("Run"), "First", 0, readsAddedField) with { MsilHash = MethodHasher.Hash(Vanilla(store)) };
        var second = RunHook(store, "Second", "E", order: 1) with { InjectionIndex = Vanilla(store).Body.Instructions.Count + 1 };

        var report = await Review(Project(Manifest(Assembly, [first, second])), store);

        Assert.All(report.Hooks, review => Assert.Equal(ReviewStatus.Unchanged, review.Status));
    }

    [Theory]
    [InlineData("this.Added")]
    [InlineData("p0.Added")]
    public async Task A_hook_that_passes_a_field_the_project_adds_is_Unchanged_in_its_unchanged_method(string argument)
    {
        var store = Store((Assembly, Game(_run, "public void Take(Game other) { A(); B(); }")));
        var take = Signature("Take", parameters: "Game");
        var hook = Simple(Assembly, "Game", take, "OnTake", 0) with
        {
            MsilHash = MethodHasher.Hash(Vanilla(store, name: "Take")),
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = argument,
        };
        var project = Project(Manifest(Assembly, [hook], fields: [Field(Assembly, "Game", "Added", "System.Runtime|System.Int32")]));

        var review = Assert.Single((await Review(project, store)).Hooks);
        var patched = await Run(Engine(), project, store);

        Assert.Equal(ReviewStatus.Unchanged, review.Status);
        Assert.Equal([HookOutcome.Applied], Outcomes(patched));
    }

    [Fact]
    public async Task A_hook_behind_a_flagged_one_that_removes_instructions_is_judged_by_no_body_patching_does_not_make()
    {
        var store = Store((Assembly, Game(_run)));
        var hash = MethodHasher.Hash(Vanilla(store));
        var removes = Modify(Assembly, "Game", Signature("Run"), "Removes", 0, []) with { MsilHash = hash, RemoveCount = 3 };
        var atEnd = RunHook(store, "AtEnd", "F", order: 1) with { InjectionIndex = Vanilla(store).Body.Instructions.Count - 1 };
        var hooks = Stamped(store, removes, atEnd);
        hooks[0] = hooks[0] with { Flagged = true };
        var project = Project(Manifest(Assembly, hooks));

        var report = await Review(project, store);
        var patched = await Run(Engine(), project, store);

        Assert.Equal(ReviewStatus.Confirmed, report.Hooks[0].Status);
        Assert.Equal(ReviewStatus.Unchanged, report.Hooks[1].Status);
        Assert.Empty(report.Hooks[1].Misfits);
        Assert.Equal([HookOutcome.Skipped, HookOutcome.Applied], Outcomes(patched));
    }

    [Fact]
    public async Task A_hook_behind_a_flagged_one_without_a_position_is_not_judged_by_its_index()
    {
        var store = Store((Assembly, Game(_run)));
        var flagged = RunHook(store, "Flagged", "Anchor") with { Flagged = true };
        var second = RunHook(store, "Second", "E", order: 1) with { InjectionIndex = Vanilla(store).Body.Instructions.Count + 1 };

        var report = await Review(Project(Manifest(Assembly, [flagged, second])), store);

        Assert.Equal(ReviewStatus.NoFingerprint, report.Hooks[0].Status);
        Assert.Equal(ReviewStatus.Unchanged, report.Hooks[1].Status);
    }

    [Fact]
    public async Task A_hook_behind_one_without_a_position_has_no_index_listed_as_one_it_does_not_fit()
    {
        var old = Store((Assembly, Game(_run)));
        var first = RunHook(old, "First", "Anchor");
        var second = RunHook(old, "Second", "E", order: 1) with { InjectionIndex = 50 };

        var report = await Review(Project(Manifest(Assembly, [first, second])), Store((Assembly, Game(_moved))));

        Assert.Equal(ReviewStatus.NoFingerprint, report.Hooks[0].Status);
        Assert.Empty(report.Hooks[1].Misfits);
    }

    [Theory]
    [InlineData(IndexBase.Original, 99)]
    [InlineData(IndexBase.Original, -1)]
    [InlineData(IndexBase.Modified, -1)]
    public async Task An_index_no_earlier_hook_can_bring_into_the_body_is_judged_behind_a_flagged_one(IndexBase indexBase, int index)
    {
        var store = Store((Assembly, Game(_run)));
        var flagged = RunHook(store, "Flagged", "Anchor") with { Flagged = true };
        var second = RunHook(store, "Second", "E", order: 1) with { InjectionIndex = index, IndexBase = indexBase };

        var report = await Review(Project(Manifest(Assembly, [flagged, second])), store);

        Assert.Equal(ReviewStatus.CannotApply, report.Hooks[1].Status);
    }

    [Theory]
    [InlineData(1, ReviewStatus.Unchanged)]
    [InlineData(2, ReviewStatus.CannotApply)]
    public async Task A_removal_that_reaches_the_end_of_its_unchanged_method_is_not_Unchanged(int removeCount, ReviewStatus expected)
    {
        var store = Store((Assembly, Game(_run)));
        var index = Vanilla(store).Body.Instructions.Count - 2;
        var hook = Modify(Assembly, "Game", Signature("Run"), "Removes", index, []) with { MsilHash = MethodHasher.Hash(Vanilla(store)), RemoveCount = removeCount };
        var project = Project(Manifest(Assembly, [hook]));

        var review = Assert.Single((await Review(project, store)).Hooks);
        var patched = await Run(Engine(), project, store);

        Assert.Equal(expected, review.Status);
        Assert.Equal([expected == ReviewStatus.Unchanged ? HookOutcome.Applied : HookOutcome.Failed], Outcomes(patched));
    }

    [Theory]
    [InlineData(CSharpHookMode.Replace, 2, 0, ReviewStatus.Unchanged)]
    [InlineData(CSharpHookMode.Replace, 3, 0, ReviewStatus.CannotApply)]
    [InlineData(CSharpHookMode.Insert, 3, 0, ReviewStatus.Unchanged)]
    [InlineData(CSharpHookMode.Insert, 0, 2, ReviewStatus.CannotApply)]
    public async Task CSharp_code_that_replaces_more_than_its_unchanged_method_has_is_not_Unchanged(CSharpHookMode mode, int replaceCount, int further, ReviewStatus expected)
    {
        var store = Store((Assembly, Game(_run)));
        var signature = Signature("Run");
        var hook = new CSharpHook(HookId.From(Assembly, "Game", signature, "Replaces"), "Replaces", "Replaces", null, null, Assembly, "Game", signature,
            MethodHasher.Hash(Vanilla(store)), false, null, null, 0, null)
        {
            InjectionIndex = Vanilla(store).Body.Instructions.Count - 2 + further,
            Mode = mode,
            ReplaceCount = replaceCount,
        };

        var review = Assert.Single((await Review(Project(Manifest(Assembly, [hook])), store)).Hooks);

        Assert.Equal(expected, review.Status);
    }

    // Code that takes the place of the whole of Run.
    private static CSharpHook WholeMethod(EngineStore store, int index = 0) =>
        new(HookId.From(Assembly, "Game", Signature("Run"), "Whole"), "Whole", "Whole", null, null, Assembly, "Game", Signature("Run"), MethodHasher.Hash(Vanilla(store)), false, null, null, 0, null)
        {
            InjectionIndex = index,
            Mode = CSharpHookMode.ReplaceBody,
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Code_that_replaces_a_changed_method_is_for_a_person_to_decide_and_then_quiet(bool stamped)
    {
        var old = Store((Assembly, Game(_run)));
        var hook = stamped ? Stamped(old, WholeMethod(old))[0] : WholeMethod(old);
        Assert.Equal(stamped, hook.ContextFingerprint is not null);

        // The start of the method, all the context there is of the hook, stays the same.
        var updated = Store((Assembly, Game(_run + " X();")));

        var review = Assert.Single((await Review(Project(Manifest(Assembly, [hook])), updated)).Hooks);

        Assert.Equal(ReviewStatus.LowConfidence, review.Status);
        Assert.Contains("the method this code replaces was changed", review.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(review.Proposals);
        Assert.Empty(review.Misfits);
        Assert.Null(review.Fingerprint);

        var accepted = Stamped(updated, hook with { MsilHash = review.CurrentHash!, ContextFingerprint = null });

        Assert.Equal(ReviewStatus.Unchanged, Assert.Single((await Review(Project(Manifest(Assembly, accepted)), updated)).Hooks).Status);
    }

    [Fact]
    public async Task Code_that_replaces_a_changed_method_is_not_confirmed_from_the_old_build_either()
    {
        var hook = WholeMethod(Store((Assembly, Game(_run))));

        var report = await Review(Project(Manifest(Assembly, [hook])), StaleOriginal(_run, _run + " X();"), new ReviewOptions(StaleOriginalPolicy.CompareWithCurrentAssembly));

        Assert.Equal(ReviewStatus.LowConfidence, Assert.Single(report.Hooks).Status);
    }

    [Fact]
    public async Task A_hook_behind_code_that_replaces_a_changed_method_waits_for_it_wherever_it_is()
    {
        var old = Store((Assembly, Game(_run)));
        var hooks = Stamped(old, WholeMethod(old, index: 9), RunHook(old, "Start", "A", order: 1));

        var report = await Review(Project(Manifest(Assembly, hooks)), Store((Assembly, Game(_run + " X();"))));

        Assert.Equal([ReviewStatus.LowConfidence, ReviewStatus.LowConfidence], report.Hooks.Select(h => h.Status));
    }

    [Fact]
    public async Task Flagged_code_that_replaces_an_unchanged_method_is_Confirmed()
    {
        var store = Store((Assembly, Game(_run)));

        var review = Assert.Single((await Review(Project(Manifest(Assembly, [WholeMethod(store) with { Flagged = true, FlagReason = "flagged" }])), store)).Hooks);

        Assert.Equal(ReviewStatus.Confirmed, review.Status);
        Assert.Equal(0, Assert.Single(review.Proposals).InjectionIndex);
    }

    [Theory]
    [InlineData(true, false, false, ReviewStatus.LowConfidence)]
    [InlineData(true, false, true, ReviewStatus.LowConfidence)]
    [InlineData(false, false, false, ReviewStatus.Moved)]
    [InlineData(true, true, false, ReviewStatus.Confirmed)]
    public async Task Code_that_reads_locals_of_a_changed_method_is_for_a_person_to_decide(bool readsLocals, bool isUnchanged, bool hasNoHash, ReviewStatus expected)
    {
        var old = Store((Assembly, Game(_run)));
        var hook = Stamped(old, WholeMethod(old) with
        {
            Mode = CSharpHookMode.Insert,
            InjectionIndex = IndexOfCall(Vanilla(old), "Anchor"),
            Locals = readsLocals ? [new SnippetLocal("alive", 0, "System.Boolean"), new SnippetLocal("count", 2, "System.Int32", "held")] : [],
        })[0];
        hook = hook with { Flagged = isUnchanged, MsilHash = hasNoHash ? string.Empty : hook.MsilHash };
        var store = isUnchanged ? old : Store((Assembly, Game(_moved)));

        var review = Assert.Single((await Review(Project(Manifest(Assembly, [hook])), store)).Hooks);

        Assert.Equal(expected, review.Status);
        Assert.Equal(IndexOfCall(Vanilla(store), "Anchor"), review.Proposals[0].InjectionIndex);
        Assert.NotNull(review.Fingerprint);
        Assert.Equal(expected == ReviewStatus.LowConfidence, review.Reason.Contains("The code reads alive (local 0), count (local 2, field held).", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(500)]
    public async Task The_index_of_code_that_replaces_the_whole_method_is_not_judged(int index)
    {
        var store = Store((Assembly, Game(_run)));

        Assert.Equal(ReviewStatus.Unchanged, Assert.Single((await Review(Project(Manifest(Assembly, [WholeMethod(store, index)])), store)).Hooks).Status);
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
