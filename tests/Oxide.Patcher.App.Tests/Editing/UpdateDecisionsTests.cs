using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.App.Editing;

public sealed class UpdateDecisionsTests
{
    private const string _assembly = "Assembly-CSharp.dll";

    private const string _oldHash = "old=";

    private const string _newHash = "new=";

    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single"]);

    private static readonly MethodCandidate _candidate = new("BaseEntity", new MethodSignature(MethodExposure.Private, "System.Void", "TakeDamage", ["System.Single"]), 0.8);

    private static HookId SimpleId => IdOf("Simple");

    private static HookId ModifyId => IdOf("Modify");

    private static HookId InitId => IdOf("Init");

    private static HookId IdOf(string name) => HookId.From(_assembly, "BasePlayer", _hurt, name);

    private static SimpleHook Simple(string name = "Simple") =>
        new(IdOf(name), name, name, null, "Player", _assembly, "BasePlayer", _hurt, _oldHash, false, null, null, 0, "old context") { InjectionIndex = 4 };

    private static ModifyHook Modify() =>
        new(ModifyId, "Modify", "Modify", null, "Player", _assembly, "BasePlayer", _hurt, _oldHash, false, null, null, 1, "old context")
        {
            InjectionIndex = 7,
            RemoveCount = 2,
            Instructions = [],
        };

    private static InitOxideHook Init() =>
        new(InitId, "Init", "Init", null, null, _assembly, "BasePlayer", _hurt, _oldHash, false, null, null, 2, "old context") { InjectionIndex = 1 };

    private static Layer Layer(bool readOnly, params HookDefinition[] hooks) =>
        new("layer", readOnly ? LayerRole.Base : LayerRole.Custom, readOnly, null, [new Manifest(_assembly, [.. hooks], [], [])]);

    private static Project Project(bool readOnly, params HookDefinition[] hooks) => new("Test", "target", null, [Layer(readOnly, hooks)]);

    private static Project Standard() => Project(false, Simple(), Modify(), Init());

    private static HookDefinition Find(Project project, HookId id) => HookEdits.Find(project, id)!.Value.Hook;

    // A review of a hook as it is in the project, with its top proposal first.
    private static HookReview Review(Project project, HookId id, ReviewStatus status = ReviewStatus.Moved, params int[] proposals)
    {
        var hook = Find(project, id);

        return new HookReview(id, hook.Name, hook.AssemblyName, status, "why", HookEdits.PlaceOf(hook)?.Index,
            [.. proposals.Select(static index => new AnchorProposal(index, 0.95, "match"))], [], _newHash, proposals.Length > 0 ? "new context" : null);
    }

    private static ReviewReport Report(params HookReview[] reviews) => new([.. reviews], [], []);

    // A decision about one hook, in a report that holds only its review.
    private static Project Accept(Project project, HookReview review, int index) => UpdateDecisions.Accept(project, Report(review), review, index);

    private static bool CanAccept(Project project, HookReview review) => UpdateDecisions.CanAccept(project, Report(review), review);

    // A hook that is applied after "Simple", on the same method.
    private static SimpleHook Later() => Simple("Later") with { Order = 3, InjectionIndex = 6 };

    private static SimpleHook OnAnotherMethod(SimpleHook hook) => hook with { Signature = _hurt with { Name = "Heal" } };

    [Theory]
    [InlineData(ReviewStatus.Confirmed)]
    [InlineData(ReviewStatus.Moved)]
    [InlineData(ReviewStatus.LowConfidence)]
    [InlineData(ReviewStatus.Ambiguous)]
    [InlineData(ReviewStatus.NotFound)]
    [InlineData(ReviewStatus.NoFingerprint)]
    [InlineData(ReviewStatus.MethodMissing)]
    [InlineData(ReviewStatus.BaseUnresolved)]
    public void FlagUnresolved_flags_a_hook_that_no_longer_matches(ReviewStatus status)
    {
        var project = Standard();

        var result = UpdateDecisions.FlagUnresolved(project, Report(Review(project, SimpleId, status, 5)));

        Assert.Equal(Simple() with { Flagged = true, FlagReason = "Game update: why" }, Find(result, SimpleId));
        Assert.Equal(Modify(), Find(result, ModifyId));
    }

