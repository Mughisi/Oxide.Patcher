using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// One open tab of the editor: the editor of a hook, the code of a method, a type or the project settings. A tab is immutable; when the title or the content must change (the hook was
/// renamed, or it became another kind and needs another editor) the shell puts a new <see cref="EditorTab"/> at the same index of <see cref="EditorViewModel.Tabs"/>
/// and, when the old one was in front, makes the new one <see cref="EditorViewModel.SelectedTab"/>.
/// </summary>
/// <param name="Id">What the tab is about; at most one tab per identity is open.</param>
/// <param name="Title">What the tab header shows: the hook's name (the shell keeps it in step with the hook), or the method's or type's.</param>
/// <param name="Content">
/// The view-model of what the tab shows: a <see cref="HookEditorViewModel"/>, a <see cref="MethodCodeViewModel"/> or a <see cref="TypeInfoViewModel"/>; the shell
/// creates it, and disposes it when the tab closes. The tab of the settings shows <see cref="EditorViewModel.Settings"/>, which lives as long as the shell.
/// </param>
public sealed record EditorTab(TabId Id, string Title, object? Content)
{
    /// <summary>
    /// The hook of a hook tab; null for another tab.
    /// </summary>
    public HookId? HookId => Id.Kind == TabKind.Hook ? new HookId(Id.Value) : null;
}
