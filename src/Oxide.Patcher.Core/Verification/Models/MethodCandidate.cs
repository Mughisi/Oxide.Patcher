using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// A method <see cref="CandidateFinder"/> proposes for a hook whose method is gone.
/// </summary>
/// <param name="TypeName">The Cecil full name of the candidate's declaring type (nested types <c>Outer/Inner</c>).</param>
/// <param name="Signature">The candidate's signature as a project stores it.</param>
/// <param name="Confidence">How likely it is the hook's method under another name, type or signature, 0 to 1.</param>
/// <param name="Reason">Why it is a candidate, in words.</param>
public sealed record MethodCandidate(string TypeName, MethodSignature Signature, double Confidence, string Reason = "");
