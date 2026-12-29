using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// The header of a hook's tab: the hook, its actions, the delete bar and the read-only and detached notices; the data context is the editor view-model. The code behind moves the
/// focus (to Keep when the delete bar opens, and back to the button that asked when it closes with the keyboard in it) and gives "Save to" a line of its own in a narrow tab.
/// </summary>
internal sealed partial class HookHeaderView
{
    // What the method the hook is on keeps at least, beside "Save to" and the choice of the kind.
    private const double _smallestTarget = 120;

    /// <summary>
    /// Identifies <see cref="SaveCommand"/>.
    /// </summary>
    public static readonly DependencyProperty SaveCommandProperty = DependencyProperty.Register(nameof(SaveCommand), typeof(ICommand), typeof(HookHeaderView));

    /// <summary>
    /// Creates the view.
    /// </summary>
    public HookHeaderView() => InitializeComponent();

    /// <summary>
    /// Saves the project: what the Save button runs.
    /// </summary>
    public ICommand? SaveCommand
    {
        get => (ICommand?)GetValue(SaveCommandProperty);
        set => SetValue(SaveCommandProperty, value);
    }

    // By the widths alone, which no line of its own changes, so that this settles.
    private void OnTargetRowChanged(object sender, SizeChangedEventArgs e)
    {
        var below = SaveToRow.IsVisible && TargetRow.ActualWidth < _smallestTarget + SaveToRow.DesiredSize.Width + Kinds.DesiredSize.Width;
        Grid.SetRow(SaveToRow, below ? 1 : 0);
        Grid.SetColumn(SaveToRow, below ? 0 : 1);
        Grid.SetColumnSpan(SaveToRow, below ? 3 : 1);
        SaveToRow.HorizontalAlignment = below ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        SaveToRow.Margin = below ? new Thickness(0, 6, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private void OnDeleteBarVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            // The bar is not laid out yet, so the button cannot take the focus in this call.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => KeepButton.Focus());
        }
        else if (DeleteBar.IsKeyboardFocusWithin)
        {
            _ = AskButton.Focus();
        }
    }
}
