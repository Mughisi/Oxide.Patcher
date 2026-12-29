using System.Windows;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Launcher;

namespace Oxide.Patcher.Desktop;

/// <summary>
/// The first window: the launcher with the recent projects, bound to a <see cref="LauncherViewModel"/> that is loaded when the window opens. The window has no title bar: its
/// look, dragging and resizing are the XAML's (<c>WindowChrome</c>); the code here only hands the window-control commands to the window.
/// </summary>
public partial class LauncherWindow
{
    /// <summary>
    /// Creates the window for <paramref name="viewModel"/>.
    /// </summary>
    /// <param name="viewModel">The launcher's view-model.</param>
    /// <exception cref="ArgumentNullException"><paramref name="viewModel"/> is null.</exception>
    public LauncherWindow(LauncherViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        InitializeComponent();
        DataContext = viewModel;
        Loaded += (_, _) => viewModel.LoadCommand.Execute(null);
    }

    private void OnMinimize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MaximizeWindow(this);

    private void OnRestore(object sender, ExecutedRoutedEventArgs e) => SystemCommands.RestoreWindow(this);

    private void OnClose(object sender, ExecutedRoutedEventArgs e) => SystemCommands.CloseWindow(this);
}
