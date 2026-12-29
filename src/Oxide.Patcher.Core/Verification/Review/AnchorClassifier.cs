using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Turns the ranked proposals of one hook into a review status. A hook is only accepted at a position that clearly beats every other.
/// </summary>
/// <remarks>
/// In order: no proposal is NotFound; a tie, or a lead over the runner-up below <see cref="AnchorScoring.MinimumMargin"/>, is Ambiguous; a confidence below
/// the accept threshold is LowConfidence; so is a move while the stored index still matches at least <see cref="AnchorScoring.StoredIndexMatch"/>, or a move to
/// a position matching no more than <c>1 - </c><see cref="AnchorScoring.MinimumMargin"/> (it may be a look-alike); otherwise Confirmed or Moved.
/// </remarks>
internal static class AnchorClassifier
{
    /// <summary>
    /// Classifies <paramref name="proposals"/> (ranked by match, best first, the stored index among them when it still matches) for a hook stored at <paramref name="stored"/>.
    /// </summary>
    /// <param name="proposals">The proposals of <see cref="Reanchorer"/>.</param>
    /// <param name="stored">The stored injection index.</param>
    /// <param name="acceptThreshold">The lowest confidence accepted.</param>
    /// <returns>The status and its reason.</returns>
    public static (ReviewStatus Status, string Reason) Classify(ImmutableArray<AnchorProposal> proposals, int stored, double acceptThreshold)
    {
        if (proposals.IsDefaultOrEmpty)
        {
            return (ReviewStatus.NotFound, "No position of the new body matches the stored context well enough; a person picks the new index.");
        }

        var top = proposals[0];
        if (top.EqualMatches > 1)
        {
            return (ReviewStatus.Ambiguous, $"Several positions match equally: {top.Reason}. A person picks one.");
        }

        if (proposals.Length > 1 && !AnchorScoring.HasMargin(top.Match, proposals[1].Match))
        {
            var close = proposals.Where(p => !AnchorScoring.HasMargin(top.Match, p.Match)).Select(p => $"{Text(p.InjectionIndex)} ({Percent(p.Match)})");

            return (ReviewStatus.Ambiguous, $"Positions {string.Join(", ", close)} match within {Percent(AnchorScoring.MinimumMargin)} of each other: {top.Reason}. A person picks one.");
        }

        if (top.Confidence < acceptThreshold)
        {
            return (ReviewStatus.LowConfidence, $"Best position below the accept threshold: {top.Reason}.");
        }

        if (top.InjectionIndex != stored && proposals.FirstOrDefault(p => p.InjectionIndex == stored) is { } atStored &&
            atStored.Match >= AnchorScoring.StoredIndexMatch - AnchorScoring.TieTolerance)
        {
            return (ReviewStatus.LowConfidence, $"The stored index {Text(stored)} still matches {Percent(atStored.Match)} of the context, so a move is not accepted without a person: {top.Reason}.");
        }

        if (top.InjectionIndex != stored && top.Match <= 1 - AnchorScoring.MinimumMargin + AnchorScoring.TieTolerance)
        {
            return (ReviewStatus.LowConfidence, $"The best position matches only {Percent(top.Match)} of the context, which a look-alike of the anchor may match too: {top.Reason}.");
        }

        return top.InjectionIndex == stored
            ? (ReviewStatus.Confirmed, $"Still at the stored index: {top.Reason}.")
            : (ReviewStatus.Moved, $"Moved from {Text(stored)} to {Text(top.InjectionIndex)}: {top.Reason}.");
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Percent(double value) => (value * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
}
