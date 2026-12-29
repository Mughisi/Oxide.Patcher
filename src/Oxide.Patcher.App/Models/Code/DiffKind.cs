namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What a line of a comparison is.
/// </summary>
public enum DiffKind
{
    /// <summary>
    /// The line is in both texts.
    /// </summary>
    Same,

    /// <summary>
    /// The line is only in the old text.
    /// </summary>
    Removed,

    /// <summary>
    /// The line is only in the new text.
    /// </summary>
    Added,
}
