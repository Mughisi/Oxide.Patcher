using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.ViewModels.Review;

/// <summary>
/// One method a hook whose method is gone could be moved to.
/// </summary>
public sealed class UpdateCandidateViewModel
{
    internal UpdateCandidateViewModel(MethodCandidate candidate)
    {
        Candidate = candidate;
        Method = $"{candidate.TypeName}::{HookListItemViewModel.FormatMethod(candidate.Signature)}";
    }

    /// <summary>
    /// The method as <c>Type::Name(Parameters)</c>.
    /// </summary>
    public string Method { get; }

    /// <summary>
    /// How likely it is the hook's method, 0 to 1.
    /// </summary>
    public double Confidence => Candidate.Confidence;

    /// <summary>
    /// <see cref="Confidence"/> as a percentage.
    /// </summary>
    public string ConfidenceText => UpdateReviewRowViewModel.Percent(Confidence);

    /// <summary>
    /// Why it is a candidate.
    /// </summary>
    public string Reason => Candidate.Reason;

    internal MethodCandidate Candidate { get; }
}
