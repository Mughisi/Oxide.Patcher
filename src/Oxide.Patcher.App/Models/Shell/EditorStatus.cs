using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// What the status of the editor says about the project: the last run and the hooks that need review.
/// </summary>
/// <param name="Text">The words of the status.</param>
/// <param name="Tone">How they are meant.</param>
/// <param name="OpensReview">Whether the words are only about hooks that need review, so that the review is what they lead to.</param>
public sealed record EditorStatus(string Text, StatusTone Tone, bool OpensReview = false)
{
    private const string _stale = " (before your last edit)";

    /// <summary>
    /// The status before the first run while no hook needs review: there is nothing to report.
    /// </summary>
    public static EditorStatus NotChecked { get; } = new("Not checked yet", StatusTone.Neutral);

    /// <summary>
    /// Works out the status from the last run and the project.
    /// </summary>
    /// <param name="state">Where the last run is.</param>
    /// <param name="isVerify">Whether that run was a verify run.</param>
    /// <param name="notApplied">The hooks the last run did not apply.</param>
    /// <param name="problems">How many problems the last run had, those of hooks included.</param>
    /// <param name="flagged">How many hooks of the project are flagged for review.</param>
    /// <returns>
    /// While a run goes, which run it is; after a run that failed or was cancelled, that. After a finished run, how many hooks failed and how many need review; else how
    /// many were skipped, else how many other problems there were, else that all hooks match; with a note when the project has changed since. Before the first run, how
    /// many hooks need review, else that nothing is checked yet.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="notApplied"/> is null.</exception>
    public static EditorStatus Of(PatchRunState state, bool isVerify, IReadOnlyCollection<PatchRunHookRow> notApplied, int problems, int flagged)
    {
        ArgumentNullException.ThrowIfNull(notApplied);

        var run = isVerify ? "Verify" : "Patch";
        var review = flagged == 1 ? "1 hook needs review" : $"{flagged} hooks need review";
        switch (state)
        {
            case PatchRunState.Running:
                return new EditorStatus($"{run} running…", StatusTone.Neutral);
            case PatchRunState.Failed:
                return new EditorStatus($"{run} failed", StatusTone.Danger);
            case PatchRunState.Cancelled:
                return new EditorStatus("Cancelled", StatusTone.Neutral);
            case PatchRunState.None:
                return flagged > 0 ? new EditorStatus(review, StatusTone.Warning, OpensReview: true) : NotChecked;
            default:
                var result = Result(notApplied, problems, flagged, review);

                return state == PatchRunState.Stale ? result with { Text = result.Text + _stale } : result;
        }
    }

    private static EditorStatus Result(IReadOnlyCollection<PatchRunHookRow> notApplied, int problems, int flagged, string review)
    {
        var failed = notApplied.Count(static row => row.Outcome == HookOutcome.Failed);
        if (failed > 0)
        {
            return new EditorStatus(flagged > 0 ? $"{failed} failed · {review}" : $"{failed} failed", StatusTone.Danger);
        }

        if (flagged > 0)
        {
            return new EditorStatus(review, StatusTone.Warning, OpensReview: true);
        }

        var skipped = notApplied.Count(static row => row.Outcome == HookOutcome.Skipped);
        if (skipped > 0)
        {
            return new EditorStatus($"{skipped} skipped", StatusTone.Warning);
        }

        return problems > 0
            ? new EditorStatus(problems == 1 ? "1 problem" : $"{problems} problems", StatusTone.Warning)
            : new EditorStatus("All hooks match", StatusTone.Success);
    }
}
