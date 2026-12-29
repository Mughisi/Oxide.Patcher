using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// What <see cref="GameUpdateReview"/> does with an assembly whose <c>X_Original.dll</c> may be stale: <c>X.dll</c> has no Oxide calls but differs from
/// it (<see cref="DiagnosticCodes.OriginalMayBeStale"/>), which is what a game update leaves behind (the new vanilla <c>X.dll</c> beside the old pristine copy).
/// </summary>
public enum StaleOriginalPolicy
{
    /// <summary>
    /// The default: the assembly is not reviewed (<see cref="DiagnosticCodes.ReviewRefusedStaleOriginal"/>), because every hook would be compared with the old build.
    /// </summary>
    Refuse,

    /// <summary>
    /// The caller confirms <c>X.dll</c> is the new game build: hooks are reviewed against <c>X.dll</c>, and <c>X_Original.dll</c> is read as the old build, so
    /// a hook without a stored context fingerprint gets one from the old body (when that body still has the hook's stored hash). Nothing is written: the
    /// report lists the assembly in <see cref="ReviewReport.StaleOriginals"/> and the caller replaces the pristine copy before patching.
    /// </summary>
    CompareWithCurrentAssembly,
}
