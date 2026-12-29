using Oxide.Patcher.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// The injection data of the hook kinds that have it (Simple, Modify, Initialize Oxide), read and replaced the same way for each.
/// </summary>
internal static class HookAnchors
{
    /// <summary>
    /// Reads a hook's injection index, what it counts against, and how many instructions its anchor covers.
    /// </summary>
    /// <returns>False for a hook kind without an injection index.</returns>
    public static bool TryGet(HookDefinition hook, out int index, out IndexBase indexBase, out int anchorLength)
    {
        (index, indexBase, anchorLength) = hook switch
        {
            SimpleHook simple => (simple.InjectionIndex, simple.IndexBase, 1),
            ModifyHook modify => (modify.InjectionIndex, modify.IndexBase, Math.Max(1, modify.RemoveCount)),
            InitOxideHook initialize => (initialize.InjectionIndex, initialize.IndexBase, 1),
            _ => (-1, IndexBase.Modified, 0),
        };

        return anchorLength > 0;
    }

    /// <summary>
    /// The first index the hook cannot use in a body of <paramref name="count"/> instructions: a Modify hook must leave the last instruction (legacy bound).
    /// </summary>
    public static int IndexLimit(HookDefinition hook, int count) =>
        hook is ModifyHook { RemoveCount: > 0 } modify ? count - modify.RemoveCount : count;

    /// <summary>
    /// The hook with another injection index.
    /// </summary>
    public static HookDefinition WithIndex(HookDefinition hook, int index) => hook switch
    {
        SimpleHook simple => simple with { InjectionIndex = index },
        ModifyHook modify => modify with { InjectionIndex = index },
        InitOxideHook initialize => initialize with { InjectionIndex = index },
        _ => hook,
    };
}
