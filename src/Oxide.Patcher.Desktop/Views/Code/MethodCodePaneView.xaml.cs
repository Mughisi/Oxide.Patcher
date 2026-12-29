using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Models;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The decompiled code and the original IL of a method; its data context is the <see cref="MethodCodeViewModel"/>. The code behind places the two halves, keeps the share the
/// user chose, hands on the lines the user picks and scrolls to the hook when there is a new viewer or place; otherwise the scroll position is the user's.
/// </summary>
internal sealed partial class MethodCodePaneView
{
    /// <summary>
    /// The smallest part of the room that the code or the IL has while both are shown.
    /// </summary>
    private const double _smallestShare = 0.15;

    /// <summary>
    /// The width, or the height, of the splitter between the code and the IL.
    /// </summary>
    private const double _splitterSize = 5;

    /// <summary>
    /// Identifies <see cref="Stacked"/>.
    /// </summary>
    public static readonly DependencyProperty StackedProperty = DependencyProperty.Register(
        nameof(Stacked), typeof(bool), typeof(MethodCodePaneView), new FrameworkPropertyMetadata(false, static (d, _) => ((MethodCodePaneView)d).PlaceHalves()));

    // Follows the viewer's choice, so that the halves are placed again when it changes.
    private static readonly DependencyProperty _modeProperty = DependencyProperty.Register(
        "ShownMode", typeof(CodePaneMode), typeof(MethodCodePaneView), new FrameworkPropertyMetadata(CodePaneMode.Both, static (d, _) => ((MethodCodePaneView)d).PlaceHalves()));

    private MethodCodeViewModel? _viewer;