    [Theory]
    [InlineData(ReviewStatus.Unchanged)]
    [InlineData(ReviewStatus.NotApplicable)]
    [InlineData(ReviewStatus.NotReviewed)]
    public void FlagUnresolved_leaves_a_hook_with_nothing_to_decide(ReviewStatus status)
    {
        var project = Standard();

        Assert.Same(project, UpdateDecisions.FlagUnresolved(project, Report(Review(project, SimpleId, status))));
    }

    [Fact]
    public void A_hook_flagged_by_the_user_keeps_its_reason()
    {
        var project = HookEdits.SetFlag(Standard(), SimpleId, true, "mine");

        Assert.Same(project, UpdateDecisions.FlagUnresolved(project, Report(Review(project, SimpleId))));
    }

    [Fact]
    public void Accept_stores_the_top_proposal_with_its_hash_and_context_and_clears_the_flag()
    {
        var project = HookEdits.SetFlag(Standard(), SimpleId, true, "Game update: why");

        var result = Accept(project, Review(project, SimpleId, ReviewStatus.Moved, 9, 12), 9);

        Assert.Equal(Simple() with { InjectionIndex = 9, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, SimpleId));
    }

    [Fact]
    public void Accept_of_another_index_than_the_top_proposal_stores_no_context()
    {
        var project = Standard();
        var review = Review(project, SimpleId, ReviewStatus.Ambiguous, 9, 12);

        var other = Accept(project, review, 12);
        var kept = Accept(project, review, review.StoredIndex!.Value);

        Assert.Equal(Simple() with { InjectionIndex = 12, MsilHash = _newHash, ContextFingerprint = null }, Find(other, SimpleId));
        Assert.Equal(Simple() with { MsilHash = _newHash, ContextFingerprint = null }, Find(kept, SimpleId));
    }

    [Fact]
    public void Accept_keeps_the_current_position_when_nothing_is_proposed()
    {
        var project = Standard();

        var result = Accept(project, Review(project, SimpleId, ReviewStatus.NotFound), 4);

        Assert.Equal(Simple() with { MsilHash = _newHash, ContextFingerprint = null }, Find(result, SimpleId));
    }

    [Fact]
    public void Accept_moves_a_hook_of_every_kind_with_an_index()
    {
        var project = Standard();

        var result = Accept(project, Review(project, ModifyId, ReviewStatus.Moved, 8), 8);
        result = Accept(result, Review(result, InitId, ReviewStatus.Moved, 3), 3);

        Assert.Equal(Modify() with { InjectionIndex = 8, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, ModifyId));
        Assert.Equal(Init() with { InjectionIndex = 3, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, InitId));
    }

    [Fact]
    public void Accept_of_what_the_hook_already_has_changes_nothing()
    {
        var project = Project(false, Simple() with { MsilHash = _newHash, ContextFingerprint = "new context" });

        Assert.Same(project, Accept(project, Review(project, SimpleId, ReviewStatus.Confirmed, 4), 4));
    }

    [Fact]
    public void Accept_of_a_review_that_cannot_be_accepted_changes_nothing()
    {
        var project = Standard();

        Assert.Same(project, Accept(project, Review(project, SimpleId, ReviewStatus.BaseUnresolved, 9), 9));
        Assert.Same(project, Accept(project, Review(project, SimpleId, ReviewStatus.Moved, 9) with { CurrentHash = null }, 9));
    }

    [Fact]
    public void Accept_refuses_an_index_the_hook_does_not_fit()
    {
        var project = Standard();
        var review = Review(project, SimpleId, ReviewStatus.Moved, 9, 12) with { Misfits = [new IndexMisfit(4, "outside"), new IndexMisfit(12, "outside")] };

        Assert.Same(project, Accept(project, review, 4));
        Assert.Same(project, Accept(project, review, 12));
        Assert.Equal(9, ((SimpleHook)Find(Accept(project, review, 9), SimpleId)).InjectionIndex);
    }

