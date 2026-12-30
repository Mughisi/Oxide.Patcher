using Oxide.Patcher.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// The injection data of the hook kinds that have it (Simple, Modify, Initialize Oxide, C#), read and replaced the same way for each.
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
            CSharpHook csharp => (csharp.InjectionIndex, IndexBase.Modified, ReplacedLength(csharp)),
            _ => (-1, IndexBase.Modified, 0),
        };

        return anchorLength > 0;
    }

    /// <summary>
    /// The first index the hook cannot use in a body of <paramref name="count"/> instructions: a Modify hook must leave the last instruction (legacy bound),
    /// and what a C# hook replaces must lie inside the body.
    /// </summary>
    public static int IndexLimit(HookDefinition hook, int count) => hook switch
    {
        ModifyHook { RemoveCount: > 0 } modify => count - modify.RemoveCount,
        CSharpHook csharp => count - ReplacedLength(csharp) + 1,
        _ => count,
    };

    /// <summary>
    /// The hook with another injection index.
    /// </summary>
    public static HookDefinition WithIndex(HookDefinition hook, int index) => hook switch
    {
        SimpleHook simple => simple with { InjectionIndex = index },
        ModifyHook modify => modify with { InjectionIndex = index },
        InitOxideHook initialize => initialize with { InjectionIndex = index },
        CSharpHook csharp => csharp with { InjectionIndex = index },
        _ => hook,
    };

    /// <summary>
    /// Whether the hook takes the place of the whole method, so that its index means nothing and any change of the method matters to it.
    /// </summary>
    public static bool ReplacesMethod(HookDefinition hook) => hook is CSharpHook { Mode: CSharpHookMode.ReplaceBody };

    /// <summary>
    /// Whether the hook is C# code that uses locals of the method by their number. When the method changed, a number can stand for another variable, also one of the same type.
    /// </summary>
    public static bool ReadsLocals(HookDefinition hook) => hook is CSharpHook { Mode: not CSharpHookMode.ReplaceBody, Locals.IsDefaultOrEmpty: false };

    /// <summary>
    /// The locals of a C# hook as a message lists them: <c>alive (local 0), count (local 2, field held)</c>.
    /// </summary>
    public static string LocalsOf(CSharpHook hook) =>
        string.Join(", ", hook.Locals.Select(static local => $"{local.Name} (local {local.Index}{(local.Field is null ? string.Empty : $", field {local.Field}")})"));

    // Only Replace covers more than the instruction at its index.
    private static int ReplacedLength(CSharpHook hook) => hook.Mode == CSharpHookMode.Replace ? Math.Max(1, hook.ReplaceCount) : 1;
}
