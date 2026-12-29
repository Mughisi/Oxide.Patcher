using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Review;
using Oxide.Patcher.Desktop.Controls;

namespace Oxide.Patcher.Desktop.Views.Review;

/// <summary>
/// The content of the tab of the review after a game update. The code behind puts the list of hooks above the selected one where the tab is too narrow for both side by
/// side, writes back what the user picks in the lists, brings the change of the compared code into view, and gives the keyboard focus back after a check took it.
/// </summary>
internal sealed partial class UpdateReviewView
{
    private const double _sideBySide = 640;
    private const double _listWidth = 300;
    private const double _leastList = 138;

    // How far the page moves for one unit of the wheel: as far as a scroll viewer does.
    private const double _wheelStep = 0.4;

    /// <summary>
    /// Identifies <see cref="PatchRun"/>.
    /// </summary>
    public static readonly DependencyProperty PatchRunProperty = DependencyProperty.Register(nameof(PatchRun), typeof(PatchRunViewModel), typeof(UpdateReviewView));

    private UpdateReviewViewModel? _review;
    private double _placedWidth = double.NaN;

    // What in the view had the keyboard focus last; null once the focus went to another part of the application.
    private IInputElement? _lastFocus;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public UpdateReviewView()
    {
        InitializeComponent();
        PageScroll.PreviewMouseWheel += OnPageWheel;

        // Followed only while shown: the review lives as long as the editor, the view as long as its tab is in front.
        DataContextChanged += (_, _) => Follow(IsLoaded ? DataContext as UpdateReviewViewModel : null);
        Loaded += (_, _) => Follow(DataContext as UpdateReviewViewModel);
        Unloaded += (_, _) =>
        {
            Follow(null);
            _lastFocus = null;
        };
        GotKeyboardFocus += (_, e) => _lastFocus = e.NewFocus;
        LostKeyboardFocus += (_, e) =>
        {
            // Not for focus that only fell away: to nothing, or to what holds the view, as when the focused control is disabled.
            if (e.NewFocus is Visual other && other != this && !IsAncestorOf(other) && !other.IsAncestorOf(this))
            {
                _lastFocus = null;
            }
        };
    }

    /// <summary>
    /// The patch run of the editor: what the Patch button of the empty review starts.
    /// </summary>
    public PatchRunViewModel? PatchRun
    {
        get => (PatchRunViewModel?)GetValue(PatchRunProperty);
        set => SetValue(PatchRunProperty, value);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        if (double.IsFinite(constraint.Width) && constraint.Width != _placedWidth)
        {
            _placedWidth = constraint.Width;
            Place(constraint.Width < _sideBySide);
        }

        return base.MeasureOverride(constraint);
    }

    private void Place(bool narrow)
    {
        ListColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(_listWidth);
        DetailColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        TopRow.Height = narrow ? new GridLength(_leastList) : new GridLength(1, GridUnitType.Star);
        BottomRow.Height = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ListPane.BorderThickness = narrow ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        Grid.SetColumn(Detail, narrow ? 0 : 1);
        Grid.SetRow(Detail, narrow ? 1 : 0);

        // The actions of the header go under the title where they would squeeze it away.
        Grid.SetRow(HeaderActions, narrow ? 1 : 0);
        Grid.SetColumn(HeaderActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(HeaderActions, narrow ? 2 : 1);

        // Side by side the list and the detail each scroll in the height of the tab. One above the other they are as high as they ask, and the whole page scrolls.
        Page.FitsContent = narrow;
        DetailScroll.VerticalScrollBarVisibility = narrow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        if (narrow)
        {
            DetailBody.ClearValue(FillOrScrollPanel.RoomProperty);
        }
        else
        {
            DetailBody.SetBinding(FillOrScrollPanel.RoomProperty, new Binding(nameof(ScrollViewer.ViewportHeight)) { Source = DetailScroll });
        }
    }

    private void Follow(UpdateReviewViewModel? review)
    {
        if (_review is not null)
        {
            _review.PropertyChanged -= OnReviewChanged;
        }

        _review = review;
        if (_review is not null)
        {
            _review.PropertyChanged += OnReviewChanged;
            ShowChange();
        }
    }

    private void OnReviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateReviewViewModel.CodeLines))
        {
            ShowChange();
        }
        else if (e.PropertyName == nameof(UpdateReviewViewModel.State) && _review?.State != ReviewState.Checking)
        {
            // After the rows of the result have their containers.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RestoreFocus);
        }
    }

    // A check disables the decisions and replaces the rows, and the focus that was on one of them falls away. Focus the user has put elsewhere is left there.
    private void RestoreFocus()
    {
        if (_lastFocus is null || !HasFocusFallenAway())
        {
            return;
        }

        var target = _lastFocus is UIElement { IsEnabled: true, IsVisible: true } last && IsAncestorOf(last)
            ? last
            : HookRows.SelectedItem is { } row ? HookRows.ItemContainerGenerator.ContainerFromItem(row) as UIElement : null;
        _ = target?.Focus();
    }

    // After the binding of the lines has run and the view has laid them out.
    private void ShowChange() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        Diff.SelectedLine = 0;
        Diff.ScrollToLine(_review?.CodeFocusLine ?? 1);
    });

    private bool HasFocusFallenAway() => Keyboard.FocusedElement switch
    {
        null => true,
        UIElement { IsEnabled: false } or UIElement { IsVisible: false } => true,
        Visual visual => visual.IsAncestorOf(this),
        _ => false,
    };

    // A part with nothing to scroll would still take the wheel, and the page would not move under the pointer.
    private void OnPageWheel(object sender, MouseWheelEventArgs e)
    {
        if (PageScroll.ScrollableHeight <= 0)
        {
            return;
        }

        for (var part = e.OriginalSource as DependencyObject; part is not null && part != PageScroll; part = ParentOf(part))
        {
            if (part is ScrollViewer { ScrollableHeight: > 0 })
            {
                return;
            }
        }

        PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset - (e.Delta * _wheelStep));
        e.Handled = true;
    }

    // Text content, such as a run, is not part of the visual tree.
    private static DependencyObject? ParentOf(DependencyObject part) => part is Visual ? VisualTreeHelper.GetParent(part) : LogicalTreeHelper.GetParent(part);

    private void OnHookPicked(object sender, SelectionChangedEventArgs e)
    {
        // A list that lost its selected item says so with no item; the review decides what comes next.
        if (DataContext is UpdateReviewViewModel review && HookRows.SelectedItem is UpdateReviewRowViewModel row)
        {
            review.SelectedRow = row;
            HookRows.ScrollIntoView(row);
        }
    }

    private void OnProposalPicked(object sender, SelectionChangedEventArgs e)
    {
        if (ProposalList.DataContext is UpdateReviewRowViewModel row && ProposalList.SelectedItem is UpdateProposalViewModel proposal && row.Proposals.Contains(proposal))
        {
            row.SelectedProposal = proposal;
        }
    }

    private void OnCandidatePicked(object sender, SelectionChangedEventArgs e)
    {
        if (CandidateList.DataContext is UpdateReviewRowViewModel row && CandidateList.SelectedItem is UpdateCandidateViewModel candidate && row.Candidates.Contains(candidate))
        {
            row.SelectedCandidate = candidate;
        }
    }
}
