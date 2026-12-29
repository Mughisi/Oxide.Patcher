using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// What happened to a <see cref="ProjectSession"/>.
/// </summary>
public enum SessionChangeKind
{
    /// <summary>
    /// An edit was applied with <see cref="ProjectSession.Apply"/>.
    /// </summary>
    Edit,

    /// <summary>
    /// An edit was undone.
    /// </summary>
    Undo,

    /// <summary>
    /// An undone edit was applied again.
    /// </summary>
    Redo,

    /// <summary>
    /// The project was written to disk (save or save as); the current project is now the saved state.
    /// </summary>
    Saved,

    /// <summary>
    /// The project was (re)loaded from disk. Reserved: nothing raises it yet, because a session is loaded before anyone can subscribe.
    /// </summary>
    Loaded
}
