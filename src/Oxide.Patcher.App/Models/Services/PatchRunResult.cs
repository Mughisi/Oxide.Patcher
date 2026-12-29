using System.Collections.Immutable;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// The outcome of a patch run.
/// </summary>
/// <param name="Report">What the engine did to each hook, modifier and field, and its diagnostics.</param>
/// <param name="Elapsed">How long the run took.</param>
/// <param name="WriteMode">How the run was made: whether it was allowed to write.</param>
/// <param name="OutputFolder">The folder the patched assemblies were written to (the game folder); null for a dry run.</param>
public sealed record PatchRunResult(PatchReport Report, TimeSpan Elapsed, PatchWriteMode WriteMode = PatchWriteMode.DryRun, string? OutputFolder = null)
{
    /// <summary>
    /// The files that hold new content after the run, relative to <see cref="OutputFolder"/> (the engine's <see cref="PatchReport.WrittenFiles"/>), in write
    /// order. Empty for a dry run. After a successful in-place run: the new <c>_Original</c> copies (only those that did not exist yet), then the patched
    /// assemblies. After a failed write: only the new <c>_Original</c> copies, which stay (they are pristine and complete), because the patched assemblies
    /// are taken back; so this is not empty after every failed run.
    /// </summary>
    public ImmutableArray<string> WrittenFiles => Report.WrittenFiles;
}
