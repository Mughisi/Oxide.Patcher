using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The update check of an editor that was given none: every check fails.
/// </summary>
internal sealed class UnavailableUpdateCheckService : IUpdateCheckService
{
    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always.</exception>
    public Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct) =>
        Task.FromException<UpdateCheckResult>(new NotSupportedException("The project cannot be checked here."));
}
