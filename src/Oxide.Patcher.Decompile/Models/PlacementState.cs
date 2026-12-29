namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Whether the decompiled code has a place for a hook.
/// </summary>
public enum PlacementState
{
    /// <summary>
    /// The hook has a line in the code.
    /// </summary>
    Placed,

    /// <summary>
    /// The hook's position cannot be found in the code; <see cref="HookPlacement.Reason"/> says why.
    /// </summary>
    NotMappable,

    /// <summary>
    /// The injection index names no instruction of the method.
    /// </summary>
    OutOfRange,

    /// <summary>
    /// The hook is of a kind that carries no injection index.
    /// </summary>
    NoIndex
}
