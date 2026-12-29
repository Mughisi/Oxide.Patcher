using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Checks a project against the game after a game update; nothing is written.
/// </summary>
public interface IUpdateCheckService
{
    /// <summary>
    /// Reviews every hook, verifies the modifiers and new fields, and computes the context fingerprints of the hooks that still match. Neither the project nor
    /// the game folder is changed. While a run has the same game folder this one waits and reports that as its progress stage.
    /// </summary>
    /// <param name="request">What to check.</param>
    /// <param name="progress">Receives the progress of the review and of the verification; may be null.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>What no longer matches, and the fingerprints to keep.</returns>
    /// <exception cref="OperationCanceledException">The check was cancelled.</exception>
    /// <exception cref="DirectoryNotFoundException">The game folder does not exist.</exception>
    Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct);
}
