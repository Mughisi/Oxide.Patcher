using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.App.Models.Code;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// What a <see cref="CodeView"/> draws of the hooks in its lines: the tint of each hook's lines, and over the line of a header the strip that names the hook, with a button
/// that opens it. A header is a line of the view like any other, so no line gets taller or shorter. The added and removed lines of two compared texts are tinted too.
/// A struck, added or removed line also gets words for a screen reader, which the line through it and the tint say nothing to.
/// </summary>
internal sealed class HookStripRenderer : Panel, IBackgroundRenderer
{
    // Where the name starts: past the start of the code, so that it reads as a heading of what is under it.
    private const double _indentation = 20;

    private readonly TextView _view;
    private readonly Func<int, CodeLine?> _line;
    private readonly Func<ICommand?> _open;

    // What lies over the headers and the marked lines on the screen, by line of the view.
    private readonly Dictionary<int, (CodeLine Line, FrameworkElement Strip)> _strips = [];

    /// <summary>
    /// Creates the renderer and puts it behind and over the text of a view.
    /// </summary>
    /// <param name="view">The text view.</param>
    /// <param name="line">What a line of the view is, counted from 1; null for a line that is only code.</param>
    /// <param name="open">What "Open" in a strip runs, with the hook as its parameter.</param>
    public HookStripRenderer(TextView view, Func<int, CodeLine?> line, Func<ICommand?> open)
    {
        _view = view;
        _line = line;
        _open = open;
        view.BackgroundRenderers.Add(this);
        view.InsertLayer(this, KnownLayer.Caret, LayerInsertionPosition.Above);
        view.VisualLinesChanged += (_, _) => Follow();
        view.ScrollOffsetChanged += (_, _) => Follow();
    }

    KnownLayer IBackgroundRenderer.Layer => KnownLayer.Background;

    void IBackgroundRenderer.Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid)
        {
            return;
        }

        foreach (var visual in textView.VisualLines)
        {
            if (_line(visual.FirstDocumentLine.LineNumber) is { } line && TintOf(line) is { } key)
            {
                drawingContext.DrawRectangle(TryFindResource(key) as Brush, null, new Rect(0, visual.VisualTop - textView.VerticalOffset, textView.ActualWidth, visual.Height));
            }
        }
    }

    /// <summary>
    /// The lines are others: every strip is made again.
    /// </summary>
    public void Reset()
    {
        _strips.Clear();
        Children.Clear();
        Follow();
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var (_, strip) in _strips.Values)
        {
            strip.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        return default;
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (number, (_, strip)) in _strips)
        {
            var visual = _view.VisualLinesValid ? _view.GetVisualLine(number) : null;
            strip.Arrange(visual is null
                ? new Rect(0, -1000, finalSize.Width, _view.DefaultLineHeight)
                : new Rect(0, visual.VisualTop - _view.VerticalOffset, finalSize.Width, visual.Height));
        }

        return finalSize;
    }

    private static string? TintOf(CodeLine line) => line.Kind switch
    {
        _ when line.IsStruck => "Brush.DangerSoft",
        CodeLineKind.Removed => "Brush.DangerSoft",
        CodeLineKind.Added => "Brush.SuccessSoft",
        CodeLineKind.EarlierHook => line.IsFlagged ? "Brush.WarningSoft" : "Brush.EarlierHook",
        CodeLineKind.OwnHook => "Brush.SuccessSoft",
        CodeLineKind.HookHeader => line.IsOwn ? "Brush.HookStrip.Own" : line.IsFlagged ? "Brush.HookStrip.Flagged" : "Brush.HookStrip.Earlier",
        _ => null,
    };

    // A strip that stays on the screen stays the same element, so that a focus on its button survives a scroll.
    private void Follow()
    {
        if (_view.VisualLinesValid)
        {
            var shown = new HashSet<int>();
            foreach (var visual in _view.VisualLines)
            {
                var number = visual.FirstDocumentLine.LineNumber;
                if (_line(number) is not { } line || (line.Kind != CodeLineKind.HookHeader && WordsFor(line) is null))
                {
                    continue;
                }

                shown.Add(number);
                if (!_strips.TryGetValue(number, out var existing) || existing.Line != line)
                {
                    if (existing.Strip is not null)
                    {
                        Children.Remove(existing.Strip);
                    }

                    FrameworkElement strip = WordsFor(line) is { } words ? CreateWords(words) : CreateStrip(line);
                    _strips[number] = (line, strip);
                    Children.Add(strip);
                }
            }

            foreach (var gone in _strips.Keys.Where(number => !shown.Contains(number)).ToList())
            {
                Children.Remove(_strips[gone].Strip);
                _strips.Remove(gone);
            }
        }

        InvalidateMeasure();
        InvalidateArrange();
    }

    // What the look of a line says and its text does not; null when the text says it all.
    private static string? WordsFor(CodeLine line) => line switch
    {
        { IsStruck: true } => "Struck through, the hook changes this line: " + line.Text.Trim(),
        { Kind: CodeLineKind.Removed } => "Removed from the new build: " + line.Text.Trim(),
        { Kind: CodeLineKind.Added } => "Added in the new build: " + line.Text.Trim(),
        _ => null,
    };

    // Not to be seen or clicked: the text under it shows the same.
    private static TextBlock CreateWords(string words) => new() { Text = words, Opacity = 0, IsHitTestVisible = false };

    private DockPanel CreateStrip(CodeLine line)
    {
        var colour = line.IsOwn ? "Brush.Success" : line.IsFlagged ? "Brush.Warning" : "Brush.Info";
        var strip = new DockPanel { Cursor = Cursors.Arrow, ClipToBounds = true };
        if (!line.IsOwn && line.Hook is { } hook)
        {
            var open = new Button { Content = "Open", Margin = new Thickness(4, 0, 4, 0), Command = _open(), CommandParameter = hook, ToolTip = "Open " + line.Text };
            AutomationProperties.SetName(open, "Open " + line.Text);
            open.SetResourceReference(StyleProperty, "Style.Button.Strip");
            DockPanel.SetDock(open, Dock.Right);
            strip.Children.Add(open);
        }

        var detail = Label(line.Detail, colour, FontWeights.Normal);
        detail.Margin = new Thickness(8, 0, line.IsOwn ? 10 : 0, 0);
        DockPanel.SetDock(detail, Dock.Right);
        strip.Children.Add(detail);

        var name = Label(line.Text, colour, FontWeights.SemiBold);
        name.Margin = new Thickness(_indentation, 0, 0, 0);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        strip.Children.Add(name);

        return strip;
    }

    private static TextBlock Label(string? text, string colour, FontWeight weight)
    {
        var label = new TextBlock { Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = 11, FontWeight = weight, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, colour);

        return label;
    }
}
