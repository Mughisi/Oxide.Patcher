using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers.Models;

/// <summary>
/// A project whose layer stack has been merged into one effective hook, modifier and field set per assembly.
/// </summary>
/// <param name="Project">The project that was merged.</param>
/// <param name="Manifests">One manifest per assembly, ordered by assembly name.</param>
/// <param name="Diagnostics">Conflicts found while merging, in a deterministic order.</param>
public sealed record ResolvedProject(Project Project, ImmutableArray<ResolvedManifest> Manifests, ImmutableArray<Diagnostic> Diagnostics);
