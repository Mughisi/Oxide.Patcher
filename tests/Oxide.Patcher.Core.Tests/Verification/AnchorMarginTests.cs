using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Verification.ReanchorFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// A hook is never moved silently to a look-alike. At stamp time the window is widened until it is distinct in its own body; at review time a proposal is accepted
/// only with a margin over the runner-up and over a stored index that still matches.
/// </summary>
public sealed class AnchorMarginTests
{
    private const string _before = "A(); B(); C(); Anchor(); D(); E(); F();";

    private static AnchorProposal At(int index, double match) => new(index, AnchorScoring.Confidence(match, 1), "test", match, 1);

    private static ReviewStatus Classify(int stored, params AnchorProposal[] proposals) =>
        AnchorClassifier.Classify([.. proposals], stored, 0.9).Status;

    [Fact]
    public void A_unique_top_within_the_margin_of_the_runner_up_is_ambiguous_even_at_the_stored_index()
    {
        Assert.Equal(ReviewStatus.Ambiguous, Classify(10, At(10, 0.95), At(20, 0.9)));
    }

    [Fact]
    public void A_near_copy_that_beats_the_true_spot_by_less_than_the_margin_is_ambiguous()
    {
        var status = AnchorClassifier.Classify([At(30, 0.97), At(10, 0.9)], 10, 0.9);

        Assert.Equal(ReviewStatus.Ambiguous, status.Status);
        Assert.Contains("30", status.Reason, StringComparison.Ordinal);
        Assert.Contains("10", status.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_move_while_the_stored_index_still_matches_well_is_low_confidence_not_moved()
    {
        Assert.Equal(ReviewStatus.LowConfidence, Classify(10, At(30, 1.0), At(10, 0.8)));
    }

    [Fact]
    public void A_clear_winner_is_moved_or_confirmed()
    {
        Assert.Equal(ReviewStatus.Moved, Classify(10, At(12, 1.0), At(40, 0.85)));
        Assert.Equal(ReviewStatus.Moved, Classify(10, At(12, 1.0), At(10, 0.76))); // a plain shift leaves the old position at 0.67-0.76 (StoredIndexMatch remarks)
        Assert.Equal(ReviewStatus.LowConfidence, Classify(10, At(12, 1.0), At(10, AnchorScoring.StoredIndexMatch)));
        Assert.Equal(ReviewStatus.Confirmed, Classify(10, At(10, 1.0), At(40, 0.9)));
        Assert.Equal(ReviewStatus.Moved, Classify(10, At(12, 0.95)));
        Assert.Equal(0.1, AnchorScoring.MinimumMargin);
    }

    [Fact]
    public void A_move_to_a_position_matching_exactly_at_the_look_alike_boundary_is_not_accepted()
    {
        // Stamping calls a window distinct when every other position matches at most 1 - MinimumMargin (0.9); a position elsewhere matching exactly
        // that much may be such a look-alike, so it must not also be accepted as the hook's new place.
        var boundary = 1 - AnchorScoring.MinimumMargin;

        Assert.Equal(ReviewStatus.LowConfidence, Classify(10, At(12, boundary)));
        Assert.Equal(ReviewStatus.LowConfidence, AnchorClassifier.Classify([At(12, boundary)], 10, boundary).Status);
        Assert.Equal(ReviewStatus.Moved, Classify(10, At(12, boundary + 0.01)));
        Assert.Equal(ReviewStatus.Confirmed, Classify(10, At(10, boundary))); // the stored index itself is no look-alike
    }

    [Theory]
    [InlineData(0.89)]
    [InlineData(0.5)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    public async Task An_accept_threshold_that_would_accept_a_look_alike_or_nothing_is_refused(double threshold)
    {
        var review = new GameUpdateReview();
        var project = new Oxide.Patcher.Layers.LayerMerger().Merge(new Oxide.Patcher.Models.Project("P", string.Empty, null, []));

        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            review.ReviewAsync(project, new Oxide.Patcher.Assemblies.InMemoryAssemblyStore(), new ReviewOptions(AcceptThreshold: threshold), null, TestContext.Current.CancellationToken));
        Assert.Contains("AcceptThreshold", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_lowest_accept_threshold_is_the_look_alike_boundary()
    {
        var project = new Oxide.Patcher.Layers.LayerMerger().Merge(new Oxide.Patcher.Models.Project("P", string.Empty, null, []));

        var report = await new GameUpdateReview().ReviewAsync(
            project, new Oxide.Patcher.Assemblies.InMemoryAssemblyStore(), new ReviewOptions(AcceptThreshold: 1 - AnchorScoring.MinimumMargin), null, TestContext.Current.CancellationToken);

        Assert.Empty(report.Hooks);
    }

    [Fact]
    public void A_window_that_is_unique_in_its_body_keeps_the_standard_width()
    {
        var old = Method(Game(_before));

        Assert.StartsWith("ctx1;3;1;3;", ContextFingerprint.ComputeDistinct(AnchorBody.Of(old), IndexOfCall(old, "Anchor")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_window_that_repeats_in_its_body_is_widened_until_every_other_position_is_clearly_worse()
    {
        var old = Method(Game(_before + " " + _before));
        var body = AnchorBody.Of(old);
        var second = IndexOfCall(old, "Anchor", 1);

        var fingerprint = ContextFingerprint.ComputeDistinct(body, second);

        Assert.True(ContextFingerprint.TryParse(fingerprint, out var window));
        Assert.True(window.Before.Length > ContextFingerprint.WindowBefore);
        Assert.Equal(window.Before.Length, window.After.Length);
        for (var p = 0; p < body.Instructions.Count; p++)
        {
            if (p != second)
            {
                Assert.True(AnchorScoring.HasMargin(1.0, AnchorScoring.Match(window, body.Tokens, p)), $"position {p}");
            }
        }
    }

    [Fact]
    public void Widening_stops_at_the_cap_when_the_body_repeats_further_than_that()
    {
        var old = Method(Game(string.Concat(Enumerable.Repeat("A(); ", 80))));
        var middle = IndexOfCall(old, "A", 40);

        var fingerprint = ContextFingerprint.ComputeDistinct(AnchorBody.Of(old), middle);

        var max = ContextFingerprint.MaxWindow.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith($"ctx1;{max};1;{max};", fingerprint, StringComparison.Ordinal);
    }

    [Fact]
    public void The_stored_index_is_proposed_whenever_it_still_matches_even_beyond_the_top_proposals()
    {
        var old = Method(Game(_before));
        var hook = HookAt(old, IndexOfCall(old, "Anchor"));
        var updated = Method(Game("X(); " + string.Concat(Enumerable.Repeat(_before + " ", 6))));

        var proposals = new Reanchorer().Propose(hook, updated, TestContext.Current.CancellationToken);

        Assert.Equal(Reanchorer.MaxProposals + 1, proposals.Length);
        Assert.Equal(hook.InjectionIndex, proposals[^1].InjectionIndex);
    }

    [Fact]
    public void Ties_are_found_with_a_tolerance_not_exact_double_equality()
    {
        Assert.Equal(AnchorScoring.TieKey(0.1 + 0.2), AnchorScoring.TieKey(0.3));
        Assert.NotEqual(AnchorScoring.TieKey(0.3), AnchorScoring.TieKey(0.3001));
    }

    [Fact]
    public void A_generic_method_imported_by_the_weaver_gives_the_same_token_as_the_one_read_from_metadata()
    {
        // Read from metadata, the reference's generic parameter is "!!0"; imported (as a Modify hook's operand is), it is "T". Same method, same token.
        var method = Method(Game("var empty = System.Array.Empty<int>(); Anchor();"));
        var call = method.Body.Instructions.First(i => i.Operand is GenericInstanceMethod { Name: "Empty" });
        var read = ContextTokens.Of(AnchorBody.Of(method))[method.Body.Instructions.IndexOf(call)];
        var readName = ((MethodReference)call.Operand).FullName;

        call.Operand = method.Module.ImportReference(typeof(Array).GetMethod(nameof(Array.Empty))!.MakeGenericMethod(typeof(int)));
        var imported = ContextTokens.Of(AnchorBody.Of(method))[method.Body.Instructions.IndexOf(call)];

        Assert.NotEqual(readName, ((MethodReference)call.Operand).FullName); // "!!0[] System.Array::Empty<System.Int32>()" against "T[] ..."
        Assert.Equal(read, imported);
    }

    [Fact]
    public void Classify_handles_no_proposals()
    {
        Assert.Equal(ReviewStatus.NotFound, AnchorClassifier.Classify(ImmutableArray<AnchorProposal>.Empty, 3, 0.9).Status);
    }
}
