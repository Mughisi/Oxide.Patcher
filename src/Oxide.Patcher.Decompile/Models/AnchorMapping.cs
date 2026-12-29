namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// What <see cref="DecompiledMethod.MapAnchor"/> and <see cref="DecompiledMethod.MapInstruction"/> found at a position in the IL.
/// </summary>
/// <param name="Kind">How the position relates to the statements.</param>
/// <param name="Statement">The statement that starts at the position or contains it; null for <see cref="AnchorKind.Unmapped"/>.</param>
/// <param name="Previous">The nearest statement before it in IL order; null when there is none.</param>
/// <param name="Next">The nearest statement after it in IL order; null when there is none.</param>
/// <param name="Reason">A plain sentence that says why the position is <see cref="AnchorKind.Unmapped"/>; null otherwise.</param>
/// <param name="IsEntry">
/// True when the position is the statement's <see cref="StatementSpan.EntryInstruction"/>, where a hook runs right before the statement.
/// It does not follow from <paramref name="Kind"/>: a statement's range can begin with instructions of the statement before it.
/// </param>
public sealed record AnchorMapping(AnchorKind Kind, StatementSpan? Statement, StatementSpan? Previous, StatementSpan? Next, string? Reason = null, bool IsEntry = false);
