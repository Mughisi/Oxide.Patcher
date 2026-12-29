using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using Oxide.Patcher.Desktop.Models;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// The content of the tab of a hook: its header, and under that the code of its method beside the editor of the hook. The code behind only places the two: side by side with the width the user
/// chose for the configuration, or one above the other, with the height the user chose, where the tab is too narrow for both.
/// </summary>
[ContentProperty(nameof(Editor))]
internal sealed partial class HookEditorTabView
{
    private const double _smallestCode = 320;
    private const double _smallestCodeHeight = 120;
    private const double _smallestConfigHeight = 80;
    private const double _leastConfigHeight = 32;
    private const double _smallestConfig = 380;
    private const double _largestConfig = 760;
    private const double _splitterSize = 5;

    // The narrowest tab that has room for both side by side.
    private const double _sideBySide = _smallestCode + _splitterSize + _smallestConfig;

    /// <summary>
    /// Identifies <see cref="Editor"/>.
    /// </summary>
    public static readonly DependencyProperty EditorProperty = DependencyProperty.Register(nameof(Editor), typeof(UIElement), typeof(HookEditorTabView));

    /// <summary>
    /// Identifies <see cref="SaveCommand"/>.
    /// </summary>
    public static readonly DependencyProperty SaveCommandProperty = DependencyProperty.Register(nameof(SaveCommand), typeof(ICommand), typeof(HookEditorTabView));

    private double _placedWidth = double.NaN;
    private double _placedConfigWidth;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public HookEditorTabView()
    {
        InitializeComponent();

        // Bubbling, after the splitter itself has moved: a drag, and the arrow keys (which it marks as handled).
        Splitter.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler((_, _) => RememberSizes()), handledEventsToo: true);
        Splitter.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => RememberSizes()), handledEventsToo: true);
        Body.Measuring += (_, room) => PlaceRows(room.Height);
    }

    /// <summary>
    /// The view of the editor of the hook, shown at the right.
    /// </summary>
    public UIElement? Editor
    {
        get => (UIElement?)GetValue(EditorProperty);
        set => SetValue(EditorProperty, value);
    }

    /// <summary>
    /// Saves the project: what the Save button of the header runs.
    /// </summary>
    public ICommand? SaveCommand
    {
        get => (ICommand?)GetValue(SaveCommandProperty);
        set => SetValue(SaveCommandProperty, value);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        // Here, not on SizeChanged: a grid whose columns have minimums is as wide as they ask, so its size does not say what room there is. Only when the room changes: a splitter the user
        // dragged stays where it is.
        if (double.IsFinite(constraint.Width) && constraint.Width != _placedWidth)
        {
            _placedWidth = constraint.Width;
            Place(constraint.Width);
        }

        return base.MeasureOverride(constraint);
    }

    private void Place(double width)
    {
        var narrow = width < _sideBySide;

        // The splitter keeps to the limits of the column it sizes, not to those of the other one: the room the code needs is a maximum of the configuration.
        var largest = narrow ? double.PositiveInfinity : Math.Min(_largestConfig, width - _smallestCode - _splitterSize);
        CodeColumn.MinWidth = narrow ? 0 : _smallestCode;
        ConfigColumn.MinWidth = narrow ? 0 : _smallestConfig;
        ConfigColumn.MaxWidth = largest;
        _placedConfigWidth = narrow ? 0 : Math.Clamp(LayoutChoices.ConfigWidth(Window.GetWindow(this)), _smallestConfig, largest);
        ConfigColumn.Width = new GridLength(_placedConfigWidth);

        var across = narrow ? 3 : 1;
        Grid.SetColumnSpan(Pane, across);
        Grid.SetColumnSpan(Splitter, across);
        Grid.SetColumnSpan(Config, across);
        Grid.SetColumn(Splitter, narrow ? 0 : 1);
        Grid.SetRow(Splitter, narrow ? 1 : 0);
        Grid.SetColumn(Config, narrow ? 0 : 2);
        Grid.SetRow(Config, narrow ? 2 : 0);

        Splitter.ResizeDirection = narrow ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        Splitter.Width = narrow ? double.NaN : _splitterSize;
        Splitter.Height = narrow ? _splitterSize : double.NaN;
    }

    // The heights of the rows, from the room the splitter and the two have. In a low tab the minimums give way, the code's first, so that the splitter and the configuration stay in view.
    private void PlaceRows(double height)
    {
        var narrow = Splitter.ResizeDirection == GridResizeDirection.Rows;
        var room = Math.Max(0, height - _splitterSize);
        // Half each where both are short of room, but the configuration keeps enough to show a line of it.
        var smallestConfig = Math.Min(_smallestConfigHeight, Math.Max(room / 2, Math.Min(_leastConfigHeight, room)));
        var share = narrow ? LayoutChoices.CodeHeightShare(Window.GetWindow(this)) : 1;
        ConfigRow.MinHeight = narrow ? smallestConfig : 0;
        CodeRow.MinHeight = narrow ? Math.Min(_smallestCodeHeight, room - smallestConfig) : 0;
        CodeRow.Height = new GridLength(share, GridUnitType.Star);
        ConfigRow.Height = narrow ? new GridLength(1 - share, GridUnitType.Star) : new GridLength(0);
    }

    // What the user chose, not what a small window made of it: only a size the splitter changed.
    private void RememberSizes()
    {
        if (Splitter.ResizeDirection == GridResizeDirection.Columns)
        {
            if (ConfigColumn.Width.IsAbsolute && ConfigColumn.Width.Value != _placedConfigWidth)
            {
                _placedConfigWidth = ConfigColumn.Width.Value;
                LayoutChoices.SetConfigWidth(Window.GetWindow(this), _placedConfigWidth);
            }

            return;
        }

        // The splitter has set both rows, the layout not yet: where the two say the same, nothing moved.
        var chosen = CodeRow.Height.Value / (CodeRow.Height.Value + ConfigRow.Height.Value);
        var shown = CodeRow.ActualHeight / (CodeRow.ActualHeight + ConfigRow.ActualHeight);
        if (Math.Abs(chosen - shown) > 0.001)
        {
            LayoutChoices.SetCodeHeightShare(Window.GetWindow(this), chosen);
        }
    }
}
