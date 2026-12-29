using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// Stacks its children from top to bottom and gives the one marked with <see cref="FillsProperty"/> the height the others leave of the room, but never less than
/// <see cref="LeastFill"/>. The room is the height the panel is given; inside a scroll viewer, which gives none, it is <see cref="Room"/>. So the panel fills the view and,
/// where the view is too low for all of it, is higher than the view and scrolls instead of squeezing a child away.
/// </summary>
internal sealed class FillOrScrollPanel : Panel
{
    /// <summary>
    /// Marks the child that fills; the last one marked counts.
    /// </summary>
    public static readonly DependencyProperty FillsProperty = DependencyProperty.RegisterAttached(
        "Fills", typeof(bool), typeof(FillOrScrollPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>
    /// Identifies <see cref="Room"/>.
    /// </summary>
    public static readonly DependencyProperty RoomProperty = DependencyProperty.Register(
        nameof(Room), typeof(double), typeof(FillOrScrollPanel), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// Identifies <see cref="LeastFill"/>.
    /// </summary>
    public static readonly DependencyProperty LeastFillProperty = DependencyProperty.Register(
        nameof(LeastFill), typeof(double), typeof(FillOrScrollPanel), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>
    /// Identifies <see cref="FitsContent"/>.
    /// </summary>
    public static readonly DependencyProperty FitsContentProperty = DependencyProperty.Register(
        nameof(FitsContent), typeof(bool), typeof(FillOrScrollPanel), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    // The least height the filling child had at the last measure.
    private double _least;

    /// <summary>
    /// The height to fill when the panel is measured without one: the viewport of the scroll viewer around it.
    /// </summary>
    public double Room
    {
        get => (double)GetValue(RoomProperty);
        set => SetValue(RoomProperty, value);
    }

    /// <summary>
    /// The height under which the filling child does not go.
    /// </summary>
    public double LeastFill
    {
        get => (double)GetValue(LeastFillProperty);
        set => SetValue(LeastFillProperty, value);
    }

    /// <summary>
    /// Whether the filling child also gets no less than it asks for when its height is free. Not for a child with a long list, which would then show all of it.
    /// </summary>
    public bool FitsContent
    {
        get => (bool)GetValue(FitsContentProperty);
        set => SetValue(FitsContentProperty, value);
    }

    /// <summary>
    /// Reads <see cref="FillsProperty"/>.
    /// </summary>
    public static bool GetFills(UIElement element) => (bool)element.GetValue(FillsProperty);

    /// <summary>
    /// Writes <see cref="FillsProperty"/>.
    /// </summary>
    public static void SetFills(UIElement element, bool value) => element.SetValue(FillsProperty, value);

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        var free = new Size(availableSize.Width, double.PositiveInfinity);
        var filler = Filler();
        var others = 0d;
        var width = 0d;
        foreach (UIElement child in InternalChildren)
        {
            if (child != filler)
            {
                child.Measure(free);
                others += child.DesiredSize.Height;
                width = Math.Max(width, child.DesiredSize.Width);
            }
        }

        var fill = 0d;
        if (filler is not null)
        {
            _least = LeastFill;
            if (FitsContent)
            {
                filler.Measure(free);
                _least = Math.Max(_least, filler.DesiredSize.Height);
            }

            var room = double.IsFinite(availableSize.Height) ? availableSize.Height : Room;
            fill = Math.Max(_least, room - others);
            filler.Measure(new Size(availableSize.Width, fill));
            width = Math.Max(width, filler.DesiredSize.Width);
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : width, others + fill);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var filler = Filler();
        var others = InternalChildren.Cast<UIElement>().Where(child => child != filler).Sum(static child => child.DesiredSize.Height);
        var top = 0d;
        foreach (UIElement child in InternalChildren)
        {
            var height = child == filler ? Math.Max(_least, finalSize.Height - others) : child.DesiredSize.Height;
            child.Arrange(new Rect(0, top, finalSize.Width, height));
            top += height;
        }

        return finalSize;
    }

    private UIElement? Filler() => InternalChildren.Cast<UIElement>().LastOrDefault(GetFills);
}
