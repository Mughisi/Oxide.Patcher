using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The results of the search of the game's code; its data context is the <see cref="CodeBrowserViewModel"/>. The code behind is view plumbing only: it keeps a result selected, turns Enter, F12 and
/// a double click into the open command, and lets the search box hand the keyboard or Enter over.
/// </summary>
internal sealed partial class CodeSearchResultsView
{
    /// <summary>
    /// Creates the list.
    /// </summary>
    public CodeSearchResultsView()
    {
        InitializeComponent();

        // The best match is selected, so that Enter opens what stands out.
        ((INotifyCollectionChanged)List.Items).CollectionChanged += (_, _) =>
        {
            if (List.SelectedIndex < 0 && List.Items.Count > 0)
            {
                List.SelectedIndex = 0;
            }
        };
    }

    /// <summary>
    /// Opens the selected result; does nothing when there is none.
    /// </summary>
    public void OpenSelected() => Open(List.SelectedItem);

    /// <summary>
    /// Puts the keyboard on the selected result; false when there is none.
    /// </summary>
    public bool FocusSelected()
    {
        if (List.SelectedItem is not { } selected)
        {
            return false;
        }

        List.ScrollIntoView(selected);
        List.UpdateLayout();

        return List.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem row && row.Focus();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.F12 && e.OriginalSource is ListBoxItem row)
        {
            Open(row.DataContext);
            e.Handled = true;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is System.Windows.DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem row)
        {
            Open(row.DataContext);
        }
    }

    // The menu is about the selected result: away from a row there is none.
    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e) =>
        e.Handled = e.OriginalSource is not System.Windows.DependencyObject source || ItemsControl.ContainerFromElement(List, source) is not ListBoxItem;

    private void Open(object? result)
    {
        if (result is not null && DataContext is CodeBrowserViewModel browser && browser.OpenCommand.CanExecute(result))
        {
            browser.OpenCommand.Execute(result);
        }
    }
}
