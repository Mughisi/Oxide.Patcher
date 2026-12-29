using System.Collections.Immutable;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.ViewModels.Review;

/// <summary>
/// One hook that is to be decided after a game update, and what the user has chosen for it.
/// </summary>
public sealed partial class UpdateReviewRowViewModel : ObservableObject
{
    // The accept threshold of the review.
    private static readonly double _confident = new ReviewOptions().AcceptThreshold;
    private const double _weak = 0.4;

    internal UpdateReviewRowViewModel(HookReview review, HookDefinition hook, string? blockedReason)
    {
        Review = review;
        Method = $"{hook.TypeName}::{HookListItemViewModel.FormatMethod(hook.Signature)}";
        FlagReason = hook.Flagged ? hook.FlagReason : null;
        FlagNote = !UpdateDecisions.IsFlaggedByUser(hook) ? null
            : hook.FlagReason is { Length: > 0 } why ? $"Flagged for review: {why}" : "Flagged for review";
        BlockedReason = blockedReason;
        Proposals = review.Proposals.IsDefaultOrEmpty ? [] : [.. review.Proposals.Select(static proposal => new UpdateProposalViewModel(proposal))];
        Candidates = review.Candidates.IsDefaultOrEmpty ? [] : [.. review.Candidates.Select(static candidate => new UpdateCandidateViewModel(candidate))];
        SelectedProposal = Proposals.IsEmpty ? null : Proposals[0];
    }

    /// <summary>
    /// The hook.
    /// </summary>
    public HookId Id => Review.Id;

    /// <summary>
    /// The hook's unique name.
    /// </summary>
    public string Name => Review.Name;

    /// <summary>
    /// The assembly of the hook.
    /// </summary>
    public string AssemblyName => Review.AssemblyName;

    /// <summary>
    /// The hooked method as <c>Type::Name(Parameters)</c>.
    /// </summary>
    public string Method { get; }

    /// <summary>
    /// What the check found.
    /// </summary>
    public ReviewStatus Status => Review.Status;

    /// <summary>
    /// What the check found, in words.
    /// </summary>
    public string Reason => Review.Reason;

    /// <summary>
    /// Why the hook is flagged; null when it is not.
    /// </summary>
    public string? FlagReason { get; }

    /// <summary>
    /// What is to be said of a flag that is not from a game update, whose reason <see cref="Reason"/> does not give; null without one.
    /// </summary>
    public string? FlagNote { get; }

    /// <summary>
    /// <see cref="Status"/> in a word or two. A hook that is listed only for its flag says that.
    /// </summary>
    public string StatusLabel => Status switch
    {
        ReviewStatus.Unchanged or ReviewStatus.NotApplicable when FlagReason is not null || FlagNote is not null => "Flagged",
        ReviewStatus.Unchanged => "Unchanged",
        ReviewStatus.Confirmed => "Confirmed",
        ReviewStatus.Moved => "Moved",
        ReviewStatus.LowConfidence => "Low confidence",
        ReviewStatus.Ambiguous => "Ambiguous",
        ReviewStatus.NotFound => "Not found",
        ReviewStatus.NoFingerprint => "No context",
        ReviewStatus.MethodMissing => "Method gone",
        ReviewStatus.BaseUnresolved => "Base undecided",
        ReviewStatus.CannotApply => "Does not apply",
        ReviewStatus.NotApplicable => "No position",
        ReviewStatus.NotReviewed => "Not checked",
        _ => Status.ToString(),
    };

    /// <summary>
    /// How sure the check is of the best it found, a position or a method, 0 to 1; 0 when it found none.
    /// </summary>
    public double Confidence => !Proposals.IsEmpty ? Proposals[0].Confidence : Candidates.IsEmpty ? 0 : Candidates.Max(static candidate => candidate.Confidence);

    /// <summary>
    /// <see cref="Confidence"/> as a percentage.
    /// </summary>
    public string ConfidenceText => Percent(Confidence);

    /// <summary>
    /// The colour of <see cref="Confidence"/> in the list: success from the threshold of accepting all, warning below it, danger when there is none.
    /// </summary>
    public StatusTone Tone => Confidence >= _confident ? StatusTone.Success : Confidence > 0 ? StatusTone.Warning : StatusTone.Danger;

    /// <summary>
    /// How sure the check is of what is chosen: the proposal, else the method, else <see cref="Confidence"/>.
    /// </summary>
    public double SelectedConfidence => SelectedProposal?.Confidence ?? SelectedCandidate?.Confidence ?? Confidence;

    /// <summary>
    /// <see cref="SelectedConfidence"/> as a percentage.
    /// </summary>
    public string SelectedConfidenceText => Percent(SelectedConfidence);

    /// <summary>
    /// The colour of the meter of <see cref="SelectedConfidence"/>: success from the threshold of accepting all, warning above 0.4, else danger.
    /// </summary>
    public StatusTone MeterTone => SelectedConfidence >= _confident ? StatusTone.Success : SelectedConfidence > _weak ? StatusTone.Warning : StatusTone.Danger;

    /// <summary>
    /// The index the hook has; null for a kind of hook without one.
    /// </summary>
    public int? StoredIndex => Review.StoredIndex;

    /// <summary>
    /// Why no position of the hook can be accepted although the check read its method; null when there is no such reason.
    /// </summary>
    public string? BlockedReason { get; }

    /// <summary>
    /// The proposed positions, best first.
    /// </summary>
    public ImmutableArray<UpdateProposalViewModel> Proposals { get; }

    /// <summary>
    /// The methods the hook could be moved to when its own is gone.
    /// </summary>
    public ImmutableArray<UpdateCandidateViewModel> Candidates { get; }

    /// <summary>
    /// The position that accepting takes; the best one until the user picks another.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedConfidence), nameof(SelectedConfidenceText), nameof(MeterTone))]
    public partial UpdateProposalViewModel? SelectedProposal { get; set; }

    /// <summary>
    /// The method that retargeting takes; null until the user picks one.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedConfidence), nameof(SelectedConfidenceText), nameof(MeterTone))]
    public partial UpdateCandidateViewModel? SelectedCandidate { get; set; }

    internal HookReview Review { get; }

    // Cut, not rounded: a confidence below the threshold must not read as the threshold. The margin keeps a product such as 0.29 * 100 from falling short.
    internal static string Percent(double confidence) => string.Create(CultureInfo.InvariantCulture, $"{Math.Floor((confidence * 100) + 1e-9)}%");
}
