using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Path = System.Windows.Shapes.Path;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// The margin at the left of a <see cref="CodeView"/>: a dot beside every line that has hooks, with a tooltip that lists them, and a bar and a bolt beside the injection line. A dot stands for all the
/// hooks of its line and says how many when there are several; it stands beside the first row of the line, where its number is. On the injection line the bolt takes the dot's place and its tooltip
/// lists those hooks too. Only the lines on the screen have elements.
/// </summary>
public sealed class HookGutterMargin : AbstractMargin
{
    private const double _width = 22;
    private const double _barWidth = 3;
    private const double _dot = 14;

    private readonly List<(FrameworkElement Glyph, VisualLine Line)> _glyphs = [];
    private ILookup<int, HookMarkerItem> _markers = Array.Empty<HookMarkerItem>().ToLookup(static marker => marker.Line);
    private int? _injectionLine;
    private bool _injectionFlagged;

    /// <inheritdoc/>
    protected override int VisualChildrenCount => _glyphs.Count;

    /// <summary>
    /// Replaces the marked hooks.
    /// </summary>
    /// <param name="markers">The hooks in any order; the tooltip of a line keeps theirs. Null for none.</param>
    internal void SetMarkers(IEnumerable<HookMarkerItem>? markers)
    {
        _markers = (markers ?? []).ToLookup(static marker => marker.Line);
        Rebuild();
    }

    /// <summary>
    /// Moves the bar and the bolt of the injection line; null takes them away.
    /// </summary>
    internal void SetInjectionLine(int? line, bool isFlagged = false)
    {
        _injectionLine = line;
        _injectionFlagged = isFlagged;
        Rebuild();
    }

    /// <inheritdoc/>
    protected override Visual GetVisualChild(int index) => _glyphs[index].Glyph;

    /// <inheritdoc/>
    protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        }

        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
        }

        Rebuild();
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var (glyph, _) in _glyphs)
        {
            glyph.Measure(availableSize);
        }

        return new Size(_width, 0);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (glyph, line) in _glyphs)
        {
            var top = line.VisualTop - TextView.VerticalOffset + ((TextView.DefaultLineHeight - _dot) / 2);
            glyph.Arrange(new Rect(_barWidth + ((_width - _barWidth - _dot) / 2), top, _dot, _dot));
        }

        return finalSize;
    }

    /// <inheritdoc/>
    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);

        // Transparent, not nothing: the empty part of the margin takes clicks too.
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (TextView is { VisualLinesValid: true } view && view.VisualLines.FirstOrDefault(line => line.FirstDocumentLine.LineNumber == _injectionLine) is { } injection)
        {
            drawingContext.DrawRectangle(TryFindResource("Brush.Accent") as Brush, null, new Rect(0, injection.VisualTop - view.VerticalOffset, _barWidth, injection.Height));
        }
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => Rebuild();

    private void Rebuild()
    {
        foreach (var (glyph, _) in _glyphs)
        {
            RemoveVisualChild(glyph);
        }

        _glyphs.Clear();
        if (TextView is { VisualLinesValid: true } view && (_markers.Count > 0 || _injectionLine is not null))
        {
            foreach (var line in view.VisualLines)
            {
                var number = line.FirstDocumentLine.LineNumber;
                if (number == _injectionLine || _markers.Contains(number))
                {
                    FrameworkElement glyph = number == _injectionLine ? CreateBolt([.. _markers[number]]) : CreateGlyph([.. _markers[number]]);
                    _glyphs.Add((glyph, line));
                    AddVisualChild(glyph);
                }
            }
        }

        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
    }

    private Path CreateBolt(HookMarkerItem[] others)
    {
        var bolt = new Path
        {
            Width = _dot,
            Height = _dot,
            Data = Geometry.Parse("M13,2 L4,14 L10,14 L9,22 L18,10 L12,10 Z"),
            Stretch = Stretch.Uniform,
            ToolTip = string.Join('\n', others.Select(static hook => hook.Text).Prepend("The hook goes in front of this line")),
        };
        AutomationProperties.SetName(bolt, "Hook position");
        bolt.SetResourceReference(Shape.FillProperty, others.Any(static hook => hook.IsError) ? "Brush.Danger" : _injectionFlagged ? "Brush.Warning" : "Brush.Accent");

        return bolt;
    }

    private static Border CreateGlyph(HookMarkerItem[] hooks)
    {
        var glyph = new Border { CornerRadius = new CornerRadius(_dot / 2), ToolTip = string.Join('\n', hooks.Select(static hook => hook.Text)) };
        glyph.SetResourceReference(Border.BackgroundProperty, hooks.Any(static hook => hook.IsError) ? "Brush.Danger" : "Brush.Info");
        if (hooks.Length > 1)
        {
            var count = new TextBlock
            {
                Text = hooks.Length > 9 ? "+" : hooks.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            count.SetResourceReference(TextBlock.ForegroundProperty, "Brush.OnAccent");
            glyph.Child = count;
        }

        return glyph;
    }
}
