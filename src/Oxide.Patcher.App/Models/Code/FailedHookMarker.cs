using System.ComponentModel;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Hands the hooks of the last patch run that were not applied from the <see cref="PatchRunViewModel"/> to the hook list and the open tabs, which mark them.
/// A new run clears the marks; an edit after a run keeps them.
/// </summary>
internal static class FailedHookMarker
{
    /// <summary>
    /// Starts marking <paramref name="list"/> and the editors of <paramref name="tabs"/> from <paramref name="run"/>. Nothing to undo: they live as long as the editor that owns them all.
    /// </summary>
    /// <param name="run">The patch run.</param>
    /// <param name="list">The hook list.</param>
    /// <param name="tabs">The open tabs.</param>
    public static void Attach(PatchRunViewModel run, HookListViewModel list, IEnumerable<EditorTab> tabs)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(tabs);

        run.PropertyChanged += (_, e) => OnRunChanged(run, list, tabs, e);
    }

    private static void OnRunChanged(PatchRunViewModel run, HookListViewModel list, IEnumerable<EditorTab> tabs, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PatchRunViewModel.State))
        {
            return;
        }

        var failed = run.FailedHooks.Select(static row => row.HookId).ToHashSet();
        list.SetFailedHooks(failed);
        foreach (var content in tabs.Select(static tab => tab.Content))
        {
            if (content is HookEditorViewModel editor)
            {
                editor.HasFailed = failed.Contains(editor.Id);
                editor.Chain?.Refresh();
            }
            else if (content is MethodCodeViewModel view)
            {
                view.Chain?.Refresh();
            }
        }
    }
}
