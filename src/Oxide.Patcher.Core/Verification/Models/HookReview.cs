using System.Collections.Immutable;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The review of one hook. The review never changes a project: a caller that accepts a proposal stores the new index, <see cref="CurrentHash"/> and <see cref="Fingerprint"/> on the hook.
/// </summary>
/// <param name="Id">The hook's identity.</param>
/// <param name="Name">The hook's unique name.</param>
/// <param name="AssemblyName">The hook's assembly.</param>
/// <param name="Status">What the review found.</param>
/// <param name="Reason">The finding in words.</param>
/// <param name="StoredIndex">The hook's stored injection index; null for a hook kind without one.</param>
/// <param name="Proposals">The proposed indexes, best first (see <see cref="Reanchorer"/>); empty when there is nothing to propose.</param>
/// <param name="Candidates">Candidate methods when the method is gone (<see cref="ReviewStatus.MethodMissing"/>); empty otherwise.</param>
/// <param name="CurrentHash">The hash of the method body as it is now (<see cref="MethodHasher.Hash"/>); null when the method was not read.</param>
/// <param name="Fingerprint">
/// The context fingerprint at the top proposal in the new body; null when there is no proposal. Store it only together with the index the caller accepts
/// (the top proposal): it is also set for Ambiguous, LowConfidence and BaseUnresolved, where that position is not yet accepted, and if a person picks
/// another proposal the fingerprint must be computed again at that position.
/// </param>
public sealed record HookReview(
    HookId Id,
    string Name,
    string AssemblyName,
    ReviewStatus Status,
    string Reason,
    int? StoredIndex,
    ImmutableArray<AnchorProposal> Proposals,
    ImmutableArray<MethodCandidate> Candidates,
    string? CurrentHash,
    string? Fingerprint)
{
    /// <summary>
    /// The indexes among <see cref="StoredIndex"/> and those of <see cref="Proposals"/> that are, with what a Modify hook removes there, outside the body the hook
    /// counts; none of them is one to accept. Empty for an <see cref="ReviewStatus.Unchanged"/> hook. An index that counts the body as earlier hooks left it is not
    /// judged behind a hook that is flagged or was not replayed.
    /// </summary>
    public ImmutableArray<IndexMisfit> Misfits { get; init; } = [];
}
