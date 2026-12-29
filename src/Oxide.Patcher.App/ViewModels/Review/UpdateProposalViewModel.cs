using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.ViewModels.Review;

/// <summary>
/// One position proposed for a hook.
/// </summary>
public sealed class UpdateProposalViewModel
{
    internal UpdateProposalViewModel(AnchorProposal proposal)
    {
        Index = proposal.InjectionIndex;
        Confidence = proposal.Confidence;
        Reason = proposal.Reason;
    }

    /// <summary>
    /// The injection index, counted as the hook counts its own.
    /// </summary>
    public int Index { get; }

    /// <summary>
    /// How sure the proposal is, 0 to 1.
    /// </summary>
    public double Confidence { get; }

    /// <summary>
    /// <see cref="Confidence"/> as a percentage.
    /// </summary>
    public string ConfidenceText => UpdateReviewRowViewModel.Percent(Confidence);

    /// <summary>
    /// Why it is proposed.
    /// </summary>
    public string Reason { get; }
}
