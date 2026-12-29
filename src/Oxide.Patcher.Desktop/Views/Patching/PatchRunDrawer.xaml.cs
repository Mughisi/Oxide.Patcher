using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Desktop.Commands;

namespace Oxide.Patcher.Desktop.Views.Patching;

/// <summary>
/// The bottom drawer of the editor with the results of the patch run. The code behind keeps <see cref="IsOpen"/> (the window follows <see cref="IsOpenChanged"/>) and the tab
/// in front, and handles opening a hook and copying from the rows.
/// <para>
/// The drawer opens by itself when a run starts, and when one ends with problems or an error. A run that ends without problems does not open a drawer the user closed.
/// </para>
/// </summary>
internal sealed partial class PatchRunDrawer
{
    /// <summary>
    /// Identifies <see cref="IsOpen"/>.
    /// </summary>
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(PatchRunDrawer), new PropertyMetadata(false, OnIsOpenChanged));

    // What the band under the strip has to leave: the strip and the band's own padding and border, and then a few lines of the log. It is never less than a line.
    private const double _bandChrome = 47;
    private const double _logMinimum = 64;
    private const double _bandMinimum = 18;

    private PatchRunViewModel? _run;
    private PatchRunState _state;

    /// <summary>
    /// Creates the drawer, closed.
    /// </summary>
    public PatchRunDrawer()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>
    /// Raised after <see cref="IsOpen"/> changed.
    /// </summary>
    public event EventHandler? IsOpenChanged;

    /// <summary>
    /// Whether the drawer is open. The window shows and hides its strip of the layout when this changes; the state is kept while the window lives.
    /// </summary>
    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    /// <summary>
    /// The tab that is in front.
    /// </summary>
    public PatchDrawerTab SelectedTab =>
        ProblemsTab.IsChecked == true ? PatchDrawerTab.Problems : VerifierTab.IsChecked == true ? PatchDrawerTab.Verifier : PatchDrawerTab.Log;

    /// <summary>
    /// Writes text to the clipboard (Copy). Replaceable so that a test does not touch the user's clipboard.
    /// </summary>
    public Action<string> SetClipboardText { get; set; } = WriteToClipboard;

    /// <summary>
    /// Opens the drawer with a tab in front.
    /// </summary>
    /// <param name="tab">The tab.</param>
    public void Show(PatchDrawerTab tab)
    {
        TabOf(tab).IsChecked = true;
        IsOpen = true;
    }

    /// <summary>
    /// Closes the drawer.
    /// </summary>
    public void Close() => IsOpen = false;

    /// <inheritdoc />
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (sizeInfo.HeightChanged)
        {
            BandScroll.MaxHeight = Math.Max(_bandMinimum, sizeInfo.NewSize.Height - _bandChrome - _logMinimum);
        }
    }

    private RadioButton TabOf(PatchDrawerTab tab) => tab switch
    {
        PatchDrawerTab.Problems => ProblemsTab,
        PatchDrawerTab.Verifier => VerifierTab,
        _ => LogTab,
    };

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((PatchRunDrawer)d).IsOpenChanged?.Invoke(d, EventArgs.Empty);

    private static void WriteToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            // Another program has the clipboard open; the user can copy again.
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_run is { } old)
        {
            old.PropertyChanged -= OnRunChanged;
        }

        _run = e.NewValue as PatchRunViewModel;
        _state = _run?.State ?? PatchRunState.None;
        if (_run is { } run)
        {
            run.PropertyChanged += OnRunChanged;
        }
    }

    private void OnRunChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PatchRunViewModel.State) || _run is not { } run)
        {
            return;
        }

        var previous = _state;
        _state = run.State;
        switch (run.State)
        {
            case PatchRunState.Running:
                IsOpen = true;
                break;
            case PatchRunState.Failed:
                Show(PatchDrawerTab.Log);
                break;

            // Stale: the project was edited while the run went; it still ended just now.
            case PatchRunState.Completed or PatchRunState.Stale when previous == PatchRunState.Running:
                var tab = run.ProblemRows.Count > 0 ? PatchDrawerTab.Problems : PatchDrawerTab.Log;
                if (run.Problems > 0)
                {
                    Show(tab);
                }
                else
                {
                    TabOf(tab).IsChecked = true;
                }

                break;
            default:
                break;
        }
    }

    // The full text of a long reason or message is the tooltip. A TextBlock as the tooltip wraps (a string would run off the screen on one line).
    private void OnLongTextLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock block)
        {
            block.ToolTip = new TextBlock { Text = block.Text, MaxWidth = 560, TextWrapping = TextWrapping.Wrap };
        }
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && GoToHook(item.DataContext))
        {
            e.Handled = true;
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem item && GoToHook(item.DataContext))
        {
            e.Handled = true;
        }
    }

    // A problem of a hook goes to it; one that is about no hook goes nowhere. Returns whether there was a hook to go to.
    private bool GoToHook(object? row)
    {
        if (row is not PatchProblem { Hook: { } target } || _run is null)
        {
            return false;
        }

        _run.GoToHookCommand.Execute(target);

        return true;
    }

    private void OnCopyCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is ListBox { SelectedItem: not null };
        e.Handled = true;
    }

    private void OnCopyExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        // One row a line: its parts separated by a tab.
        if ((sender as ListBox)?.SelectedItem is PatchProblem row)
        {
            SetClipboardText($"{row.Title}\t{row.Text}");
        }

        e.Handled = true;
    }
}