    [Fact]
    public void AcceptConfident_leaves_a_hook_that_does_not_fit_its_top_proposal()
    {
        var project = Standard();

        var review = Review(project, SimpleId, ReviewStatus.Moved, 9) with { Misfits = [new IndexMisfit(9, "outside")] };

        Assert.Same(project, UpdateDecisions.AcceptConfident(project, Report(review)));
    }

    [Fact]
    public void A_hook_that_cannot_be_applied_is_flagged()
    {
        var project = Standard();

        var result = UpdateDecisions.FlagUnresolved(project, Report(Review(project, SimpleId, ReviewStatus.CannotApply)));

        Assert.True(Find(result, SimpleId).Flagged);
    }

    [Fact]
    public void Retarget_keeps_the_context_and_hash()
    {
        var project = HookEdits.SetFlag(Standard(), SimpleId, true, "Game update: why");

        var result = UpdateDecisions.Retarget(project, Review(project, SimpleId, ReviewStatus.MethodMissing), _candidate);

        Assert.Equal(
            Simple() with { TypeName = _candidate.TypeName, Signature = _candidate.Signature, Flagged = true, FlagReason = "Game update: why" },
            Find(result, SimpleId));
    }

    [Fact]
    public void Retarget_to_the_method_the_hook_is_on_changes_nothing()
    {
        var project = Standard();
        var same = new MethodCandidate("BasePlayer", _hurt, 1);

        Assert.Same(project, UpdateDecisions.Retarget(project, Review(project, SimpleId, ReviewStatus.MethodMissing), same));
    }

    [Fact]
    public void Retarget_flags_the_later_hooks_of_the_method_that_count_the_instructions_of_earlier_ones()
    {
        // "Simple" is applied first; the others are on the method it is moved to.
        var later = OnCandidate(Later());
        var original = OnCandidate(Simple("Original")) with { Order = 4, IndexBase = IndexBase.Original };
        var mine = OnCandidate(Simple("Mine")) with { Order = 5, Flagged = true, FlagReason = "mine" };
        var elsewhere = Simple("Elsewhere") with { Order = 6 };
        var last = OnCandidate(Simple("Last")) with { Order = 7 };
        var project = Project(false, Simple(), later, original, mine, elsewhere, last);

        var result = UpdateDecisions.Retarget(project, Review(project, SimpleId, ReviewStatus.MethodMissing), _candidate);

        const string reason = "Game update: a hook was re-targeted onto its method ahead of it, which can change where its index points";
        Assert.Equal(later with { Flagged = true, FlagReason = reason }, Find(result, later.Id));
        Assert.Equal(last with { Flagged = true, FlagReason = reason }, Find(result, last.Id));
        Assert.Equal(original, Find(result, original.Id));
        Assert.Equal(mine, Find(result, mine.Id));
        Assert.Equal(elsewhere, Find(result, elsewhere.Id));
        Assert.False(Find(result, SimpleId).Flagged);
    }

    [Fact]
    public void Retarget_leaves_the_hooks_that_are_applied_before_the_moved_one()
    {
        var earlier = OnCandidate(Simple("Earlier"));
        var moved = Later();
        var project = Project(false, earlier, moved);

        var result = UpdateDecisions.Retarget(project, Review(project, moved.Id, ReviewStatus.MethodMissing), _candidate);

        Assert.Equal(earlier, Find(result, earlier.Id));
    }

    private static SimpleHook OnCandidate(SimpleHook hook) => hook with { TypeName = _candidate.TypeName, Signature = _candidate.Signature };

    [Fact]
    public void AcceptConfident_accepts_the_top_proposal_of_confirmed_and_moved_hooks_only()
    {
        var modify = Modify() with { Signature = _hurt with { Name = "Heal" } };
        var project = Project(false, Simple(), modify, OnAnotherMethod(Simple("Unsure")));
        var unsure = IdOf("Unsure");

        var result = UpdateDecisions.AcceptConfident(project, Report(
            Review(project, SimpleId, ReviewStatus.Confirmed, 4),
            Review(project, ModifyId, ReviewStatus.Moved, 8, 11),
            Review(project, unsure, ReviewStatus.LowConfidence, 9)));

        Assert.Equal(Simple() with { MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, SimpleId));
        Assert.Equal(modify with { InjectionIndex = 8, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, ModifyId));
        Assert.Equal(OnAnotherMethod(Simple("Unsure")), Find(result, unsure));
    }

