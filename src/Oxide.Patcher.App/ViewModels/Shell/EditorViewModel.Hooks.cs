using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Shell;

// Deleting and flagging a hook by its identity, as from a row of the hook list. Both open the hook's tab and use the editor there.
public sealed partial class EditorViewModel
{
    /// <summary>
    /// Opens the tab of a hook and asks there whether to delete it. A hook the project does not have is ignored.
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand]
    private void AskToDeleteHook(HookId id) => ShowHook(id)?.AskToDeleteCommand.Execute(null);

    /// <summary>
    /// Opens the tab of a hook and flags it, or clears its flag. A hook the project does not have is ignored.
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand]
    private void ToggleHookFlag(HookId id) => ShowHook(id)?.ToggleFlagCommand.Execute(null);

    private HookEditorViewModel? ShowHook(HookId id)
    {
        OpenHook(id);

        return SelectedTab is { } tab && tab.HookId == id ? tab.Content as HookEditorViewModel : null;
    }
}
