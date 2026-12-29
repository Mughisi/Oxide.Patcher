using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers.Models;

/// <summary>
/// A hook of the merged project together with the layer it was taken from.
/// </summary>
/// <param name="Hook">The winning hook; when the stored <see cref="HookDefinition.Id"/> was empty it is filled with <see cref="HookId.From"/>.</param>
/// <param name="LayerName">Name of the layer the hook was taken from.</param>
public sealed record ResolvedHook(HookDefinition Hook, string LayerName)
{
    /// <summary>
    /// The position in <see cref="Project.Layers"/> of the layer the hook was taken from; -1 when the hook does not come from a merge. Two layers may have one name, not one position.
    /// </summary>
    public int LayerIndex { get; init; } = -1;

    /// <summary>
    /// The position of the next layer under <see cref="LayerIndex"/> that has the same hook, also one that only disables it; null when the hook overrides nothing.
    /// </summary>
    public int? OverriddenLayerIndex { get; init; }
}