    [Theory]
    [InlineData("mine")]
    [InlineData("game update: lower case")]
    [InlineData(null)]
    public void AcceptConfident_leaves_a_hook_the_user_flagged(string? reason)
    {
        var project = HookEdits.SetFlag(Standard(), SimpleId, true, reason);

        Assert.Same(project, UpdateDecisions.AcceptConfident(project, Report(Review(project, SimpleId, ReviewStatus.Moved, 9))));
    }

    [Fact]
    public void AcceptConfident_accepts_a_hook_the_update_flagged()
    {
        var project = Standard();
        var report = Report(Review(project, SimpleId, ReviewStatus.Moved, 9));

        var result = UpdateDecisions.AcceptConfident(UpdateDecisions.FlagUnresolved(project, report), report);

        Assert.Equal(Simple() with { InjectionIndex = 9, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, SimpleId));
    }

    [Fact]
    public void Accept_of_one_hook_clears_a_flag_the_user_set()
    {
        var project = HookEdits.SetFlag(Standard(), SimpleId, true, "mine");

        var result = Accept(project, Review(project, SimpleId, ReviewStatus.Moved, 9), 9);

        Assert.False(Find(result, SimpleId).Flagged);
        Assert.Null(Find(result, SimpleId).FlagReason);
    }

    [Theory]
    [InlineData(ReviewStatus.Confirmed, true)]
    [InlineData(ReviewStatus.Moved, true)]
    [InlineData(ReviewStatus.LowConfidence, true)]
    [InlineData(ReviewStatus.Ambiguous, true)]
    [InlineData(ReviewStatus.NotFound, true)]
    [InlineData(ReviewStatus.NoFingerprint, true)]
    [InlineData(ReviewStatus.BaseUnresolved, false)]
    [InlineData(ReviewStatus.MethodMissing, false)]
    [InlineData(ReviewStatus.NotReviewed, false)]
    [InlineData(ReviewStatus.NotApplicable, false)]
    [InlineData(ReviewStatus.Unchanged, false)]
    public void CanAccept_says_whether_there_is_a_position_to_accept(ReviewStatus status, bool expected)
    {
        var project = Standard();
        var review = Review(project, SimpleId, status);

        Assert.Equal(expected, CanAccept(project, review));
        Assert.False(CanAccept(project, review with { CurrentHash = null }));
    }

    [Theory]
    [InlineData(ReviewStatus.NotFound)]
    [InlineData(ReviewStatus.Moved)]
    [InlineData(ReviewStatus.Confirmed)]
    [InlineData(ReviewStatus.LowConfidence)]
    [InlineData(ReviewStatus.NotReviewed)]
    public void A_hook_behind_an_undecided_one_on_its_method_cannot_be_accepted(ReviewStatus earlier)
    {
        var project = Project(false, Simple(), Later());
        var review = Review(project, IdOf("Later"), ReviewStatus.Moved, 9);
        var report = Report(Review(project, SimpleId, earlier, 5), review);

        Assert.False(UpdateDecisions.CanAccept(project, report, review));
        Assert.Same(project, UpdateDecisions.Accept(project, report, review, 9));
        Assert.Same(project, UpdateDecisions.Accept(project, report, review, review.StoredIndex!.Value));
    }

    [Theory]
    [InlineData(ReviewStatus.Unchanged)]
    [InlineData(ReviewStatus.NotApplicable)]
    public void A_hook_behind_one_with_nothing_to_decide_can_be_accepted(ReviewStatus earlier)
    {
        var project = Project(false, Simple(), Later());
        var review = Review(project, IdOf("Later"), ReviewStatus.Moved, 9);
        var report = Report(Review(project, SimpleId, earlier), review);

        Assert.True(UpdateDecisions.CanAccept(project, report, review));
        Assert.Equal(9, ((SimpleHook)Find(UpdateDecisions.Accept(project, report, review, 9), IdOf("Later"))).InjectionIndex);
    }

