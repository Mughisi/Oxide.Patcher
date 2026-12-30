using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// What is decided about the hooks of a game update review (<see cref="HookReview"/>), as pure <c>Project -&gt; Project</c> functions for
/// <see cref="ProjectSession.Apply(string, Func{Project, Project})"/>.
/// <para>
/// A decision is about the hook as the review saw it. It changes nothing for a hook that is gone, is in a read-only layer, or is no longer at the index it was reviewed at.
/// A decision that changes nothing returns the same <see cref="Project"/> instance.
/// </para>
/// </summary>
public static class UpdateDecisions
{
    private const string _flagPrefix = "Game update: ";

    private const string _movedAhead = "a hook was re-targeted onto its method ahead of it, which can change where its index points";

    /// <summary>
    /// Flags every hook that no longer matches, so that a patch run skips it until it is decided. A hook that is flagged already keeps its reason.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="report">The review of the project's hooks.</param>
    /// <returns>The project with the flags, or <paramref name="project"/> itself when no hook gets one.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static Project FlagUnresolved(Project project, ReviewReport report)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(report);

        var result = project;
        foreach (var review in report.Hooks)
        {
            if (review.Status is not (ReviewStatus.Unchanged or ReviewStatus.NotApplicable or ReviewStatus.NotReviewed)
                && Reviewed(result, review) is { Flagged: false })
            {
                result = HookEdits.SetFlag(result, review.Id, true, _flagPrefix + review.Reason);
            }
        }

