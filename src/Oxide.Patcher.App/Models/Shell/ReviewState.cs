namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// Where the game update review is.
/// </summary>
public enum ReviewState
{
    /// <summary>
    /// The project was not checked, or the check did not come to a result.
    /// </summary>
    NotChecked,

    /// <summary>
    /// A check is running.
    /// </summary>
    Checking,

    /// <summary>
    /// The game files have changed: the <c>_Original</c> copies are of an old build and are to be replaced before the hooks are decided.
    /// </summary>
    NeedsNewFiles,

    /// <summary>
    /// The result of a check can be reviewed and decided.
    /// </summary>
    Ready,

    /// <summary>
    /// The check failed.
    /// </summary>
    Failed,
}
