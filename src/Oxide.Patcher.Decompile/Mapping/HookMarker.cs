using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Mapping;

/// <summary>
/// A hook to be drawn on a line of the decompiled code.
/// </summary>
/// <param name="HookId">The hook.</param>
/// <param name="HookName">The name of the Oxide hook it calls (<see cref="HookDefinition.HookName"/>, not unique; <paramref name="HookId"/> tells hooks apart).</param>
/// <param name="Line">The line, counted from 1.</param>
/// <param name="Placement">The placement, with the note for a hook that does not run right before the statement.</param>
public sealed record HookMarker(HookId HookId, string HookName, int Line, HookPlacement Placement)
{
    /// <summary>
    /// Whether the hook is flagged: the patcher does not apply it, and its index may be from an older build of the game.
    /// </summary>
    public bool IsFlagged { get; init; }

    /// <summary>
    /// Whether the hook is switched off.
    /// </summary>
    public bool IsDisabled { get; init; }
}
