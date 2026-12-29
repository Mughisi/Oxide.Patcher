using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IUpdateCheckService"/> that finds the named hooks of the project moved, each with one proposed position, until a hook has been accepted.
/// </summary>
internal sealed class FoundHooksCheck(params string[] names) : IUpdateCheckService
{
    /// <summary>
    /// The hash of the method as the check sees it: what an accepted hook has.
    /// </summary>
    public const string Hash = "new-hash";

    /// <summary>
    /// The modifiers and fields every check says no longer match.
    /// </summary>
    public ImmutableArray<FlaggedItem> OtherItems { get; init; } = [];

    /// <summary>
    /// While set, a check does not answer until it completes.
    /// </summary>
    public TaskCompletionSource? Gate { get; set; }

    public async Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        var hooks = request.Project.Manifests
            .SelectMany(static manifest => manifest.Hooks)
            .Select(static each => each.Hook)
            .Where(hook => names.Contains(hook.Name) && hook.MsilHash != Hash)
            .Select(static hook => new HookReview(
                hook.Id, hook.Name, hook.AssemblyName, ReviewStatus.Moved, "The code around the hook moved.", 1,
                [new AnchorProposal(4, 0.95, "The instructions around it are the same.")], [], Hash, null));

        return new UpdateCheckResult(new ReviewReport([.. hooks], [], []), OtherItems, []);
    }
}

/// <summary>
/// An <see cref="IReviewCodeService"/> that compares the same two short methods for every hook: a line removed, a line added, and the added one marked as proposed,
/// whatever index is asked for.
/// </summary>
internal sealed class FixedReviewCode : IReviewCodeService
{
    public ValueTask<ReviewCode> LoadAsync(string gameFolder, string? oldOriginalPath, MethodKey key, int? proposedIndex, CancellationToken ct) =>
        ValueTask.FromResult(new ReviewCode(
            [
                new DiffLine(DiffKind.Same, "public void Hurt(float amount)", 1),
                new DiffLine(DiffKind.Removed, "    health -= amount;", null),
                new DiffLine(DiffKind.Added, "    health -= Scale(amount);", 2),
                new DiffLine(DiffKind.Same, "}", 3),
            ],
            2,
            null));
}
