using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// A row and its button: the first child is the row, the second the button at the right. The button takes nothing from the width of the row: it stands beside it where all of the row's text leaves the
/// space for it, and on a line of its own below the row where it does not. A collapsed button takes no space. The button, or the row of controls in its place, is offered the width of
/// the panel and no more, so one that can wrap does. Where <see cref="AlwaysBeside"/> is set, the button stays beside the row, which gets the width it leaves.
/// </summary>
internal sealed class RowActionPanel : Panel
{
    /// <summary>
    /// Identifies <see cref="AlwaysBeside"/>.
    /// </summary>
    public static readonly DependencyProperty AlwaysBesideProperty = DependencyProperty.Register(
        nameof(AlwaysBeside),
        typeof(bool),
        typeof(RowActionPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private bool _beside;

    /// <summary>
    /// Whether the button stays beside the row however narrow the panel is; the row then gets the width the button leaves.
    /// </summary>
    public bool AlwaysBeside
    {
        get => (bool)GetValue(AlwaysBesideProperty);
        set => SetValue(AlwaysBesideProperty, value);
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        var (row, action) = (InternalChildren[0], InternalChildren[1]);
        var anyWidth = new Size(double.PositiveInfinity, double.PositiveInfinity);
        action.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var button = action.DesiredSize;
        if (AlwaysBeside)
        {
            _beside = true;
            row.Measure(new Size(Math.Max(0, availableSize.Width - button.Width), double.PositiveInfinity));

            return new Size(row.DesiredSize.Width + button.Width, Math.Max(row.DesiredSize.Height, button.Height));
        }

        if (button.Width > 0)
        {
            // Without a limit first: the width that shows all of the text.
            row.Measure(anyWidth);
        }

        _beside = button.Width <= 0 || row.DesiredSize.Width + button.Width <= availableSize.Width;
        row.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var text = row.DesiredSize;

        return new Size(Math.Max(text.Width, button.Width), _beside ? Math.Max(text.Height, button.Height) : text.Height + button.Height);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        var (row, action) = (InternalChildren[0], InternalChildren[1]);
        var button = action.DesiredSize;
        var height = _beside ? finalSize.Height : row.DesiredSize.Height;
        row.Arrange(new Rect(0, 0, AlwaysBeside ? Math.Max(0, finalSize.Width - button.Width) : finalSize.Width, height));
        action.Arrange(new Rect(Math.Max(0, finalSize.Width - button.Width), _beside ? Math.Max(0, (finalSize.Height - button.Height) / 2) : height, button.Width, button.Height));

        return finalSize;
    }
}
