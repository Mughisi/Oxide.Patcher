using System.Collections.Immutable;
using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Finds where a hook's injection point went in a changed body by matching its stored context fingerprint (<see cref="ContextFingerprint"/>)
/// at every position, and returns the best positions as ranked proposals.
/// </summary>
/// <remarks>
/// <para>
/// Positions below <see cref="AnchorScoring.MinimumMatch"/> are dropped. The rest are ranked by match, then distance from the stored index, then index; the
/// first <see cref="MaxProposals"/> are returned, plus the stored index when it still matches but ranks lower. Equally good positions share their
/// confidence (<see cref="AnchorScoring.Confidence"/>).
/// </para>
/// <para>
/// The index space is the body given. A legacy hook after other hooks of its method counts the body they changed, so it needs
/// <see cref="Propose(HookDefinition, AnchorBody, CancellationToken)"/> with the woven body.
/// </para>
/// </remarks>
public sealed class Reanchorer : IReanchorer
{
    /// <summary>
    /// The most proposals returned for one hook.
    /// </summary>
    public const int MaxProposals = 5;

    /// <summary>
    /// Proposes indexes for <paramref name="hook"/> in the body of <paramref name="newMethod"/> as it is.
    /// </summary>
    /// <param name="hook">The hook with its stored context fingerprint.</param>
    /// <param name="newMethod">The method in the new build.</param>
    /// <param name="ct">Cancels the search between candidate positions.</param>
    /// <returns>The proposals, best first; empty when nothing matches well enough or the hook has no usable fingerprint or no injection index.</returns>
    /// <remarks>
    /// Not for an <see cref="IndexBase.Modified"/> hook that follows other hooks of its method, whose index counts the body they changed:
    /// use <see cref="Propose(HookDefinition, AnchorBody, CancellationToken)"/> with the replayed body.
    /// </remarks>
    public ImmutableArray<AnchorProposal> Propose(HookDefinition hook, MethodDefinition newMethod, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newMethod);

        return Propose(hook, AnchorBody.Of(newMethod), ct);
    }

    /// <inheritdoc />
    public ImmutableArray<AnchorProposal> Propose(HookDefinition hook, AnchorBody body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(body);

        if (!HookAnchors.TryGet(hook, out var stored, out _, out _) || !ContextFingerprint.TryParse(hook.ContextFingerprint, out var window))
        {
            return [];
        }

        var tokens = body.Tokens;
        var limit = Math.Min(tokens.Length, HookAnchors.IndexLimit(hook, tokens.Length));
        var scored = new List<(int Index, double Match)>();
        for (var position = 0; position < limit; position++)
        {
            ct.ThrowIfCancellationRequested();

            var match = AnchorScoring.Match(window, tokens, position);
            if (match >= AnchorScoring.MinimumMatch)
            {
                scored.Add((position, match));
            }
        }

        var equal = scored.GroupBy(s => AnchorScoring.TieKey(s.Match)).ToDictionary(g => g.Key, g => g.Count());
        var ranked = scored
            .OrderByDescending(s => AnchorScoring.TieKey(s.Match))
            .ThenBy(s => Math.Abs(s.Index - stored))
            .ThenBy(s => s.Index)
            .ToList();
        var proposals = ranked.Take(MaxProposals).ToList();
        if (!proposals.Exists(s => s.Index == stored) && ranked.FindIndex(s => s.Index == stored) is var at and >= 0)
        {
            proposals.Add(ranked[at]); // the classification must see a stored index that still matches (it never accepts a move away from one)
        }

        return [.. proposals.Select(s => Proposal(s.Index, s.Match, equal[AnchorScoring.TieKey(s.Match)], stored))];
    }

    private static AnchorProposal Proposal(int index, double match, int equalMatches, int stored) =>
        new(index, AnchorScoring.Confidence(match, equalMatches), Reason(index, match, equalMatches, stored), match, equalMatches);

    private static string Reason(int index, double match, int equalMatches, int stored)
    {
        var context = match >= 1.0 ? "identical context" : $"{(match * 100).ToString("0", CultureInfo.InvariantCulture)}% of the context matches";
        var where = index == stored ? "at the stored index" : $"moved by {(index - stored).ToString("+0;-0", CultureInfo.InvariantCulture)}";
        var ambiguity = equalMatches > 1 ? $"; ambiguous: {equalMatches.ToString(CultureInfo.InvariantCulture)} positions match equally" : string.Empty;

        return $"{context}, {where} (index {index.ToString(CultureInfo.InvariantCulture)}){ambiguity}";
    }
}
