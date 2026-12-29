using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IReviewCodeService"/> that records the requests and answers from <see cref="OnLoad"/>; without it there are no lines and no note.
/// </summary>
internal sealed class FakeReviewCodeService : IReviewCodeService
{
    public Func<MethodKey, int?, CancellationToken, ValueTask<ReviewCode>>? OnLoad { get; set; }

    public List<(string GameFolder, string? OldOriginalPath, MethodKey Key, int? ProposedIndex)> Requests { get; } = [];

    public ValueTask<ReviewCode> LoadAsync(string gameFolder, string? oldOriginalPath, MethodKey key, int? proposedIndex, CancellationToken ct)
    {
        Requests.Add((gameFolder, oldOriginalPath, key, proposedIndex));

        return OnLoad?.Invoke(key, proposedIndex, ct) ?? ValueTask.FromResult(new ReviewCode([], null, null));
    }
}
