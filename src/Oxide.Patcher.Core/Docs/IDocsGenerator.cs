using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Describes the hooks of a project for plugin authors (<c>docs.json</c>).
/// </summary>
public interface IDocsGenerator
{
    /// <summary>
    /// Generates the documentation of the hooks of a resolved project. It reads the original assemblies and changes nothing.
    /// </summary>
    /// <param name="project">The merged project.</param>
    /// <param name="input">Where the game assemblies are read from.</param>
    /// <param name="diagnostics">
    /// Receives the problems found, including those the in-memory patch run reported (a hook that could not be applied explains a later hook
    /// whose arguments name what it would have added); a hook with a problem is still listed, with its <see cref="DocsHook.Error"/>.
    /// </param>
    /// <param name="progress">Receives the progress of the in-memory patch run; may be null.</param>
    /// <param name="ct">Cancels the generation; an <see cref="OperationCanceledException"/> is thrown and nothing is returned.</param>
    /// <returns>The documentation; never null.</returns>
    Task<DocsData> GenerateAsync(ResolvedProject project, IAssemblySource input, IDiagnosticSink diagnostics, IProgress<PatchProgress>? progress, CancellationToken ct);
}
