using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IDocsRunner"/> that records its requests and returns a prepared result, or runs a callback.
/// </summary>
internal sealed class FakeDocsRunner : IDocsRunner
{
    /// <summary>
    /// What <see cref="RunAsync"/> does; the default returns <see cref="Result"/>.
    /// </summary>
    public Func<DocsRunRequest, IProgress<PatchProgress>?, CancellationToken, Task<DocsRunResult>>? OnRun { get; set; }

    /// <summary>
    /// The result returned when <see cref="OnRun"/> is not set; the default has no hooks.
    /// </summary>
    public DocsRunResult? Result { get; set; }

    public List<DocsRunRequest> Requests { get; } = [];

    public Task<DocsRunResult> RunAsync(DocsRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        Requests.Add(request);
        if (OnRun is not null)
        {
            return OnRun(request, progress, ct);
        }

        ct.ThrowIfCancellationRequested();

        return Task.FromResult(Result ?? new DocsRunResult(request.OutputPath, 0, 0, 0, TimeSpan.Zero));
    }
}
