using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IPatchRunner"/> that records its requests and returns a prepared result, or runs a callback.
/// </summary>
internal sealed class FakePatchRunner : IPatchRunner
{
    /// <summary>
    /// What <see cref="RunAsync"/> does; the default returns <see cref="Result"/>.
    /// </summary>
    public Func<PatchRunRequest, IProgress<PatchProgress>?, CancellationToken, Task<PatchRunResult>>? OnRun { get; set; }

    /// <summary>
    /// The result returned when <see cref="OnRun"/> is not set.
    /// </summary>
    public PatchRunResult? Result { get; set; }

    public List<PatchRunRequest> Requests { get; } = [];

    public Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        Requests.Add(request);
        if (OnRun is not null)
        {
            return OnRun(request, progress, ct);
        }

        ct.ThrowIfCancellationRequested();

        return Task.FromResult(Result ?? throw new InvalidOperationException("The fake patch runner has no result."));
    }
}