        return result;
    }

    /// <summary>
    /// Puts a hook at <paramref name="index"/> in the method as it is now: stores the index and the hash of the body, and clears the flag. The review's context is stored
    /// when the index is that of its top proposal; at any other index the hook is left without one.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="report">The review the hook's review is part of.</param>
    /// <param name="review">The hook's review.</param>
    /// <param name="index">The injection index: a proposed one, or <see cref="HookReview.StoredIndex"/> to keep the hook where it is.</param>
    /// <returns>
    /// The project with the hook accepted, or <paramref name="project"/> itself when the review cannot be accepted (<see cref="CanAccept"/>), the hook does not fit
    /// its method at that index (<see cref="HookReview.Misfits"/>) or nothing changes.
    /// </returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static Project Accept(Project project, ReviewReport report, HookReview review, int index)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(review);

        if (!CanAccept(project, report, review) || MisfitAt(review, index) is not null || review.CurrentHash is not { } hash || Reviewed(project, review) is not { } hook)
        {
            return project;
        }

        var context = !review.Proposals.IsDefaultOrEmpty && review.Proposals[0].InjectionIndex == index ? review.Fingerprint : null;
        var accepted = AtIndex(hook, index) with { MsilHash = hash, Flagged = false, FlagReason = null };

        return WithContext(HookEdits.ReplaceHook(project, review.Id, accepted), review.Id, context);
    }

    /// <summary>
    /// Puts a hook whose method is gone on another method. Its index, hash, context and flag stay, for the next review to find its place in that method.
    /// <para>
    /// A hook that is applied after it there, and counts its index in the body as the earlier hooks leave it (<see cref="IndexBase.Modified"/>), is flagged: its
    /// index may point elsewhere now, so it has to be reviewed again, after the moved one.
    /// </para>
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="review">The hook's review.</param>
    /// <param name="candidate">The method.</param>
    /// <returns>The project with the hook on that method, or <paramref name="project"/> itself when nothing changes.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static Project Retarget(Project project, HookReview review, MethodCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(candidate);

        if (Reviewed(project, review) is not { } hook)
        {
            return project;
        }

        var target = hook with { TypeName = candidate.TypeName, Signature = candidate.Signature };
        if (target.Equals(hook))
        {
            return project;
        }

        var moved = WithContext(HookEdits.ReplaceHook(project, review.Id, target), review.Id, hook.ContextFingerprint);

        return FlagBehind(moved, review.Id);
    }

    // Flags the hooks that are applied after this one on its method and count the instructions it adds.
    private static Project FlagBehind(Project project, HookId id)
    {
        var applied = MethodHooks.Applied(new LayerMerger().Merge(project), MethodKey.Of(HookEdits.Find(project, id)!.Value.Hook));
        var result = project;
        foreach (var later in applied.SkipWhile(hook => hook.Id != id).Skip(1))
        {
            if (!later.Flagged && HookDeletion.CountsEarlierInstructions(later) && HookEdits.Find(result, later.Id) is { Layer.ReadOnly: false })
            {
                result = HookEdits.SetFlag(result, later.Id, true, _flagPrefix + _movedAhead);
            }
        }

        return result;
    }

    /// <summary>
    /// <see cref="Accept"/> at the top proposal for every hook that is <see cref="ReviewStatus.Confirmed"/> or <see cref="ReviewStatus.Moved"/>. A hook that is flagged for
    /// another reason than a game update is left alone, flag and all. Each hook is judged against <paramref name="report"/> as it is, so one that waits for an earlier
    /// hook (<see cref="CanAccept"/>) still waits when that one is accepted here.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="report">The review of the project's hooks.</param>
    /// <returns>The project with those hooks accepted, or <paramref name="project"/> itself when nothing changes.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static Project AcceptConfident(Project project, ReviewReport report)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(report);

        var result = project;
        foreach (var review in report.Hooks)
        {
            if (review.Status is ReviewStatus.Confirmed or ReviewStatus.Moved && !review.Proposals.IsDefaultOrEmpty
                && Reviewed(result, review) is { } hook && !IsFlaggedByUser(hook))
            {
                result = Accept(result, report, review, review.Proposals[0].InjectionIndex);
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a position of the hook can be accepted: the method's body was read, the hook has an index, its base is resolved and something about it is to be decided.
    /// <para>
    /// A hook that counts its index in the body as the earlier hooks of its method leave it (<see cref="IndexBase.Modified"/>) waits until none of those has anything to
    /// be decided in <paramref name="report"/>: the decision could change what the index counts.
    /// </para>
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="report">The review of the project's hooks, those of an assembly in the order they are applied.</param>
    /// <param name="review">The hook's review.</param>
    /// <returns>True when <see cref="Accept"/> can take the review.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static bool CanAccept(Project project, ReviewReport report, HookReview review)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(review);

        return review.CurrentHash is not null
            && review.Status is not (ReviewStatus.BaseUnresolved or ReviewStatus.MethodMissing or ReviewStatus.NotReviewed or ReviewStatus.NotApplicable
                or ReviewStatus.Unchanged)
            && Reviewed(project, review) is { } hook
            && !(HookDeletion.CountsEarlierInstructions(hook) && IsBehindUndecided(project, report, review, hook));
    }

    // Why the hook does not fit its method at the index; null when nothing says so.
    internal static string? MisfitAt(HookReview review, int index) =>
        review.Misfits.IsDefaultOrEmpty ? null : review.Misfits.FirstOrDefault(misfit => misfit.Index == index)?.Problem;

    // Whether a hook that is applied before this one on its method has something to be decided.
    internal static bool IsBehindUndecided(Project project, ReviewReport report, HookReview review, HookDefinition hook)
    {
        var method = MethodHooks.MethodOf(hook);

        return report.Hooks
            .TakeWhile(earlier => earlier.Id != review.Id || !string.Equals(earlier.AssemblyName, review.AssemblyName, StringComparison.OrdinalIgnoreCase))
            .Any(earlier => earlier.Status is not (ReviewStatus.Unchanged or ReviewStatus.NotApplicable)
                && HookEdits.Find(project, earlier.Id) is { Hook: var other }
                && MethodHooks.MethodOf(other) == method);
    }

    // The hook a decision about the review may change; null when there is none.
    private static HookDefinition? Reviewed(Project project, HookReview review) =>
        HookEdits.Find(project, review.Id) is { Hook: var hook, Layer.ReadOnly: false }
        && string.Equals(hook.AssemblyName, review.AssemblyName, StringComparison.OrdinalIgnoreCase)
        && HookEdits.PlaceOf(hook)?.Index == review.StoredIndex
            ? hook
            : null;

    // A flag that FlagUnresolved did not set: its reason does not say it is from a game update.
    internal static bool IsFlaggedByUser(HookDefinition hook) => hook.Flagged && hook.FlagReason?.StartsWith(_flagPrefix, StringComparison.Ordinal) != true;

    private static HookDefinition AtIndex(HookDefinition hook, int index) => hook switch
    {
        SimpleHook simple => simple with { InjectionIndex = index },
        ModifyHook modify => modify with { InjectionIndex = index },
        InitOxideHook initialize => initialize with { InjectionIndex = index },
        CSharpHook csharp => csharp with { InjectionIndex = index },
        _ => hook,
    };

    // An edit of its own: one that also moves the hook drops its context.
    private static Project WithContext(Project project, HookId id, string? context) =>
        HookEdits.ReplaceHook(project, id, HookEdits.Find(project, id)!.Value.Hook with { ContextFingerprint = context });
}
