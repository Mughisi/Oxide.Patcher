using System.Windows;
using System.Windows.Threading;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// The editor of a Modify hook; the data context is the ModifyHookEditorViewModel. The code behind only moves the focus: to "Keep them" when the question about replacing the instructions opens,
/// bringing it into view, and on to the list's own button when it closes with the keyboard in it.
/// </summary>
internal sealed partial class ModifyHookEditorView
{
    /// <summary>
    /// Creates the view.
    /// </summary>
    public ModifyHookEditorView() => InitializeComponent();

    private void OnReplaceQuestionVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            // The banner is not laid out yet, so it cannot be brought into view or take the focus in this call.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                // The focus asks for the button alone, and of two requests before the next layout the last one holds: the whole question is asked for after it.
                _ = KeepButton.Focus();
                ReplaceQuestionBanner.BringIntoView();
            });
        }
        else if (ReplaceQuestionBanner.IsKeyboardFocusWithin)
        {
            _ = AddButton.Focus();
        }
    }
}