    [Fact]
    public void A_hook_ahead_of_an_undecided_one_can_be_accepted()
    {
        var project = Project(false, Simple(), Later());
        var review = Review(project, SimpleId, ReviewStatus.Moved, 5);
        var report = Report(review, Review(project, IdOf("Later"), ReviewStatus.NotFound));

        Assert.True(UpdateDecisions.CanAccept(project, report, review));
    }

    [Fact]
    public void A_hook_that_counts_the_original_body_does_not_wait_for_earlier_ones()
    {
        var project = Project(false, Simple(), Later() with { IndexBase = IndexBase.Original });
        var review = Review(project, IdOf("Later"), ReviewStatus.Moved, 9);
        var report = Report(Review(project, SimpleId, ReviewStatus.NotFound), review);

        Assert.True(UpdateDecisions.CanAccept(project, report, review));
    }

    [Fact]
    public void An_undecided_hook_on_another_method_blocks_nothing()
    {
        var project = Project(false, OnAnotherMethod(Simple()), Later());
        var review = Review(project, IdOf("Later"), ReviewStatus.Moved, 9);
        var report = Report(Review(project, SimpleId, ReviewStatus.NotFound), review);

        Assert.True(UpdateDecisions.CanAccept(project, report, review));
    }

    [Fact]
    public void AcceptConfident_accepts_the_earlier_hook_and_leaves_the_one_behind_it_for_the_next_check()
    {
        var project = Project(false, Simple(), Later());
        var later = IdOf("Later");

        var result = UpdateDecisions.AcceptConfident(project,
            Report(Review(project, SimpleId, ReviewStatus.Moved, 5), Review(project, later, ReviewStatus.Moved, 9)));

        Assert.Equal(Simple() with { InjectionIndex = 5, MsilHash = _newHash, ContextFingerprint = "new context" }, Find(result, SimpleId));
        Assert.Equal(Later(), Find(result, later));
    }

    [Fact]
    public void A_decision_changes_only_the_top_layer_that_has_the_hook()
    {
        var top = Simple() with { Description = "override" };
        var project = new Project("Test", "target", null, [Layer(false, Simple()), Layer(false, top)]);

        var result = Accept(project, Review(project, SimpleId, ReviewStatus.Moved, 9), 9);

        Assert.Same(project.Layers[0], result.Layers[0]);
        Assert.Equal(top with { InjectionIndex = 9, MsilHash = _newHash, ContextFingerprint = "new context" }, Assert.Single(result.Layers[1].Manifests[0].Hooks));

        // A read-only top layer refuses, though the version under it could be written.
        var locked = project with { Layers = project.Layers.SetItem(1, Layer(true, top)) };
        AssertRefused(locked, Review(locked, SimpleId, ReviewStatus.Moved, 9));
    }

    [Fact]
    public void A_decision_for_a_hook_that_moved_since_the_check_changes_nothing()
    {
        var checkedProject = Standard();
        var review = Review(checkedProject, SimpleId, ReviewStatus.Moved, 9);

        var project = HookEdits.UpdateSimple(checkedProject, SimpleId, static hook => hook with { InjectionIndex = 6 });

        AssertRefused(project, review);
    }

    [Fact]
    public void A_decision_for_a_hook_in_a_read_only_layer_changes_nothing()
    {
        var project = Project(true, Simple());

        AssertRefused(project, Review(project, SimpleId, ReviewStatus.Moved, 9));
    }

    [Fact]
    public void A_decision_for_a_hook_that_is_gone_changes_nothing()
    {
        var checkedProject = Standard();
        var review = Review(checkedProject, SimpleId, ReviewStatus.Moved, 9);

        AssertRefused(HookEdits.RemoveHook(checkedProject, SimpleId), review);
        AssertRefused(checkedProject, review with { AssemblyName = "Other.dll" });
    }

    private static void AssertRefused(Project project, HookReview review)
    {
        Assert.Same(project, UpdateDecisions.FlagUnresolved(project, Report(review)));
        Assert.Same(project, Accept(project, review, 9));
        Assert.Same(project, UpdateDecisions.Retarget(project, review, _candidate));
        Assert.Same(project, UpdateDecisions.AcceptConfident(project, Report(review)));
        Assert.False(CanAccept(project, review));
    }
}
