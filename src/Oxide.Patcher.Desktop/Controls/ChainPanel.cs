using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// A title, a list that wraps and a button. The title stands at the left and the button at the right, the list between them; where that leaves the list too little, the
/// title and the button share a line (or take one each) and the list goes under them, over the whole width. With the list collapsed there is only the button.
/// </summary>
internal sealed class ChainPanel : Panel
{
    // Less than this beside the title and the button does not hold an entry of the list.
    private const double _smallestMiddle = 220;

    private Rect _title;
    private Rect _list;
    private Rect _button;

    /// <summary>
    /// How far down the panel the button reaches, its margin not counted, as last measured: what has to show for all of it to show.
    /// </summary>
    public double ButtonBottom => _button.Bottom - ((FrameworkElement)InternalChildren[2]).Margin.Bottom;

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        var (title, list, button) = (InternalChildren[0], InternalChildren[1], InternalChildren[2]);
        var anyWidth = new Size(double.PositiveInfinity, double.PositiveInfinity);
        title.Measure(anyWidth);
        button.Measure(anyWidth);
        var (left, right) = (title.DesiredSize, button.DesiredSize);
        if (list.Visibility == Visibility.Collapsed)
        {
            (_title, _list, _button) = (default, default, new Rect(right));

            return right;
        }

        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : left.Width + right.Width + _smallestMiddle;

        var middle = width - left.Width - right.Width;
        if (middle >= _smallestMiddle)
        {
            list.Measure(new Size(middle, double.PositiveInfinity));
            _title = new Rect(0, 0, left.Width, left.Height);
            _list = new Rect(left.Width, 0, middle, list.DesiredSize.Height);
            _button = new Rect(width - right.Width, 0, right.Width, right.Height);

            return new Size(width, Math.Max(list.DesiredSize.Height, Math.Max(left.Height, right.Height)));
        }

        var oneLine = left.Width + right.Width <= width;
        _title = new Rect(0, 0, left.Width, left.Height);
        _button = oneLine ? new Rect(width - right.Width, 0, right.Width, right.Height) : new Rect(0, left.Height, right.Width, right.Height);
        var top = Math.Max(_title.Bottom, _button.Bottom);
        list.Measure(new Size(width, double.PositiveInfinity));
        _list = new Rect(0, top, width, list.DesiredSize.Height);

        return new Size(width, _list.Bottom);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        InternalChildren[0].Arrange(_title);
        InternalChildren[1].Arrange(_list);
        InternalChildren[2].Arrange(_button);

        return finalSize;
    }
}
