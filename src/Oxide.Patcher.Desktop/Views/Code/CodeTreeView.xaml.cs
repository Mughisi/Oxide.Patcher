using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The tree of the game's code; its data context is the <see cref="CodeBrowserViewModel"/>. The code behind is view plumbing only: it turns Enter, F12 and a double click on a row into the open
/// command, selects the row a right click is on, and shows no context menu away from the rows.
/// </summary>
internal sealed partial class CodeTreeView
{
    /// <summary>
    /// Creates the tree.
    /// </summary>
    public CodeTreeView() => InitializeComponent();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.F12 && e.OriginalSource is TreeViewItem { DataContext: CodeNodeViewModel node })
        {
            Open(node);
            e.Handled = true;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Every row around the one that was clicked raises the event too: only the one the click was on counts, and the chevron is not part of it.
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is { DataContext: CodeNodeViewModel node })
        {
            Open(node);
        }
    }

    private void OnRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource) is { } row)
        {
            row.IsSelected = true;
            _ = row.Focus();
        }
    }

    // The menu is about the selected node: away from a row it would be about one that was not pointed at.
    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e) => e.Handled = RowAt(e.OriginalSource) is null;

    /// <summary>
    /// The row an element is in; null outside the rows and on a chevron.
    /// </summary>
    private static TreeViewItem? RowAt(object? source)
    {
        for (var element = source as DependencyObject; element is not null; element = System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            switch (element)
            {
                case ToggleButton:
                    return null;
                case TreeViewItem row:
                    return row;
            }
        }

        return null;
    }

    private void Open(CodeNodeViewModel node)
    {
        if (DataContext is CodeBrowserViewModel browser && browser.OpenCommand.CanExecute(node))
        {
            browser.OpenCommand.Execute(node);
        }
    }
}
