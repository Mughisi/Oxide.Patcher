using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IUpdateCheckService"/> that records the requests and answers from <see cref="OnCheck"/>; a test keeps the task it returns pending to hold a check.
/// </summary>
internal sealed class FakeUpdateCheckService : IUpdateCheckService
{
    public Func<UpdateCheckRequest, CancellationToken, Task<UpdateCheckResult>>? OnCheck { get; set; }

    public List<(UpdateCheckRequest Request, CancellationToken Token)> Requests { get; } = [];

    /// <summary>
    /// The progress of the last request.
    /// </summary>
    public IProgress<PatchProgress>? Progress { get; private set; }

    public Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        Requests.Add((request, ct));
        Progress = progress;

        return OnCheck?.Invoke(request, ct)
            ?? Task.FromResult(new UpdateCheckResult(new([], [], []), [], ImmutableArray<(Oxide.Patcher.Models.HookId, string)>.Empty));
    }
}
