using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// The line numbers of a <see cref="CodeView"/>: they count the lines of the code, not those the view shows, so a line that is drawn into the code has a plus and the
/// line of a header nothing. A click in it selects the line as in the editor's own margin.
/// </summary>
internal sealed class HookLineNumberMargin(Func<int, string?> number) : LineNumberMargin
{
    /// <inheritdoc/>
    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);

        if (TextView is not { VisualLinesValid: true } view)
        {
            return;
        }

        var foreground = (Brush)GetValue(Control.ForegroundProperty);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var line in view.VisualLines)
        {
            if (number(line.FirstDocumentLine.LineNumber) is not { } text)
            {
                continue;
            }

            var formatted = new FormattedText(
                text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, emSize, foreground, null, TextOptions.GetTextFormattingMode(this), pixelsPerDip);
            var top = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop);
            drawingContext.DrawText(formatted, new Point(RenderSize.Width - formatted.Width, top - view.VerticalOffset));
        }
    }
}
