using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// How well a stored context window matches a position of a body, and how confident a proposal is. The tunable numbers are here.
/// </summary>
/// <remarks>
/// <para>
/// Anchor slots are compared in place, weight <see cref="AnchorWeight"/> each. The slots before and after are compared as sequences going outward from
/// the anchor, weights 2, 1.5, 1, with an alignment that may skip up to <see cref="Slack"/> new instructions; a slot matched at another distance than stored
/// counts <see cref="ShiftFactor"/> of its weight. A token equals another (1), has the same opcode with another operand (<see cref="PartialCredit"/>),
/// or differs (0). The match is the score divided by that of a perfect match.
/// </para>
/// </remarks>
internal static class AnchorScoring
{
    /// <summary>
    /// Weight of each anchor slot.
    /// </summary>
    public const double AnchorWeight = 3;

    /// <summary>
    /// Credit for a token with the same opcode but another operand.
    /// </summary>
    public const double PartialCredit = 0.25;

    /// <summary>
    /// Factor for a context token found at another distance from the anchor than stored.
    /// </summary>
    public const double ShiftFactor = 0.75;

    /// <summary>
    /// How many instructions beyond the stored window length each side may look at.
    /// </summary>
    public const int Slack = 3;

    /// <summary>
    /// The lowest match a position needs to be proposed at all.
    /// </summary>
    public const double MinimumMatch = 0.6;

    /// <summary>
    /// How much better than the runner-up the best position must match to be accepted (Confirmed or Moved); closer than that, the hook is Ambiguous. Also
    /// what the stamper requires of every other position of the stamped body (<see cref="ContextFingerprint.ComputeDistinct"/>).
    /// </summary>
    public const double MinimumMargin = 0.1;

    /// <summary>
    /// A stored index that still matches at least this well blocks a move: the hook is LowConfidence, never silently Moved away from a place that still fits.
    /// </summary>
    public const double StoredIndexMatch = 0.8;

    /// <summary>
    /// Matches closer than this count as equal (a tie): scores are sums of fractional weights, so equal windows may differ in the last bits.
    /// </summary>
    public const double TieTolerance = 1e-9;

    /// <summary>
    /// The key under which matches within <see cref="TieTolerance"/> of each other group as a tie.
    /// </summary>
    /// <param name="match">A match, 0 to 1.</param>
    /// <returns>The tie key.</returns>
    public static long TieKey(double match) => (long)Math.Round(match / TieTolerance, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Whether <paramref name="better"/> beats <paramref name="worse"/> by at least <see cref="MinimumMargin"/> (within <see cref="TieTolerance"/>).
    /// </summary>
    /// <param name="better">The higher match.</param>
    /// <param name="worse">The lower match.</param>
    /// <returns>True when the difference is a clear one.</returns>
    public static bool HasMargin(double better, double worse) => better - worse >= MinimumMargin - TieTolerance;

    /// <summary>
    /// The confidence of a proposal: its match divided by the number of positions that match exactly as well, so 1.0 only for an identical window at one position.
    /// </summary>
    /// <param name="match">The match of the position, 0 to 1.</param>
    /// <param name="equalMatches">How many positions have that same match (at least 1).</param>
    /// <returns>The confidence, 0 to 1.</returns>
    public static double Confidence(double match, int equalMatches) => match / Math.Max(1, equalMatches);

    /// <summary>
    /// How well <paramref name="window"/> matches at <paramref name="position"/> of <paramref name="tokens"/>, 0 to 1.
    /// </summary>
    public static double Match(ContextWindow window, string[] tokens, int position)
    {
        double score = 0;
        double best = 0;
        for (var j = 0; j < window.Anchor.Length; j++)
        {
            var at = position + j;
            score += AnchorWeight * Similarity(window.Anchor[j], at < tokens.Length ? tokens[at] : ContextTokens.End);
            best += AnchorWeight;
        }

        var (beforeScore, beforeBest) = Side(window.Before, i => position - 1 - i >= 0 ? tokens[position - 1 - i] : ContextTokens.Start);
        var afterStart = position + window.Anchor.Length;
        var (afterScore, afterBest) = Side(window.After, i => afterStart + i < tokens.Length ? tokens[afterStart + i] : ContextTokens.End);
        score += beforeScore + afterScore;
        best += beforeBest + afterBest;

        return best <= 0 || score >= best ? 1.0 : score / best;
    }

    /// <summary>
    /// 1 for equal tokens, <see cref="PartialCredit"/> for the same opcode with another operand, 0 otherwise (a boundary marker only equals itself).
    /// </summary>
    public static double Similarity(string stored, string current)
    {
        if (string.Equals(stored, current, StringComparison.Ordinal))
        {
            return 1;
        }

        if (stored is ContextTokens.Start or ContextTokens.End || current is ContextTokens.Start or ContextTokens.End)
        {
            return 0;
        }

        return ContextTokens.OpCodeOf(stored).SequenceEqual(ContextTokens.OpCodeOf(current)) ? PartialCredit : 0;
    }

    private static double Weight(int distance) => distance switch
    {
        0 => 2,
        1 => 1.5,
        _ => 1,
    };

    /// <summary>
    /// Best monotone alignment of the stored side (nearest first) with the current side, and the score of a perfect match.
    /// </summary>
    private static (double Score, double Best) Side(System.Collections.Immutable.ImmutableArray<string> stored, Func<int, string> current)
    {
        var length = stored.Length;
        if (length == 0)
        {
            return (0, 0);
        }

        var width = length + Slack;
        var tokens = new string[width];
        for (var m = 0; m < width; m++)
        {
            tokens[m] = current(m);
        }

        // dp[k, m]: best score aligning the first k stored slots within the first m current slots.
        var dp = new double[length + 1, width + 1];
        for (var k = 1; k <= length; k++)
        {
            for (var m = 1; m <= width; m++)
            {
                var pair = Weight(k - 1) * Similarity(stored[k - 1], tokens[m - 1]) * (k == m ? 1 : ShiftFactor);
                dp[k, m] = Math.Max(dp[k - 1, m - 1] + pair, Math.Max(dp[k - 1, m], dp[k, m - 1]));
            }
        }

        double best = 0;
        for (var k = 0; k < length; k++)
        {
            best += Weight(k);
        }

        return (dp[length, width], best);
    }
}
