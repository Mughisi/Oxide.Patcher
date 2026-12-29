namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What a row of the IL view is.
/// </summary>
public enum IlRowKind
{
    /// <summary>
    /// An instruction of the game.
    /// </summary>
    Game,

    /// <summary>
    /// An instruction a hook that is applied before the one shown inserted.
    /// </summary>
    EarlierHook,

    /// <summary>
    /// An instruction the hook that is shown inserts.
    /// </summary>
    OwnHook,

    /// <summary>
    /// The strip that names the hook whose instructions follow.
    /// </summary>
    HookHeader,

    /// <summary>
    /// An instruction the hook that is shown removes.
    /// </summary>
    Removed,
}
