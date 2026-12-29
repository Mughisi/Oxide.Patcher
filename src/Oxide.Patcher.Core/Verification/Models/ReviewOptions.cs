using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The options of <see cref="GameUpdateReview.ReviewAsync"/>.
/// </summary>
/// <param name="StaleOriginal">What to do with an assembly whose pristine copy may be stale.</param>
/// <param name="AcceptThreshold">
/// The confidence from which a unique proposal counts as <see cref="ReviewStatus.Confirmed"/> or <see cref="ReviewStatus.Moved"/> rather than
/// <see cref="ReviewStatus.LowConfidence"/>.
/// </param>
public sealed record ReviewOptions(StaleOriginalPolicy StaleOriginal = StaleOriginalPolicy.Refuse, double AcceptThreshold = 0.9);
