namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Where a hook lies in the decompiled code of its method, or why it lies nowhere.
/// </summary>
/// <param name="State">Whether there is a place.</param>
/// <param name="InstructionIndex">The index of the instruction in the original body; null when the hook's index names none (also a <c>Modified</c> index that cannot be tied to the original body).</param>
/// <param name="IlOffset">The byte offset of that instruction; null with <paramref name="InstructionIndex"/>.</param>
/// <param name="Line">The first line of the statement the hook is drawn on, counted from 1; non-null only for <see cref="PlacementState.Placed"/>.</param>
/// <param name="Anchor">
/// <see cref="AnchorKind.Boundary"/> when the hook runs right before the statement; <see cref="AnchorKind.InsideStatement"/> for every other place in it, which
/// <paramref name="Reason"/> explains; <see cref="AnchorKind.Unmapped"/> when no statement covers the instruction; null when no instruction was looked up.
/// </param>
/// <param name="Reason">A plain sentence for the user; null only for a hook that runs right before its statement.</param>
public sealed record HookPlacement(PlacementState State, int? InstructionIndex, int? IlOffset, int? Line, AnchorKind? Anchor, string? Reason);
