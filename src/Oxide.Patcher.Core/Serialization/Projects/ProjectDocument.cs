using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// A loaded project together with where its layers came from, so that saving it again writes every layer back to the file
/// it was read from. <see cref="Layer"/> itself has no path.
/// </summary>
/// <param name="Project">The project; null when the project file itself could not be read.</param>
/// <param name="LayerPaths">
/// One entry per layer of <paramref name="Project"/>: the path exactly as written in the project file (relative to it), or null for a layer
/// that has no file yet (a new layer, or a <c>.opj</c> opened on its own), which is saved to <c>&lt;layer name&gt;.opj</c> next to the project file.
/// An empty or default array means no layer has a path; otherwise it must have exactly one entry per layer (saving refuses a mismatch).
/// </param>
/// <param name="UnresolvedEntries">Entries whose layer file could not be loaded; they are written back unchanged when the document is saved.</param>
/// <param name="Diagnostics">Problems found in the project file and in every layer file.</param>
/// <param name="SourcePath">
/// Full path of the project file the document was loaded from, or null for a document that was not loaded from one. Saving to a different
/// directory rebases the relative layer paths and unresolved entries against it.
/// </param>
public sealed record ProjectDocument(
    Project? Project,
    ImmutableArray<string?> LayerPaths,
    ImmutableArray<LayerEntry> UnresolvedEntries,
    ImmutableArray<Diagnostic> Diagnostics,
    string? SourcePath = null)
{
    /// <summary>
    /// The entries of the project file that were skipped, as <see cref="Diagnostics"/> reports them. Unlike <see cref="UnresolvedEntries"/> they are not kept: saving the document
    /// writes the project file without them.
    /// </summary>
    public ImmutableArray<Diagnostic> SkippedEntries { get; init; } = [];
}
