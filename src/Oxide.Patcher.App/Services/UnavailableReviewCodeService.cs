using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The review code of an editor that was given none: there are no lines, only a note that says so.
/// </summary>
internal sealed class UnavailableReviewCodeService : IReviewCodeService
{
    /// <inheritdoc />
    public ValueTask<ReviewCode> LoadAsync(string gameFolder, string? oldOriginalPath, MethodKey key, int? proposedIndex, CancellationToken ct) =>
        ValueTask.FromResult(new ReviewCode([], null, "The code cannot be shown here."));
}
