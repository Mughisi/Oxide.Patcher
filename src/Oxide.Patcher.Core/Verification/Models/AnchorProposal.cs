using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// One position <see cref="Reanchorer"/> proposes for a hook in a changed method body.
/// </summary>
/// <param name="InjectionIndex">The proposed injection index, counted the way the hook's own index is counted; always inside the body.</param>
/// <param name="Confidence">
/// How sure the proposal is, 0 to 1 (<see cref="AnchorScoring.Confidence"/>): 1.0 only for a context identical to the stored one at exactly one position.
/// </param>
/// <param name="Reason">Why, in words: how much of the stored context matches, how far the index moved, and whether other positions match as well.</param>
/// <param name="Match">How much of the stored context matches at this position, 0 to 1, before ambiguity is taken into account.</param>
/// <param name="EqualMatches">How many positions of the body match exactly as well as this one; more than 1 means the proposal is ambiguous.</param>
public sealed record AnchorProposal(int InjectionIndex, double Confidence, string Reason, double Match = 0, int EqualMatches = 1);
