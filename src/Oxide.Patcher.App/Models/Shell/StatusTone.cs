namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// How the status chip of the editor is meant: what colour the view gives it.
/// </summary>
public enum StatusTone
{
    /// <summary>
    /// Nothing is known, or a run is going.
    /// </summary>
    Neutral,

    /// <summary>
    /// Everything the last run checked was fine.
    /// </summary>
    Success,

    /// <summary>
    /// Something needs a look, nothing failed.
    /// </summary>
    Warning,

    /// <summary>
    /// A hook or the run itself failed.
    /// </summary>
    Danger,
}
