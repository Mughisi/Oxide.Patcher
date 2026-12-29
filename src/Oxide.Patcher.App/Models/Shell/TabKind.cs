namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// What a tab of the editor shows.
/// </summary>
public enum TabKind
{
    /// <summary>
    /// The editor of a hook.
    /// </summary>
    Hook,

    /// <summary>
    /// The code of a method.
    /// </summary>
    Method,

    /// <summary>
    /// A type of the game.
    /// </summary>
    Type,

    /// <summary>
    /// The settings of the project.
    /// </summary>
    Settings,

    /// <summary>
    /// The review of the project after a game update.
    /// </summary>
    UpdateReview,
}
