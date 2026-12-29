using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// The head of an instruction's box: its position, its choices and its buttons on one line. Where the choices would get less than their minimum width there, the buttons stay on the line of the
/// position, at the right, and the choices go below them. The children are, in this order, the position, the choices (whose <see cref="FrameworkElement.MinWidth"/> says what they need) and the
/// buttons.
/// </summary>
internal sealed class InstructionHeadPanel : Panel
{
    private const double _lineGap = 4;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 3)
        {
            return default;
        }

        var (position, choices, buttons) = (InternalChildren[0], InternalChildren[1], InternalChildren[2]);
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        position.Measure(free);
        buttons.Measure(free);
        var taken = position.DesiredSize.Width + buttons.DesiredSize.Width;
        var oneLine = IsOneLine(availableSize.Width);
        var room = availableSize.Width - (oneLine ? taken : position.DesiredSize.Width);
        choices.Measure(new Size(Math.Max(0, room), double.PositiveInfinity));

        var first = Math.Max(position.DesiredSize.Height, buttons.DesiredSize.Height);
        var height = oneLine ? Math.Max(first, choices.DesiredSize.Height) : first + _lineGap + choices.DesiredSize.Height;

        return new Size(double.IsInfinity(availableSize.Width) ? taken + choices.DesiredSize.Width : availableSize.Width, height);
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 3)
        {
            return finalSize;
        }

        var (position, choices, buttons) = (InternalChildren[0], InternalChildren[1], InternalChildren[2]);
        var left = position.DesiredSize.Width;
        var right = Math.Max(0, finalSize.Width - buttons.DesiredSize.Width);
        if (IsOneLine(finalSize.Width))
        {
            position.Arrange(new Rect(0, 0, left, finalSize.Height));
            choices.Arrange(new Rect(left, 0, Math.Max(0, right - left), finalSize.Height));
            buttons.Arrange(new Rect(right, 0, buttons.DesiredSize.Width, finalSize.Height));
        }
        else
        {
            var first = Math.Max(position.DesiredSize.Height, buttons.DesiredSize.Height);
            position.Arrange(new Rect(0, 0, left, first));
            buttons.Arrange(new Rect(right, 0, buttons.DesiredSize.Width, first));
            choices.Arrange(new Rect(left, first + _lineGap, Math.Max(0, finalSize.Width - left), choices.DesiredSize.Height));
        }

        return finalSize;
    }

    private bool IsOneLine(double width) =>
        width - InternalChildren[0].DesiredSize.Width - InternalChildren[2].DesiredSize.Width >= ((FrameworkElement)InternalChildren[1]).MinWidth;
}
