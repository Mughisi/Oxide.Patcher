using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// What a <see cref="CodeView"/> shows at the far right of the selected line (a button), made from a template. It never covers code: where the text reaches under it,
/// the line gets room below the text, without changing what is selected or copied.
/// </summary>
internal sealed class LineActionLayer : Panel
{
    // The space kept between the text and the element, and between the element and the right edge.
    private const double _gap = 10;
    private const double _edge = 6;

    private readonly TextView _view;
    private readonly Func<int> _line;
    private readonly ContentControl _host = new() { Focusable = false, IsTabStop = false, Visibility = Visibility.Collapsed, Cursor = Cursors.Arrow };

    // The line that has room below its text (0 for none), and the width of the view when it was given.
    private int _roomLine;
    private double _roomWidth;
    private bool _refreshQueued;

    // Lines that are not selected any more and keep their room, so that the line clicked below them stays where it was; until the selection changes again.
    private readonly HashSet<int> _left = [];

    /// <summary>
    /// Creates the layer and puts it over the text of a view.
    /// </summary>
    /// <param name="view">The text view.</param>
    /// <param name="line">The selected line, counted from 1; 0 when there is none.</param>
    public LineActionLayer(TextView view, Func<int> line)
    {
        _view = view;
        _line = line;
        Children.Add(_host);
        view.ElementGenerators.Add(new RoomGenerator(this));
        view.InsertLayer(this, KnownLayer.Caret, LayerInsertionPosition.Above);
        view.VisualLinesChanged += (_, _) => Follow();
        view.ScrollOffsetChanged += (_, _) => Follow();
        view.SizeChanged += (_, _) => Follow();
        IsVisibleChanged += (_, _) => Follow();

        // A tooltip or another text of the element may change its width.
        _host.SizeChanged += (_, _) => Follow();
    }

    /// <summary>
    /// Whether an element is part of what the layer shows, for a click that is not one on the code.
    /// </summary>
    public bool Owns(object source) => ReferenceEquals(source, _host) || (source is Visual visual && _host.IsAncestorOf(visual));

    /// <summary>
    /// Takes what to show; either being null shows nothing.
    /// </summary>
    public void Show(object? content, DataTemplate? template)
    {
        _host.Content = content;
        _host.ContentTemplate = template;
        Reset();
    }

    /// <summary>
    /// The lines that have room below their text.
    /// </summary>
    public IReadOnlyList<int> Rooms => _roomLine > 0 ? [.. _left, _roomLine] : [.. _left];

    /// <summary>
    /// The selected line or the text is another: the room of the old one goes.
    /// </summary>
    public void Reset()
    {
        if (_left.Count > 0)
        {
            _left.Clear();
            _view.Redraw();
        }

        SetRoom(0);
        Follow();
    }

    /// <summary>
    /// Gives lines their room again, without an element in it, until the next <see cref="Reset"/>.
    /// </summary>
    public void Leave(IEnumerable<int> lines)
    {
        _left.UnionWith(lines);
        _view.Redraw();
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        _host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        return default;
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = _host.DesiredSize;

        // Out of sight unless its line is on the screen.
        var place = new Rect(0, -(size.Height + 100), size.Width, size.Height);
        var line = _line();
        if (TopOfElement(line) is { } top)
        {
            place = new Rect(Math.Max(0, finalSize.Width - size.Width - _edge), top, size.Width, size.Height);
        }

        _host.Arrange(place);

        return finalSize;
    }

    // Where the element goes down the view: on the last row of the line, or in the room below it; null while the line is not laid out.
    private double? TopOfElement(int line)
    {
        if (line <= 0 || !_view.VisualLinesValid || _view.GetVisualLine(line) is not { } visual)
        {
            return null;
        }

        var rowHeight = _view.DefaultLineHeight;
        var top = visual.GetTextLineVisualYPosition(LastRow(visual).Row, VisualYPosition.LineTop) - _view.VerticalOffset;

        return top + (line == _roomLine ? rowHeight + 1 : (rowHeight - _host.DesiredSize.Height) / 2);
    }

    // The visual row that has the last character of a line, and where that character ends.
    private static (TextLine Row, double End) LastRow(VisualLine visual)
    {
        var end = 0;
        foreach (var element in visual.Elements)
        {
            if (element.DocumentLength > 0)
            {
                end = element.VisualColumn + element.VisualLength;
            }
        }

        if (end == 0)
        {
            return (visual.TextLines[0], 0);
        }

        var row = visual.GetTextLine(end - 1);

        return (row, row.GetDistanceFromCharacterHit(new CharacterHit(end - 1, 1)));
    }

    // Placed at once; whether the line needs room is decided after the layout of the moment, which this may be called from inside of.
    private void Follow()
    {
        InvalidateArrange();
        if (!_refreshQueued)
        {
            _refreshQueued = true;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Refresh);
        }
    }

    private void Refresh()
    {
        _refreshQueued = false;
        var line = _line();
        if (line <= 0 || _host.Content is null || _host.ContentTemplate is null)
        {
            _host.Visibility = Visibility.Collapsed;
            SetRoom(0);

            return;
        }

        // Hidden while its line is off the screen: out of sight it could still be reached with Tab and pressed.
        _host.Visibility = TopOfElement(line) is { } top && top < _view.ActualHeight && top + _host.DesiredSize.Height > 0 ? Visibility.Visible : Visibility.Hidden;
        if (!IsVisible || _view.ActualWidth <= 0 || _view.Document is null || line > _view.Document.LineCount)
        {
            return;
        }

        // Room that was given stays until the view is wider by more than a scroll bar: the room itself can bring the scroll bar, which narrows the view and wraps the text in another way.
        if (line == _roomLine && _view.ActualWidth <= _roomWidth + SystemParameters.VerticalScrollBarWidth + 1)
        {
            return;
        }

        _host.UpdateLayout();
        var visual = _view.GetOrConstructVisualLine(_view.Document.GetLineByNumber(line));
        var needsRoom = LastRow(visual).End + _gap + _host.DesiredSize.Width + _edge > _view.ActualWidth;
        SetRoom(needsRoom ? line : 0);
    }

    private void SetRoom(int line)
    {
        if (line > 0)
        {
            _roomWidth = _view.ActualWidth;
        }

        if (_roomLine != line)
        {
            _roomLine = line;
            _view.Redraw();
            InvalidateArrange();
        }
    }

    // The room below the text of a line: an element of no width at its end, two rows high, on the baseline of the first.
    private sealed class RoomGenerator(LineActionLayer owner) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;

            return (line.LineNumber == owner._roomLine || owner._left.Contains(line.LineNumber)) && startOffset <= line.EndOffset ? line.EndOffset : -1;
        }

        public override VisualLineElement ConstructElement(int offset)
        {
            var view = CurrentContext.TextView;
            var room = new Border { Width = 0, Height = (2 * view.DefaultLineHeight) + 2, IsHitTestVisible = false };
            TextBlock.SetBaselineOffset(room, view.DefaultBaseline);

            return new Room(room);
        }
    }

    // The caret never stops in it: it takes no characters, and a stop would be a key press that moves nothing.
    private sealed class Room(UIElement element) : InlineObjectElement(0, element)
    {
        public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction, CaretPositioningMode mode) => -1;
    }
}
