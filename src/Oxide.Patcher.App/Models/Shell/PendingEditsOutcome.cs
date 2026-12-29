using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.App.Models.Shell;

/// <summary>
/// What <see cref="EditorViewModel.CommitPendingEdits"/> found: the callers need to tell an invalid value from a shell that cannot take edits right now.
/// </summary>
public enum PendingEditsOutcome
{
    /// <summary>
    /// Nothing is pending any more: the typed text, if there was any, is part of the project now.
    /// </summary>
    Committed,

    /// <summary>
    /// A value cannot be applied (an argument string that does not parse, an empty project name, a game folder that does not exist): it stays in its field and is written nowhere.
    /// </summary>
    Pending,

    /// <summary>
    /// The shell is busy (<see cref="EditorViewModel.IsBusy"/>: a save, export or close is in its write) and refuses edits; something is typed but nothing was attempted. Try again when it has finished.
    /// </summary>
    Busy,
}
