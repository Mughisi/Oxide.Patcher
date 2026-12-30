namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// What the review found for one hook.
/// </summary>
public enum ReviewStatus
{
    /// <summary>
    /// The method's body still has the hook's stored hash, the hook is not flagged and its index is not outside the body it counts: nothing to review.
    /// </summary>
    Unchanged,

    /// <summary>
    /// The body changed (or the hook is flagged) but the stored context is found, unambiguously and confidently, at the stored index.
    /// </summary>
    Confirmed,

    /// <summary>
    /// The stored context is found, unambiguously and confidently, at another index: the top proposal is the new index.
    /// </summary>
    Moved,

    /// <summary>
    /// The best position is unique but below the accept threshold, or the method changed and the hook is C# code that replaces it or uses its locals: a person decides.
    /// </summary>
    LowConfidence,

    /// <summary>
    /// Several positions match the stored context equally well: a person decides; nothing is guessed.
    /// </summary>
    Ambiguous,

    /// <summary>
    /// No position of the new body matches the stored context well enough.
    /// </summary>
    NotFound,

    /// <summary>
    /// The body changed (or the hook is flagged) but the hook has no usable context fingerprint (a legacy hook that was never stamped), so nothing can be proposed.
    /// </summary>
    NoFingerprint,

    /// <summary>
    /// The hook's method (or type) is gone: see the candidates.
    /// </summary>
    MethodMissing,

    /// <summary>
    /// The hook builds on a base hook (a clone) whose review did not end in a confident position, so it cannot be accepted before its base.
    /// </summary>
    BaseUnresolved,

    /// <summary>
    /// The method's body still has the hook's stored hash, but its stored index, or what a Modify hook removes from there, is outside the body the hook counts.
    /// </summary>
    CannotApply,

    /// <summary>
    /// The hook kind has no injection index, so there is nothing to re-anchor.
    /// </summary>
    NotApplicable,

    /// <summary>
    /// The hook was not reviewed: its assembly was refused, could not be read, or its method body could not be read (see the diagnostics).
    /// </summary>
    NotReviewed,
}
