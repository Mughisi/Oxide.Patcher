namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What a line of the C# view is.
/// </summary>
public enum CodeLineKind
{
    /// <summary>
    /// A line of the game's code.
    /// </summary>
    Game,

    /// <summary>
    /// A line of the code of a hook that is applied before the one shown, or of a flagged one at its proposed place.
    /// </summary>
    EarlierHook,

    /// <summary>
    /// A line of the hook that is shown.
    /// </summary>
    OwnHook,

    /// <summary>
    /// The strip that names the hook whose lines follow.
    /// </summary>
    HookHeader,

    /// <summary>
    /// A line that only the new one of two compared texts has.
    /// </summary>
    Added,

    /// <summary>
    /// A line that only the old one of two compared texts has.
    /// </summary>
    Removed,
}
