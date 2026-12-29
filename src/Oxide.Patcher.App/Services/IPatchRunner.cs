using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Runs the patch engine over a game folder; it writes only when the request asks for <see cref="PatchWriteMode.InPlace"/>.
/// </summary>
public interface IPatchRunner
{
    /// <summary>
    /// Patches the game's assemblies and reports what happened to each hook. A <see cref="PatchWriteMode.DryRun"/> request (the default) patches
    /// in memory and writes nothing; an <see cref="PatchWriteMode.InPlace"/> request writes the patched assemblies into the game folder, with
    /// the originals kept as <c>_Original</c> copies. When it would replace a file that may be a newer game build and is not allowed to, it writes nothing and the report says so
    /// (<see cref="PatchReport.WriteRefused"/>, <see cref="PatchReport.StaleOriginals"/>). While another run has the same game folder this one waits and reports that as its progress stage.
    /// </summary>
    /// <param name="request">What to patch, and whether to write.</param>
    /// <param name="progress">Receives the engine's progress; may be null.</param>
    /// <param name="ct">Cancels the run; cancelling stops it before the first file is written, and a run that has started writing finishes.</param>
    /// <returns>The report and how long the run took.</returns>
    /// <exception cref="OperationCanceledException">The run was cancelled.</exception>
    /// <exception cref="DirectoryNotFoundException">The game folder does not exist.</exception>
    Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct);
}
