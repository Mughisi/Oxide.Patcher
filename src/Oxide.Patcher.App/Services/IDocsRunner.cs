using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Generates the hook documentation (<c>docs.json</c>) of a project; reads the game folder and writes only the docs file.
/// </summary>
public interface IDocsRunner
{
    /// <summary>
    /// Documents the hooks of the project and writes the file atomically (a temporary file in the target folder, then a replace): after a failure or a cancel an existing file is as it was
    /// and no temporary file is left. Nothing is written into the game folder.
    /// </summary>
    /// <param name="request">What to document and where to write.</param>
    /// <param name="progress">Receives the progress of the in-memory patch run the generator makes; may be null.</param>
    /// <param name="ct">Cancels the run; no file is written then.</param>
    /// <returns>Where the file is and what it holds, counted.</returns>
    /// <exception cref="OperationCanceledException">The run was cancelled.</exception>
    /// <exception cref="DirectoryNotFoundException">The game folder or the folder of the output file does not exist.</exception>
    /// <exception cref="IOException">The file could not be written or replaced.</exception>
    Task<DocsRunResult> RunAsync(DocsRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct);
}
