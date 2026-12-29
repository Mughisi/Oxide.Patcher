using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Grouping;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// The hook list; its data context is the <see cref="HookListViewModel"/>. The code behind groups the rows by file and category (collapse state in <see cref="HookGroupState"/>),
/// scrolls the selected row into view, handles the keys of the headers and the search box (<see cref="FocusSearch"/>), redraws the elbows of nested rows and turns Enter
/// and a double click on a row into <see cref="OpenCommand"/>.
/// </summary>
internal sealed partial class HookListView
{
    /// <summary>
    /// Identifies <see cref="OpenCommand"/>.
    /// </summary>
    public static readonly DependencyProperty OpenCommandProperty = DependencyProperty.Register(nameof(OpenCommand), typeof(ICommand), typeof(HookListView));

    /// <summary>
    /// Identifies <see cref="ShowCodeCommand"/>.
    /// </summary>
    public static readonly DependencyProperty ShowCodeCommandProperty = DependencyProperty.Register(nameof(ShowCodeCommand), typeof(ICommand), typeof(HookListView));

    /// <summary>
    /// Identifies <see cref="RowsVersion"/>.
    /// </summary>
    public static readonly DependencyProperty RowsVersionProperty = DependencyProperty.Register(nameof(RowsVersion), typeof(int), typeof(HookListView));

    private bool _rowsChanged;

    /// <summary>
    /// Creates the list.
    /// </summary>
    public HookListView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Every way a row can get another row above it (a filter, a search, a sort key that changed) is a change of the view the list shows.
        ((INotifyCollectionChanged)List.Items).CollectionChanged += OnRowsChanged;
    }

    /// <summary>
    /// Opens the tab of a hook (the shell's <c>OpenHookCommand</c>); its parameter is the <c>HookId</c> of the row.
    /// </summary>
    public ICommand? OpenCommand
    {
        get => (ICommand?)GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    /// <summary>
    /// Shows the code of the method of a hook (the shell's <c>ShowHookCodeCommand</c>), from the context menu; its parameter is the <c>HookId</c> of the selected row.
    /// </summary>
    public ICommand? ShowCodeCommand
    {
        get => (ICommand?)GetValue(ShowCodeCommandProperty);
        set => SetValue(ShowCodeCommandProperty, value);
    }

    /// <summary>
    /// Counts the changes of the rows on show, for what is drawn from a row's neighbours.
    /// </summary>
    public int RowsVersion
    {
        get => (int)GetValue(RowsVersionProperty);
        private set => SetValue(RowsVersionProperty, value);
    }

    /// <summary>
    /// Puts the keyboard in the search box, with its text selected.
    /// </summary>
    public void FocusSearch()
    {
        _ = SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // The rows are grouped by file (the assembly), then by category, and sorted; the groups are of the view only: Items stays flat and in project order.
        if (e.NewValue is HookListViewModel list)
        {
            HookListGrouping.Configure(CollectionViewSource.GetDefaultView(list.Items), list.Groups);
        }
    }

    // Once after a run of changes, when the list has all of them.
    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_rowsChanged)
        {
            return;
        }

        _rowsChanged = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            _rowsChanged = false;
            RowsVersion++;
        });
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is { } selected)
        {
            List.ScrollIntoView(selected);
        }
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0 && DataContext is HookListViewModel list)
        {
            list.SearchText = string.Empty;
            e.Handled = true;
        }
    }

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter && e.OriginalSource is ToggleButton { TemplatedParent: Expander group })
        {
            // A header: Space and Enter open or close its group (while a search shows every group open this changes nothing: the state ignores it).
            group.IsExpanded = !group.IsExpanded;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.OriginalSource is ListBoxItem { DataContext: HookListItemViewModel row })
        {
            Open(row);
            e.Handled = true;
        }
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: HookListItemViewModel row })
        {
            Open(row);
            e.Handled = true;
        }
    }

    private void Open(HookListItemViewModel row)
    {
        if (OpenCommand is { } command && command.CanExecute(row.Id))
        {
            command.Execute(row.Id);
        }
    }
}
