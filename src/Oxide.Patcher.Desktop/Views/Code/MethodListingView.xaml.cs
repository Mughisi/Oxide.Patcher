using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The original-IL viewer; its data context is the <see cref="MethodListingViewModel"/>. The code behind is view plumbing: it scrolls to a row, hands on the row the user moves to or clicks, and copies the selected
/// rows. The viewer may ask for a scroll (<see cref="MethodListingViewModel.ScrollToIndex"/>) before this view exists, or before its list has been laid out, so a request is kept until the
/// list can act on it, and the view also asks for the row that matters (of the selected statement, or the injection row) when it gets a viewer.
/// </summary>
internal sealed partial class MethodListingView
{
    /// <summary>
    /// Identifies <see cref="HighlightedRows"/>.
    /// </summary>
    public static readonly DependencyProperty HighlightedRowsProperty = DependencyProperty.Register(nameof(HighlightedRows), typeof((int From, int To)?), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="SelectRowCommand"/>.
    /// </summary>
    public static readonly DependencyProperty SelectRowCommandProperty = DependencyProperty.Register(nameof(SelectRowCommand), typeof(ICommand), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="PickRowCommand"/>.
    /// </summary>
    public static readonly DependencyProperty PickRowCommandProperty = DependencyProperty.Register(nameof(PickRowCommand), typeof(ICommand), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="ShownElsewhere"/>.
    /// </summary>
    public static readonly DependencyProperty ShownElsewhereProperty = DependencyProperty.Register(nameof(ShownElsewhere), typeof(string), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="RowAction"/>.
    /// </summary>
    public static readonly DependencyProperty RowActionProperty = DependencyProperty.Register(nameof(RowAction), typeof(object), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="RowActionTemplate"/>.
    /// </summary>
    public static readonly DependencyProperty RowActionTemplateProperty = DependencyProperty.Register(nameof(RowActionTemplate), typeof(DataTemplate), typeof(MethodListingView));

    /// <summary>
    /// Identifies <see cref="OpenHookCommand"/>.
    /// </summary>
    public static readonly DependencyProperty OpenHookCommandProperty = DependencyProperty.Register(nameof(OpenHookCommand), typeof(ICommand), typeof(MethodListingView));

    private MethodListingViewModel? _viewer;
    private int? _pendingScroll;

    // The row the left button went down on; a click is a release on the same one.
    private ListBoxItem? _pressed;

    // The row under the second press of a double click, which is on the one selected row.
    private ListBoxItem? _pressedTwice;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public MethodListingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        Rows.SizeChanged += (_, _) => ScheduleScroll();
        Rows.IsVisibleChanged += (_, _) => ScheduleScroll();
        Rows.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnRowsRelease), handledEventsToo: true);
    }

    /// <summary>
    /// The first and last row (both included) to tint: the instructions of the statement that is selected in the code; null for none.
    /// </summary>
    public (int From, int To)? HighlightedRows
    {
        get => ((int From, int To)?)GetValue(HighlightedRowsProperty);
        set => SetValue(HighlightedRowsProperty, value);
    }

    /// <summary>
    /// Runs with the <see cref="ListedInstructionRow"/> the user moves to or clicks. Several selected rows are a selection to copy and run nothing.
    /// </summary>
    public ICommand? SelectRowCommand
    {
        get => (ICommand?)GetValue(SelectRowCommandProperty);
        set => SetValue(SelectRowCommandProperty, value);
    }

    /// <summary>
    /// Runs, without a parameter, on a double click on a row, after that row was handed to <see cref="SelectRowCommand"/>.
    /// </summary>
    public ICommand? PickRowCommand
    {
        get => (ICommand?)GetValue(PickRowCommandProperty);
        set => SetValue(PickRowCommandProperty, value);
    }

    /// <summary>
    /// What "Open" in the header of a hook runs, with the hook's id as its parameter.
    /// </summary>
    public ICommand? OpenHookCommand
    {
        get => (ICommand?)GetValue(OpenHookCommandProperty);
        set => SetValue(OpenHookCommandProperty, value);
    }

    /// <summary>
    /// A remark that is on the screen already: the viewer's message is not shown above the rows when it says the same.
    /// </summary>
    public string? ShownElsewhere
    {
        get => (string?)GetValue(ShownElsewhereProperty);
        set => SetValue(ShownElsewhereProperty, value);
    }

    /// <summary>
    /// What the button at the right of the selected row works with (the data of <see cref="RowActionTemplate"/>); null shows none.
    /// </summary>
    public object? RowAction
    {
        get => GetValue(RowActionProperty);
        set => SetValue(RowActionProperty, value);
    }

    /// <summary>
    /// The look of what stands at the right of the one selected row, while it is part of what is selected in the code; null shows nothing.
    /// </summary>
    public DataTemplate? RowActionTemplate
    {
        get => (DataTemplate?)GetValue(RowActionTemplateProperty);
        set => SetValue(RowActionTemplateProperty, value);
    }

    /// <summary>
    /// The modifier keys held during a click; a test, which must not depend on the keyboard of the machine, replaces it.
    /// </summary>
    internal Func<ModifierKeys> PointerModifiers { get; set; } = static () => Keyboard.Modifiers;

    /// <summary>
    /// Writes text to the clipboard (Ctrl+C on selected rows). Replaceable so that a test does not touch the user's clipboard.
    /// </summary>
    public Action<string> SetClipboardText { get; set; } = WriteToClipboard;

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

    /// <summary>
    /// Brings the row of an instruction into view, once the list can act on it.
    /// </summary>
    internal void ScrollTo(int index)
    {
        _pendingScroll = index;
        ScheduleScroll();
    }

    /// <summary>
    /// Deselects the rows, so that the row picked last can be picked again after something else was selected in the code.
    /// </summary>
    public void ClearSelection() => Rows.UnselectAll();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Detach();
        if (IsLoaded)
        {
            Attach();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Attach();

    private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

    private void Attach()
    {
        if (_viewer is null && DataContext is MethodListingViewModel viewer)
        {
            _viewer = viewer;
            viewer.ScrollToIndex += OnScrollToIndex;

            // The rows may have been loaded, and the request to scroll raised, before this view had the viewer. Later: the bindings may not have followed yet.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowPlace);
        }
    }

    private void Detach()
    {
        if (_viewer is not null)
        {
            _viewer.ScrollToIndex -= OnScrollToIndex;
            _viewer = null;
        }

        _pendingScroll = null;
    }

    private void ShowPlace()
    {
        if (_viewer is { State: MethodListingState.Ready } viewer && (HighlightedRows?.From ?? viewer.InjectionIndex) is { } index)
        {
            _pendingScroll = index;
            ScheduleScroll();
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => HandOnSelection();

    // A press on the button of a row is the button's own.
    private void OnRowsPress(object sender, MouseButtonEventArgs e)
    {
        _pressed = PointerModifiers() == ModifierKeys.None && !IsOnButton(e.OriginalSource) ? RowOf(e.OriginalSource) : null;
        _pressedTwice = e.ClickCount == 2 && Rows.SelectedItems.Count == 1 ? _pressed : null;

        // A double click is on one row, that of its first press. The selected row may be taller than it was before that press, or another one shorter, so that by the second the rows have moved.
        if (e.ClickCount > 1 && _pressed is { IsSelected: false } && Rows.SelectedItems.Count == 1)
        {
            _pressed = null;
            e.Handled = true;
        }
    }

    private static bool IsOnButton(object source)
    {
        for (var element = source as DependencyObject; element is System.Windows.Media.Visual; element = System.Windows.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    // A click on the row that is selected already changes no selection, and the code may show another line by now: the click says the row again.
    private void OnRowsRelease(object sender, MouseButtonEventArgs e)
    {
        var pressed = _pressed;
        var twice = _pressedTwice;
        _pressed = null;
        _pressedTwice = null;
        if (twice is not null)
        {
            // Dragged to another row it is no click on either.
            if (!ReferenceEquals(twice, RowOf(e.OriginalSource)))
            {
                return;
            }

            HandOnSelection();
            if (Rows.SelectedItems.Count == 1 && PickRowCommand is { } pick && pick.CanExecute(null))
            {
                pick.Execute(null);
            }
        }
        else if (pressed is not null && ReferenceEquals(pressed, RowOf(e.OriginalSource)))
        {
            HandOnSelection();
        }
    }

    private void OnRowsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            HandOnSelection();
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && Rows.SelectedItems.Count > 1)
        {
            // Several rows are a selection to copy and none has the button, so the shortcut of the button must not use the row that was selected alone before.
            e.Handled = true;
        }
    }

    private void HandOnSelection()
    {
        if (Rows.SelectedItems.Count == 1)
        {
            SelectRowCommand?.Execute(Rows.SelectedItem);
        }
    }

    // The row an element is part of; null for one that is in no row (the scroll bar).
    private ListBoxItem? RowOf(object source) => source is DependencyObject element ? ItemsControl.ContainerFromElement(Rows, element) as ListBoxItem : null;

    // A row that grew by the line of its button where it was the last on the screen: all of it is brought into view. A row realized by scrolling has no earlier height, and is left alone.
    private void OnRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListBoxItem { IsSelected: true } row || e.PreviousSize.Height <= 0 || e.NewSize.Height <= e.PreviousSize.Height)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var top = row.IsVisible && Rows.IsAncestorOf(row) ? row.TranslatePoint(default, Rows).Y : -1;
            if (top >= 0 && top < Rows.ActualHeight && top + row.ActualHeight > Rows.ActualHeight)
            {
                row.BringIntoView();
            }
        });
    }

    private void OnScrollToIndex(object? sender, int index)
    {
        _pendingScroll = index;
        ScheduleScroll();
    }

    /// <summary>
    /// Tries to scroll once the layout of the moment is done (a request can come from inside a layout pass), and keeps the request while the list cannot act on it.
    /// </summary>
    private void ScheduleScroll()
    {
        if (_pendingScroll is not null)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollToPending);
        }
    }

    private void ScrollToPending()
    {
        if (_pendingScroll is not { } index || !Rows.IsLoaded || !Rows.IsVisible || Rows.ActualHeight <= 0 || PositionOfRow(index) is not { } position)
        {
            return;
        }

        _pendingScroll = null;
        Rows.ScrollIntoView(Rows.Items[position]);
        Rows.UpdateLayout();

        // Not at the edge of the list: with the row in the middle the rows around the injection point show too.
        if (FindScrollViewer(Rows) is { CanContentScroll: true, ViewportHeight: > 0 } scroll)
        {
            scroll.ScrollToVerticalOffset(Math.Max(0, position - (scroll.ViewportHeight / 2)));
            Rows.UpdateLayout();
        }
    }

    // Where in the list the row of an instruction is: headers and inserted instructions come between them.
    private int? PositionOfRow(int index)
    {
        for (var position = Math.Max(0, index); position < Rows.Items.Count; position++)
        {
            if (Rows.Items[position] is ListedInstructionRow row && row.Index == index)
            {
                return position;
            }
        }

        return null;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScrollViewer(child) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }

    private void OnCopyCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = Rows.SelectedItems.Count > 0;
        e.Handled = true;
    }

    private void OnCopyExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        // In list order, one row a line: index, offset, opcode and operand, separated by tabs. The index comes first, so a pasted listing shows the numbers the hook editor takes.
        // A header is not an instruction.
        var positions = new Dictionary<object, int>(Rows.Items.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < Rows.Items.Count; i++)
        {
            positions[Rows.Items[i]] = i;
        }

        var lines = Rows.SelectedItems.Cast<ListedInstructionRow>()
            .Where(static row => row.Kind != IlRowKind.HookHeader)
            .OrderBy(row => positions[row])
            .Select(static row => $"{row.NumberText}\t{row.OffsetText}\t{row.OpCode}\t{row.Operand}".TrimEnd('\t'));
        SetClipboardText(string.Join(Environment.NewLine, lines));
        e.Handled = true;
    }
}
