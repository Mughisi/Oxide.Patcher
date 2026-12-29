namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Which of the two panes of a method the user looks at.
/// </summary>
public enum CodePaneMode
{
    /// <summary>
    /// The decompiled code.
    /// </summary>
    Code,

    /// <summary>
    /// The original instructions.
    /// </summary>
    Il,

    /// <summary>
    /// Both, side by side.
    /// </summary>
    Both,
}
