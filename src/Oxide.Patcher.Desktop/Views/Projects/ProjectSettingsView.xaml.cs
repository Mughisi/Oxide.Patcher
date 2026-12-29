using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.Desktop.Views.Projects;

/// <summary>
/// The project settings; its data context is the <see cref="ProjectSettingsViewModel"/>. The view-model has no timers: what the user typed is applied when a text box loses the focus or
/// Enter is pressed in it (or Ctrl+S, which saves the project and must find the typed text in it), which is what the code behind asks for (<see cref="ProjectSettingsViewModel.Commit"/>).
/// </summary>
internal sealed partial class ProjectSettingsView
{
    /// <summary>
    /// Creates the view.
    /// </summary>
    public ProjectSettingsView() => InitializeComponent();

    private void OnFieldLostFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox && DataContext is ProjectSettingsViewModel settings)
        {
            _ = settings.Commit();
        }
    }

    private void OnFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not TextBox || DataContext is not ProjectSettingsViewModel settings)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            _ = settings.Commit();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            // Ctrl+S saves the project (the window's key binding, which sees this key next): what is typed in the field has to be in the project by then. The key is not handled here.
            _ = settings.Commit();
        }
    }
}
