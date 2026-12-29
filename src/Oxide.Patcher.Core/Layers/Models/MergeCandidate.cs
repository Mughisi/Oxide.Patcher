using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers.Models;

/// <summary>
/// A hook while it is being merged: the hook (its id filled in), where it came from and the slot it is ordered by.
/// </summary>
/// <param name="Hook">The hook.</param>
/// <param name="LayerIndex">Position of its layer in the stack, lowest first.</param>
/// <param name="LayerName">Name of its layer.</param>
/// <param name="Slot">
/// The (layer, order) the hook is ordered by. A hook that replaces a lower-layer hook takes over the slot of the lowest
/// hook with its identity, so its siblings keep their place around it; any other hook uses its own layer and order.
/// </param>
internal sealed record MergeCandidate(HookDefinition Hook, int LayerIndex, string LayerName, MergeSlot Slot)
{
    /// <summary>
    /// Position of the next lower layer that has the hook, also one that only disables it; null when the hook replaces nothing.
    /// </summary>
    public int? OverriddenLayerIndex { get; init; }

    /// <summary>
    /// Compares by application order: slot (layers bottom to top, then <c>Order</c>), then id.
    /// </summary>
    public static int Compare(MergeCandidate left, MergeCandidate right)
    {
        var bySlot = MergeSlot.Compare(left.Slot, right.Slot);

        return bySlot != 0 ? bySlot : string.CompareOrdinal(left.Hook.Id.Value, right.Hook.Id.Value);
    }
}
