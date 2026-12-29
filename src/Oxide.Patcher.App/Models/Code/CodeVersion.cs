namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Which body of a method is shown when earlier hooks change it.
/// </summary>
public enum CodeVersion
{
    /// <summary>
    /// The method as the earlier hooks leave it; in the tab of a method, with every hook applied.
    /// </summary>
    WithHooks,

    /// <summary>
    /// The game's own method.
    /// </summary>
    Original,
}
