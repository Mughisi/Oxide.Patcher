using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The tab of a type; its data context is the <see cref="TypeInfoViewModel"/>. The code behind is view plumbing only: it turns Enter, F12 and a double click on a member into the open command, and
/// hands the wheel to the page when a member list cannot scroll further.
/// </summary>
internal sealed partial class TypeTabView
{
    /// <summary>
    /// Creates the view.
    /// </summary>
    public TypeTabView()
    {
        InitializeComponent();

        // The view is kept from one type tab to the next: each starts at its top.
        DataContextChanged += (_, _) => Page.ScrollToHome();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.F12 && e.OriginalSource is ListViewItem row)
        {
            Open(row.DataContext);
            e.Handled = true;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && sender is ListView list && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListViewItem row)
        {
            Open(row.DataContext);
        }
    }

    private void Open(object? member)
    {
        if (member is TypeMemberViewModel target && DataContext is TypeInfoViewModel type && type.OpenCommand.CanExecute(target))
        {
            type.OpenCommand.Execute(target);
        }
    }

    // A list takes the wheel even when it is at its end, which would leave the page stuck under the pointer.
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ListView list || ScrollerOf(list) is not { } scroller)
        {
            return;
        }

        var atEnd = e.Delta > 0 ? scroller.VerticalOffset <= 0 : scroller.VerticalOffset >= scroller.ScrollableHeight;
        if (atEnd)
        {
            e.Handled = true;
            Page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = list });
        }
    }

    private static ScrollViewer? ScrollerOf(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroller)
            {
                return scroller;
            }

            if (ScrollerOf(child) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }
}
