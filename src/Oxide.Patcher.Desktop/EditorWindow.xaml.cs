using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Commands;

namespace Oxide.Patcher.Desktop;

/// <summary>
/// The editor window of one open project, bound to its <see cref="EditorViewModel"/>. The code behind moves the focus, closes a tab on a middle click, serves the title bar's
/// buttons, sizes the patch drawer and runs the close flow.
/// <para>
/// Activating the window refreshes the view-model. <c>Window.Closing</c> cannot wait for the unsaved-changes question, so the first close is cancelled and the view-model's
/// close command runs; when it decides to close, the window service calls <see cref="CloseWithoutAsking"/>.
/// </para>
/// </summary>
public sealed partial class EditorWindow
{
    private const double _drawerMinimum = 120;
    private const double _splitterHeight = 4;

    private readonly EditorViewModel _viewModel;
    private GridLength _drawerHeight = new(236);
    private bool _closeAllowed;
    private bool _closeFlowRunning;
    private bool _closeRequestedByUser;

    // The tab header the middle button went down on; it closes when the button comes up on it.
    private DependencyObject? _middlePressed;

    // What had the keyboard before a button of the title bar took it.
    private IInputElement? _focusBeforeCaption;

    /// <summary>
    /// Creates the window for <paramref name="viewModel"/>; the window disposes it when it closes.
    /// </summary>
    /// <param name="viewModel">The editor of the project.</param>
    /// <exception cref="ArgumentNullException"><paramref name="viewModel"/> is null.</exception>
    public EditorWindow(EditorViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        _viewModel = viewModel;
        ShowSystemMenu = at => SystemCommands.ShowSystemMenu(this, at);
        InitializeComponent();
        DataContext = viewModel;
        Activated += (_, _) => _viewModel.Refresh();

        // The window, not only the shell: while the rows of the shell don't fit, the shell keeps its size when the window shrinks, and raises nothing.
        SizeChanged += (_, _) => LimitDrawer();
        Captions.GotKeyboardFocus += OnCaptionFocus;
        Captions.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnCaptionClick));
        Closing += OnClosing;
        Closed += (_, _) => _viewModel.Dispose();
    }

    /// <summary>
    /// The view-model the window shows.
    /// </summary>
    internal EditorViewModel ViewModel => _viewModel;

    /// <summary>
    /// True while the window is being closed because someone closed the window itself (X, Alt+F4, the system menu), as opposed to the "Close project" command: the window service reads it in the
    /// <c>Closed</c> event, and ends the application after the last such window instead of showing the launcher. It goes back to false when that close flow ends without closing (the user chose Cancel). The flow waits for a patch that is writing; closing the window again meanwhile does nothing.
    /// </summary>
    internal bool CloseRequestedByUser => _closeRequestedByUser;

    /// <summary>
    /// Opens the system menu of the window at a point of the screen; a test replaces it, because the menu would wait for someone.
    /// </summary>
    internal Action<Point> ShowSystemMenu { get; set; }

    /// <summary>
    /// Closes the window without asking about unsaved changes: the view-model has asked already (or the user chose to discard them).
    /// </summary>
    internal void CloseWithoutAsking()
    {
        _closeAllowed = true;
        Close();
    }

    // Below the title bar, at its left, where Windows puts it. SystemCommands takes the point in the units of WPF, the screen gives it in pixels.
    private void OnSystemMenu(object sender, RoutedEventArgs e)
    {
        var at = TitleBar.PointToScreen(new Point(0, TitleBar.ActualHeight));
        ShowSystemMenu(PresentationSource.FromVisual(this)?.CompositionTarget is { } target ? target.TransformFromDevice.Transform(at) : at);
    }

    private void OnMinimize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximize(object sender, ExecutedRoutedEventArgs e) => SystemCommands.MaximizeWindow(this);

    private void OnRestore(object sender, ExecutedRoutedEventArgs e) => SystemCommands.RestoreWindow(this);

    // The same as closing the window any other way: Closing runs the flow that asks about unsaved changes.
    private void OnCloseCaption(object sender, ExecutedRoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void OnCaptionFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus is not Visual old || !Captions.IsAncestorOf(old))
        {
            _focusBeforeCaption = e.OldFocus;
        }
    }

    // A click of the mouse leaves the keyboard where it was; the keyboard stays on the button it pressed.
    private void OnCaptionClick(object sender, RoutedEventArgs e)
    {
        if (InputManager.Current.MostRecentInputDevice is MouseDevice && _focusBeforeCaption is UIElement { IsVisible: true } before)
        {
            _ = before.Focus();
        }
    }

    // The patch drawer's strip of the layout. The drawer says when it opens or closes; the rows follow. The height the user chose (with the splitter) is kept for the next time it opens.
    private void OnDrawerOpenChanged(object? sender, EventArgs e)
    {
        if (PatchDrawer.IsOpen)
        {
            DrawerSplitter.Visibility = Visibility.Visible;
            PatchDrawer.Visibility = Visibility.Visible;
            DrawerSplitterRow.Height = new GridLength(_splitterHeight);
            DrawerRow.MinHeight = _drawerMinimum;
            DrawerRow.Height = _drawerHeight;
        }
        else
        {
            // The keyboard was inside the drawer, which is about to go: it goes back to the chip that opens it.
            if (PatchDrawer.IsKeyboardFocusWithin)
            {
                _ = StatusChip.Focus();
            }

            _drawerHeight = DrawerRow.Height.IsAbsolute && DrawerRow.Height.Value >= _drawerMinimum ? DrawerRow.Height : _drawerHeight;
            DrawerRow.MinHeight = 0;
            DrawerRow.Height = new GridLength(0);
            DrawerSplitterRow.Height = new GridLength(0);
            DrawerSplitter.Visibility = Visibility.Collapsed;
            PatchDrawer.Visibility = Visibility.Collapsed;
        }

        LimitDrawer();

        // The Close button and the Escape key follow the state of the drawer.
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnBodySizeChanged(object sender, SizeChangedEventArgs e) => LimitDrawer();

    // The drawer never takes the room the editor area needs: it is as high as the window allows the shell (below the title bar) after the top bar, the status bar, the splitter and the editor area's minimum.
    private void LimitDrawer()
    {
        // The height the window gives the shell. Not EditorBody.ActualHeight: a grid whose rows don't fit is as high as the rows ask, which would leave the drawer as high as it was
        // and the status bar below the window.
        var slot = LayoutInformation.GetLayoutSlot(EditorBody).Height;
        var available = slot > 0 ? slot : EditorBody.ActualHeight;
        var reserved = TopBarRow.Height.Value + StatusRow.Height.Value + DrawerSplitterRow.Height.Value + EditorRow.MinHeight;
        DrawerRow.MaxHeight = Math.Max(DrawerRow.MinHeight, available - reserved);
    }

    private void OnShowDrawer(object sender, ExecutedRoutedEventArgs e)
    {
        PatchDrawer.Show(e.Parameter is PatchDrawerTab tab ? tab : PatchDrawerTab.Problems);
        e.Handled = true;
    }

    // Escape is only taken while there is a drawer to close: a key binding to a command that cannot run swallows the key unless the routing is told to go on.
    private void OnCloseDrawerCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = PatchDrawer.IsOpen;
        e.ContinueRouting = !e.CanExecute;
        e.Handled = true;
    }

    private void OnCloseDrawer(object sender, ExecutedRoutedEventArgs e)
    {
        PatchDrawer.Close();
        e.Handled = true;
    }

    private void OnTabStripMouseDown(object sender, MouseButtonEventArgs e) => _middlePressed = e.ChangedButton == MouseButton.Middle ? TabAt(e.OriginalSource) : null;

    // A press that is taken out of the strip is off: let go elsewhere, it is not seen here, and must not close a tab under a later release.
    private void OnTabStripMouseLeave(object sender, MouseEventArgs e) => _middlePressed = null;

    // The middle button closes a tab by way of its close button, as a click on that does: the button takes the keyboard, which applies what was typed, and its command asks
    // what it asks. The tab is not selected for it.
    private void OnTabStripMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        var pressed = _middlePressed;
        _middlePressed = null;
        if (pressed is null || TabAt(e.OriginalSource) != pressed || CloseButtonIn(pressed) is not { IsVisible: true, IsEnabled: true, Command: { } close } button
            || !close.CanExecute(button.CommandParameter))
        {
            return;
        }

        e.Handled = true;
        _ = button.Focus();
        close.Execute(button.CommandParameter);
    }

    // The tab header an element of the strip is part of; null beside the headers.
    private DependencyObject? TabAt(object source) => source is DependencyObject element ? ItemsControl.ContainerFromElement(TabStrip, element) : null;

    private static Button? CloseButtonIn(DependencyObject element)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            if ((child as Button ?? CloseButtonIn(child)) is { } button)
            {
                return button;
            }
        }

        return null;
    }

    // Ctrl+F: the hook list is on the Hooks page, so that page comes forward first, then the search box gets the keyboard.
    private void OnFind(object sender, ExecutedRoutedEventArgs e)
    {
        HooksRail.IsChecked = true;
        HookListPane.FocusSearch();
        e.Handled = true;
    }

    // Ctrl+K: the same for the search of the game's code, on the Code page.
    private void OnFindCode(object sender, ExecutedRoutedEventArgs e)
    {
        if (_viewModel.CodeBrowser is null)
        {
            return;
        }

        CodeRail.IsChecked = true;
        CodeBrowserPane.FocusSearch();
        e.Handled = true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeAllowed)
        {
            return;
        }

        e.Cancel = true;
        if (_closeFlowRunning)
        {
            return;
        }

        // Not from inside Closing: a window cannot be closed while it is closing. The dispatcher runs the flow right after this handler returns.
        _closeFlowRunning = true;
        _closeRequestedByUser = true;
        _ = Dispatcher.InvokeAsync(RunCloseFlow, DispatcherPriority.Normal);
    }

    // async void on purpose: this is the top of the close flow, and an exception of it must not end up on a task nobody observes (the window would just refuse to close, silently).
    // It is caught and thrown again on the dispatcher, where it reaches DispatcherUnhandledException (the application's safety net, which shows the dialog and logs it).
    private async void RunCloseFlow()
    {
        try
        {
            await _viewModel.CloseCommand.ExecuteAsync(null);
        }
#pragma warning disable CA1031 // Rethrown below on the dispatcher, with its stack, so that the safety net sees it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _ = Dispatcher.BeginInvoke(() => ExceptionDispatchInfo.Capture(ex).Throw());
        }
        finally
        {
            // The window has closed by now when the flow ended in a close (the service has read the flag in Closed); when the user cancelled, it stays and a later "Close project" is not a direct close.
            _closeFlowRunning = false;
            _closeRequestedByUser = false;
        }
    }
}
