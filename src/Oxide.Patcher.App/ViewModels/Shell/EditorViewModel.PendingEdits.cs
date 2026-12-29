using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.App.ViewModels.Shell;

// Text the user has typed but not committed yet (the editors and the settings apply it when a field loses focus, Enter is pressed or Ctrl+S is) is part of what the window shows. The commands that
// write, export, run or close have to take it along; this is where they do it.
public sealed partial class EditorViewModel
{
    private const string _busyMessage = "A save is in progress.";
    private const string _busyRunMessage = "A save is in progress. Run the patch again when it has finished.";
    private const string _pendingMessage = "Some fields hold a value that can't be applied yet. Fix or clear them first.";

    /// <summary>
    /// Commits what is typed but not applied yet in the settings and the editors of the open hook tabs, each as one edit. A value that cannot be applied stays pending,
    /// as does everything while a save runs.
    /// </summary>
    /// <returns><see cref="PendingEditsOutcome.Committed"/> when nothing is pending afterwards, <see cref="PendingEditsOutcome.Pending"/> when a value cannot be applied, <see cref="PendingEditsOutcome.Busy"/> when the shell is busy and something is pending.</returns>
    public PendingEditsOutcome CommitPendingEdits()
    {
        if (_disposed)
        {
            return PendingEditsOutcome.Committed;
        }

        // The shell refuses every edit while a save runs, so nothing is attempted.
        if (IsBusy)
        {
            if (!AnythingPending())
            {
                return PendingEditsOutcome.Committed;
            }

            Error = _busyMessage;

            return PendingEditsOutcome.Busy;
        }

        _ = Settings.Commit();

        // A copy: an edit can replace a tab (a renamed hook gets a new EditorTab around the same editor).
        foreach (var editor in Tabs.Select(static tab => tab.Content).OfType<HookEditorViewModel>().ToArray())
        {
            _ = editor.Commit();
        }

        return AnythingPending() ? PendingEditsOutcome.Pending : PendingEditsOutcome.Committed;
    }

    private bool AnythingPending() => Settings.HasPendingEdits || Tabs.Any(static tab => tab.Content is HookEditorViewModel { HasPendingEdits: true });

    /// <summary>
    /// Tells the user that some pending value cannot be applied, so nothing was written.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    private async Task RefusePendingAsync(string title) => await _dialogs.ShowErrorAsync(title, _pendingMessage);
}
