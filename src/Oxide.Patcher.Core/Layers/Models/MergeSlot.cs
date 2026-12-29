using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers.Models;

/// <summary>
/// Where a hook sorts: the position of its layer in the stack and the hook's <c>Order</c>.
/// </summary>
/// <param name="LayerIndex">Position of the layer in the stack, lowest first.</param>
/// <param name="Order">The hook's <see cref="HookDefinition.Order"/>.</param>
internal readonly record struct MergeSlot(int LayerIndex, int Order)
{
    /// <summary>
    /// Lower layers first, then <c>Order</c>.
    /// </summary>
    public static int Compare(MergeSlot left, MergeSlot right)
    {
        var byLayer = left.LayerIndex.CompareTo(right.LayerIndex);

        return byLayer != 0 ? byLayer : left.Order.CompareTo(right.Order);
    }
}