    // Where the lines of a hook without a line of its own were brought into view last.
    private int? _drawnAt;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public MethodCodePaneView()
    {
        InitializeComponent();
        _ = SetBinding(_modeProperty, new Binding(nameof(MethodCodeViewModel.Mode)) { FallbackValue = CodePaneMode.Both });

        // The remarks never take more than a quarter of a low pane.
        SizeChanged += (_, e) => Remarks.MaxHeight = Math.Min(110, e.NewSize.Height / 4);
        Halves.SizeChanged += (_, _) => LimitHalves();

        // Bubbling, after the splitter itself has moved: a drag, and the arrow keys (which it marks as handled).
        Splitter.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler((_, _) => RememberShare()), handledEventsToo: true);
        Splitter.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => RememberShare()), handledEventsToo: true);
        Loaded += (_, _) => PlaceHalves();
        PlaceHalves();
        DataContextChanged += (_, _) =>
        {
            Detach();
            if (IsLoaded)
            {
                Attach();
            }
        };
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    /// <summary>
    /// Whether the code is above the IL instead of beside it.
    /// </summary>
    public bool Stacked
    {
        get => (bool)GetValue(StackedProperty);
        set => SetValue(StackedProperty, value);
    }

    private CodePaneMode ShownMode => (CodePaneMode)GetValue(_modeProperty);

    // With both halves shown they are the first and the last of three rows (Stacked) or columns, with the splitter in the middle one; one half alone has the first row and column, which take all.
    private void PlaceHalves()
    {
        var mode = ShownMode;
        var both = mode == CodePaneMode.Both;
        var share = LayoutChoices.CodeShare(Window.GetWindow(this));
        var first = new GridLength(share, GridUnitType.Star);
        var last = new GridLength(1 - share, GridUnitType.Star);
        var all = new GridLength(1, GridUnitType.Star);
        var none = new GridLength(0);

        FirstRow.MinHeight = LastRow.MinHeight = 0;
        FirstColumn.MinWidth = LastColumn.MinWidth = 0;
        FirstRow.Height = both && Stacked ? first : all;
        LastRow.Height = both && Stacked ? last : none;
        FirstColumn.Width = both && !Stacked ? first : all;
        LastColumn.Width = both && !Stacked ? last : none;

        Grid.SetRow(IlHalf, both && Stacked ? 2 : 0);
        Grid.SetColumn(IlHalf, both && !Stacked ? 2 : 0);
        CodeHalf.Visibility = mode == CodePaneMode.Il ? Visibility.Collapsed : Visibility.Visible;
        IlHalf.Visibility = mode == CodePaneMode.Code ? Visibility.Collapsed : Visibility.Visible;

        Splitter.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        Splitter.ResizeDirection = Stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        Splitter.Width = Stacked ? double.NaN : _splitterSize;
        Splitter.Height = Stacked ? _splitterSize : double.NaN;
        Grid.SetRow(Splitter, Stacked ? 1 : 0);
        Grid.SetColumn(Splitter, Stacked ? 0 : 1);

        LimitHalves();
    }

    // The splitter stops at the minimum of a row or column, so the limits of the share are minimums, which follow the size of the pane.
    private void LimitHalves()
    {
        if (ShownMode != CodePaneMode.Both)
        {
            return;
        }

        var smallest = Math.Floor(_smallestShare * Math.Max(0, (Stacked ? Halves.ActualHeight : Halves.ActualWidth) - _splitterSize));
        if (Stacked)
        {
            FirstRow.MinHeight = LastRow.MinHeight = smallest;
        }
        else
        {
            FirstColumn.MinWidth = LastColumn.MinWidth = smallest;
        }
    }

    // The splitter gives both rows or columns a share of the room (their star values); what the code has of it is kept for the next view.
    private void RememberShare()
    {
        var (first, last) = Stacked ? (FirstRow.Height, LastRow.Height) : (FirstColumn.Width, LastColumn.Width);
        if (first.IsStar && last.IsStar && first.Value + last.Value > 0)
        {
            LayoutChoices.SetCodeShare(Window.GetWindow(this), first.Value / (first.Value + last.Value));
        }
    }

    private void Attach()
    {
        if (_viewer is null && DataContext is MethodCodeViewModel viewer)
        {
            _viewer = viewer;
            viewer.PropertyChanged += OnViewerPropertyChanged;

            // Later: the code view may still have the text of the viewer before this one.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowPlace);
            ScheduleShowAdded();
        }
    }

    private void Detach()
    {
        if (_viewer is not null)
        {
            _viewer.PropertyChanged -= OnViewerPropertyChanged;
            _viewer = null;
            _drawnAt = null;
        }
    }

    /// <summary>
    /// Scrolls the code of a viewer that is new here to where its hook is, on its injection line or in front of another one, or to the top. A selected line is brought
    /// into view by the code view itself.
    /// </summary>
    private void ShowPlace()
    {
        if (_viewer is { } viewer)
        {
            // Also with a selected line, which keeps the view where it is: these lines are no news later.
            _drawnAt = viewer.DrawnLine;
            if (viewer.SelectedLine == 0)
            {
                Code.ScrollToLine(viewer.InjectionLine ?? viewer.DrawnLine ?? 1);
            }
        }
    }

    private void OnViewerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MethodCodeViewModel.InjectionLine) && _viewer?.InjectionLine is { } line)
        {
            // The hook has been elsewhere: lines drawn at the old place again are to be looked at again.
            _drawnAt = null;
            Code.ScrollToLine(line);
        }
        else if (e.PropertyName == nameof(MethodCodeViewModel.State) && _viewer?.State == CodeViewState.Loading)
        {
            _drawnAt = null;
        }
        else if (e.PropertyName == nameof(MethodCodeViewModel.DrawnLine) && _viewer?.DrawnLine is { } drawn && drawn != _drawnAt)
        {
            // Only to a new place: the lines go and come again while what the hook adds is being made, which moves nothing.
            _drawnAt = drawn;

            // Later: the code view does not have the lines yet.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Code.ScrollToLine(drawn));
        }
        else if (e.PropertyName == nameof(MethodCodeViewModel.After))
        {
            ScheduleShowAdded();
        }
    }

    private void OnLineActivated(object? sender, CodeLineEventArgs e)
    {
        Listing.ClearSelection();
        _viewer?.SelectLineCommand.Execute(e.Line);
    }

    private void OnLineHookRequested(object? sender, CodeLineEventArgs e) => _viewer?.HookAtLineCommand.Execute(e.Line);

    // The views of After come with the first one to show, and stay for the next: of the same hook as it is changed, or of another tab's.
    private void OnAfterCodeLoaded(object sender, RoutedEventArgs e) => ShowAdded((CodeView)sender);

    private void OnAfterListingLoaded(object sender, RoutedEventArgs e) => ShowAdded((MethodListingView)sender);

    // Later: the views that stay may still show the After before this one.
    private void ScheduleShowAdded() =>
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (FindIn<CodeView>(AfterCode) is { } code)
            {
                ShowAdded(code);
            }

            if (FindIn<MethodListingView>(AfterListing) is { } listing)
            {
                ShowAdded(listing);
            }
        });

    private void ShowAdded(CodeView code)
    {
        if (_viewer?.After?.FirstAddedLine is { } line)
        {
            code.ScrollToLine(line);
        }
    }

    private void ShowAdded(MethodListingView listing)
    {
        if (_viewer?.After?.FirstAddedRow is { } row)
        {
            listing.ScrollTo(row);
        }
    }

    private static T? FindIn<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if ((child as T ?? FindIn<T>(child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private void OnAfterLineActivated(object? sender, CodeLineEventArgs e) => _viewer?.After?.SelectLineCommand.Execute(e.Line);
}
