using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// The outcome of <see cref="ILayerStore.LoadAsync"/>.
/// </summary>
/// <param name="Layer">The layer, or null when nothing usable could be read.</param>
/// <param name="Diagnostics">Problems found while loading, in file order.</param>
public sealed record LayerLoadResult(Layer? Layer, ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// True when the file is in the legacy v1 format, so that saving the layer to it converts it to v2. False when nothing was read.
    /// </summary>
    public bool IsLegacyFormat { get; init; }
}
