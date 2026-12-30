namespace Oxide.Patcher.Models;

/// <summary>
/// Where the code of a <see cref="CSharpHook"/> goes.
/// </summary>
public enum CSharpHookMode
{
    /// <summary>
    /// In front of the instruction at the injection index.
    /// </summary>
    Insert,

    /// <summary>
    /// In place of <see cref="CSharpHook.ReplaceCount"/> instructions from the injection index on.
    /// </summary>
    Replace,

    /// <summary>
    /// In place of the whole method body.
    /// </summary>
    ReplaceBody
}
