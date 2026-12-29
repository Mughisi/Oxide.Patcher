using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Behaviors;

/// <summary>
/// When a control asks its editor to apply what is pending (<see cref="HookEditorViewModel.Commit"/>). The flags can be combined: <c>LostFocus, Enter</c>.
/// </summary>
[Flags]
internal enum CommitTriggers
{
    /// <summary>
    /// Never.
    /// </summary>
    None = 0,

    /// <summary>
    /// The focus leaves the control (or, for a control that holds others, one of them).
    /// </summary>
    LostFocus = 1,

    /// <summary>
    /// Enter, for a single-line text box. The key is handled.
    /// </summary>
    Enter = 2,

    /// <summary>
    /// Ctrl+Enter, for a multi-line text box, where Enter is a line break. The key is handled.
    /// </summary>
    CtrlEnter = 4,

    /// <summary>
    /// The selection of a choice box, the check state of a toggle or the day of a date picker changed. The editor is asked right after the input that changed it has been handled, so the bound
    /// property is set by then. A change while the control is not loaded yet (the view-model's first values) does not count.
    /// </summary>
    Changed = 8,

    /// <summary>
    /// Ctrl+S: the project is about to be saved, and what is typed in the control has to be in it by then. The key is not handled: the window's key binding saves.
    /// </summary>
    BeforeSave = 16,
}
