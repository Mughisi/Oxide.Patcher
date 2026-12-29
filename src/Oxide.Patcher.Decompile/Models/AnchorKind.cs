namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Where a position in the IL lies in the decompiled code.
/// </summary>
public enum AnchorKind
{
    /// <summary>
    /// The IL range of a statement starts exactly there.
    /// </summary>
    Boundary,

    /// <summary>
    /// The position is in the IL range of a statement but not at its start; see <see cref="AnchorMapping.IsEntry"/>.
    /// </summary>
    InsideStatement,

    /// <summary>
    /// No statement of the text covers the position.
    /// </summary>
    Unmapped
}
