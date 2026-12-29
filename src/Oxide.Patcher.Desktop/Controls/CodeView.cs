using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Desktop.Themes;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// Read-only C# code with line numbers, a selected line, a marked injection line and a margin for the hooks of each line (<see cref="Markers"/>). With <see cref="Lines"/>
/// it also shows the hooks' lines and headers; line numbers given to and by the control still count the lines of the code, and a line that is not part of it cannot be selected.
/// </summary>
/// <remarks>
/// To act on what the user picks, use <see cref="LineActivated"/>: <see cref="SelectedLine"/> also changes when the owner sets it.
/// The look comes from the theme dictionary (<c>Themes/Dark.xaml</c>); without it the control has no template and shows nothing.
/// </remarks>
[TemplatePart(Name = _hostPartName, Type = typeof(Decorator))]
public sealed class CodeView : Control
{
    private const string _hostPartName = "PART_Host";

    // How far the rows of a wrapped line are indented past the line's own indentation.
    private const double _wrapIndentation = 24;

    /// <summary>
    /// Identifies <see cref="Text"/>.
    /// </summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(CodeView), new FrameworkPropertyMetadata(string.Empty, static (d, _) => ((CodeView)d).OnTextChanged()));

    /// <summary>
    /// Identifies <see cref="Lines"/>.
    /// </summary>
    public static readonly DependencyProperty LinesProperty = DependencyProperty.Register(
        nameof(Lines), typeof(IReadOnlyList<CodeLine>), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d).OnLinesChanged()));

    /// <summary>
    /// Identifies <see cref="OpenHookCommand"/>.
    /// </summary>
    public static readonly DependencyProperty OpenHookCommandProperty = DependencyProperty.Register(
        nameof(OpenHookCommand), typeof(ICommand), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d)._strips.Reset()));

    /// <summary>
    /// Identifies <see cref="SelectedLine"/>.
    /// </summary>
    public static readonly DependencyProperty SelectedLineProperty = DependencyProperty.Register(
        nameof(SelectedLine),
        typeof(int),
        typeof(CodeView),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, static (d, e) => ((CodeView)d).OnSelectedLineChanged((int)e.NewValue)));

    /// <summary>
    /// Identifies <see cref="InjectionLine"/>.
    /// </summary>
    public static readonly DependencyProperty InjectionLineProperty = DependencyProperty.Register(
        nameof(InjectionLine), typeof(int?), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, e) => ((CodeView)d).OnInjectionLineChanged((int?)e.NewValue)));

    /// <summary>
    /// Identifies <see cref="HighlightedLines"/>.
    /// </summary>
    public static readonly DependencyProperty HighlightedLinesProperty = DependencyProperty.Register(
        nameof(HighlightedLines), typeof((int From, int To)?), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d).RedrawLines()));

    /// <summary>
    /// Identifies <see cref="Markers"/>.
    /// </summary>
    public static readonly DependencyProperty MarkersProperty = DependencyProperty.Register(
        nameof(Markers),
        typeof(IEnumerable<HookMarkerItem>),
        typeof(CodeView),
        new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d).ShowMarkers()));

    /// <summary>
    /// Identifies <see cref="WordWrap"/>.
    /// </summary>
    public static readonly DependencyProperty WordWrapProperty = DependencyProperty.Register(
        nameof(WordWrap), typeof(bool), typeof(CodeView), new FrameworkPropertyMetadata(false, static (d, e) => ((CodeView)d).OnWordWrapChanged((bool)e.NewValue)));

    /// <summary>
    /// Identifies <see cref="LineAction"/>.
    /// </summary>
    public static readonly DependencyProperty LineActionProperty = DependencyProperty.Register(
        nameof(LineAction), typeof(object), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d).OnLineActionChanged()));

    /// <summary>
    /// Identifies <see cref="LineActionTemplate"/>.
    /// </summary>
    public static readonly DependencyProperty LineActionTemplateProperty = DependencyProperty.Register(
        nameof(LineActionTemplate), typeof(DataTemplate), typeof(CodeView), new FrameworkPropertyMetadata(null, static (d, _) => ((CodeView)d).OnLineActionChanged()));

    private readonly TextEditor _editor;
    private readonly HookGutterMargin _gutter = new();
    private readonly LineActionLayer _action;
    private readonly HookStripRenderer _strips;
    private readonly HookLineNumberMargin _numbers;
    private Decorator? _host;

    // The lines of the view when they are not the text's own, with the line of the view of each line of the code; both empty otherwise. The "line" of everything
    // public is one of the code; what works with the editor counts the lines of the view.
    private CodeLine[] _lines = [];
    private int[] _shownLines = [];

    // The press that may become a click: the line of the view it was on, where, and how many clicks it is; null when it cannot.
    private (int Line, Point At, int Clicks)? _press;

    // The line of the first press of a double click, 0 when that press was on no line; null when there has been none on this text.
    private int? _firstLine;

    // The line the user is picking right now: the caret is there and on the screen already, so the change of the property has nothing to follow.
    private int _activating;
    private int _caretLineBeforeKey;
    private bool _textSelectedBeforeKey;
    private int? _pendingScroll;
    private bool _scrollQueued;

    /// <summary>
    /// Creates an empty view.
    /// </summary>
    public CodeView()
    {
        _editor = new TextEditor
        {
            IsReadOnly = true,
            WordWrap = false,
            ShowLineNumbers = true,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,

            // The text area inside takes the focus; the editor around it would be a second stop that throws the focus back.
            IsTabStop = false,
        };
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.EnableTextDragDrop = false;
        _editor.Options.AllowScrollBelowDocument = false;
        _editor.Options.InheritWordWrapIndentation = true;
        _editor.Options.WordWrapIndentation = _wrapIndentation;
        Follow(_editor, ForegroundProperty, ForegroundProperty);
        Follow(_editor, BackgroundProperty, BackgroundProperty);
        Follow(_editor, FontFamilyProperty, FontFamilyProperty);
        Follow(_editor, FontSizeProperty, FontSizeProperty);
        Follow(_editor, AutomationProperties.NameProperty, AutomationProperties.NameProperty);
        _editor.SetResourceReference(TextEditor.LineNumbersForegroundProperty, "Brush.TextMuted");

        var area = _editor.TextArea;
        Follow(area, AutomationProperties.NameProperty, AutomationProperties.NameProperty);
        area.SetResourceReference(TextArea.SelectionBrushProperty, "Brush.Code.Selection");
        area.SelectionForeground = null;
        area.SelectionBorder = null;
        _numbers = new HookLineNumberMargin(NumberOf);
        _numbers.SetBinding(Control.ForegroundProperty, new Binding(nameof(TextEditor.LineNumbersForeground)) { Source = _editor });
        for (var i = 0; i < area.LeftMargins.Count; i++)
        {
            if (area.LeftMargins[i] is LineNumberMargin)
            {
                area.LeftMargins[i] = _numbers;
            }
        }

        area.LeftMargins.Insert(0, _gutter);

        // The tints of the hooks lie under those of the selection and of the injection line.
        _strips = new HookStripRenderer(area.TextView, HookLineAt, () => OpenHookCommand);
        area.TextView.BackgroundRenderers.Add(new LineRenderer(this));

        // At the end, so that it has the last word over the colours of the highlighting.
        area.TextView.LineTransformers.Add(new StrikeColorizer(this));
        DataObject.AddCopyingHandler(area, OnCopying);
        _action = new LineActionLayer(area.TextView, () => HasLine(SelectedLine) ? ShownOf(SelectedLine) : 0);
        area.TextView.SizeChanged += (_, _) => QueueScroll();
        IsVisibleChanged += (_, _) => QueueScroll();

        // Read-only code has no use for Tab, and the editor's own binding would keep the focus from leaving with it.
        var editing = area.DefaultInputHandler.Editing.InputBindings;
        foreach (var tab in editing.OfType<KeyBinding>().Where(static binding => binding.Key == Key.Tab).ToList())
        {
            editing.Remove(tab);
        }

        // Nor for undo and redo, which are the window's here: the editor's bindings mark those keys handled although read-only text has nothing to undo.
        var commands = area.DefaultInputHandler.CommandBindings;
        foreach (var history in commands.Where(static binding => binding.Command == ApplicationCommands.Undo || binding.Command == ApplicationCommands.Redo).ToList())
        {
            commands.Remove(history);
        }

        // On the text area, not on this control: a click on a scroll bar is not one on a line. The press is seen before the editor acts on it, because the editor may scroll and move another line
        // under the pointer; the release and the keys after it, when its selection and caret are where they belong.
        area.PreviewMouseLeftButtonDown += OnPress;
        area.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnRelease), handledEventsToo: true);
        area.AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDone), handledEventsToo: true);
    }

    /// <summary>
    /// Raised when the user picks a line: a single click on it (not the end of a drag that selects text), or a key that moves the caret to it without selecting text. The line is selected by then.
    /// </summary>
    public event EventHandler<CodeLineEventArgs>? LineActivated;

    /// <summary>
    /// Raised when the user asks for a hook at a line: a double click on its code (not on a margin beside it), or
    /// Ctrl+Enter while it is selected.
    /// </summary>
    public event EventHandler<CodeLineEventArgs>? LineHookRequested;

    /// <summary>
    /// The code; lines end with <c>\n</c> or <c>\r\n</c>. Null is an empty text.
    /// </summary>
    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>
    /// The lines to show in place of those of <see cref="Text"/>: the lines of the code in order, with headers and drawn lines between them. Null or empty shows
    /// <see cref="Text"/> as it is. The collection is read when it is set: set a new one to change the lines.
    /// </summary>
    public IReadOnlyList<CodeLine>? Lines
    {
        get => (IReadOnlyList<CodeLine>?)GetValue(LinesProperty);
        set => SetValue(LinesProperty, value);
    }

    /// <summary>
    /// What "Open" in the header of a hook runs, with the <see cref="HookId"/> as its parameter.
    /// </summary>
    public ICommand? OpenHookCommand
    {
        get => (ICommand?)GetValue(OpenHookCommandProperty);
        set => SetValue(OpenHookCommandProperty, value);
    }

    /// <summary>
    /// The selected line, counted from 1; 0 when none. A line the text does not have shows no selection, and is selected once a text that has it arrives. Binds two ways by default; see the
    /// remarks of the class for an owner that keeps the selection itself.
    /// </summary>
    public int SelectedLine
    {
        get => (int)GetValue(SelectedLineProperty);
        set => SetValue(SelectedLineProperty, value);
    }

    /// <summary>
    /// The line the hook goes in front of, counted from 1; null when there is none.
    /// </summary>
    public int? InjectionLine
    {
        get => (int?)GetValue(InjectionLineProperty);
        set => SetValue(InjectionLineProperty, value);
    }

    /// <summary>
    /// The first and last line (both included) to tint, for example those of a statement; null for none.
    /// </summary>
    public (int From, int To)? HighlightedLines
    {
        get => ((int From, int To)?)GetValue(HighlightedLinesProperty);
        set => SetValue(HighlightedLinesProperty, value);
    }

    /// <summary>
    /// The hooks to show in the margin. The collection is read when it is set: set a new one to change them. Null for none.
    /// </summary>
    public IEnumerable<HookMarkerItem>? Markers
    {
        get => (IEnumerable<HookMarkerItem>?)GetValue(MarkersProperty);
        set => SetValue(MarkersProperty, value);
    }

    /// <summary>
    /// Whether long lines wrap instead of scrolling sideways. False by default.
    /// </summary>
    public bool WordWrap
    {
        get => (bool)GetValue(WordWrapProperty);
        set => SetValue(WordWrapProperty, value);
    }

    /// <summary>
    /// What the button at the far right of the selected line works with (the data of <see cref="LineActionTemplate"/>); null shows none.
    /// </summary>
    public object? LineAction
    {
        get => GetValue(LineActionProperty);
        set => SetValue(LineActionProperty, value);
    }

    /// <summary>
    /// The look of what stands at the far right of the selected line; null shows nothing. A click on it is not one on the line.
    /// </summary>
    public DataTemplate? LineActionTemplate
    {
        get => (DataTemplate?)GetValue(LineActionTemplateProperty);
        set => SetValue(LineActionTemplateProperty, value);
    }

    /// <summary>
    /// Where the pointer is, relative to an element; a test, which must not move the pointer of the machine, replaces it.
    /// </summary>
    internal Func<MouseEventArgs, IInputElement, Point> PointerPosition { get; set; } = static (e, element) => e.GetPosition(element);

    /// <summary>
    /// The modifier keys held during a click; a test, which must not depend on the keyboard of the machine, replaces it.
    /// </summary>
    internal Func<ModifierKeys> PointerModifiers { get; set; } = static () => Keyboard.Modifiers;

    /// <summary>
    /// Scrolls a line into view when it is not on the screen; selects nothing. The request waits until the view is shown and laid out, and a later request, a new text or a new
    /// <see cref="SelectedLine"/> replaces it. A line the text does not have is ignored.
    /// </summary>
    /// <param name="line">The line, counted from 1.</param>
    public void ScrollToLine(int line)
    {
        if (HasLine(line))
        {
            _pendingScroll = line;
            QueueScroll();
        }
    }

    /// <inheritdoc/>
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_host is not null)
        {
            _host.Child = null;
        }

        // The template and the colours come from the same dictionary, so the colours are there now.
        _host = GetTemplateChild(_hostPartName) as Decorator;
        if (_host is not null)
        {
            _editor.SyntaxHighlighting ??= CodeHighlighting.Create(this);
            _host.Child = _editor;
        }
    }

    /// <inheritdoc/>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        base.OnPreviewKeyDown(e);
        var caret = _editor.TextArea.Caret;

        // A click on a header or a drawn line leaves the caret there; the keys go on from the line that is selected.
        if (_editor.TextArea.Selection.IsEmpty && HasShownLine(caret.Line) && SourceOf(caret.Line) == 0 && HasLine(SelectedLine))
        {
            MoveCaret(ShownOf(SelectedLine));
        }

        _caretLineBeforeKey = caret.Line;
        _textSelectedBeforeKey = !_editor.TextArea.Selection.IsEmpty;
        if (e.Handled)
        {
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && HasLine(SelectedLine))
        {
            e.Handled = true;
            LineHookRequested?.Invoke(this, new CodeLineEventArgs(SelectedLine));
        }
        else if (e.Key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.None && !HasLine(SelectedLine) && HasShownLine(caret.Line) && SourceOf(caret.Line) > 0)
        {
            // Nothing is selected yet: start at the caret instead of skipping its line.
            e.Handled = true;
            Activate(caret.Line);
            caret.BringCaretToView();
        }
    }

    private void Follow(FrameworkElement target, DependencyProperty targetProperty, DependencyProperty property) =>
        target.SetBinding(targetProperty, new Binding { Source = this, Path = new PropertyPath(property), Mode = BindingMode.OneWay });

    /// <summary>
    /// Whether the code has the line. An empty text has none, although the editor shows one.
    /// </summary>
    private bool HasLine(int line) => HasShownLine(ShownOf(line));

    private bool HasShownLine(int line) => line >= 1 && line <= _editor.Document.LineCount && _editor.Document.TextLength > 0;

    /// <summary>
    /// The line of the view that shows a line of the code; 0 when none does.
    /// </summary>
    internal int ShownOf(int line) => _lines.Length == 0 ? line : line >= 1 && line <= _shownLines.Length ? _shownLines[line - 1] : 0;

    // The line of the code a line of the view shows; 0 for a header and a drawn line.
    private int SourceOf(int shown) => _lines.Length == 0 ? shown : shown >= 1 && shown <= _lines.Length ? _lines[shown - 1].SourceLine ?? 0 : 0;

    // What a line of the view has to do with a hook; null for a line that is only code.
    private CodeLine? HookLineAt(int shown) =>
        shown >= 1 && shown <= _lines.Length && _lines[shown - 1] is { } line && (line.Kind != CodeLineKind.Game || line.IsStruck) ? line : null;

    /// <summary>
    /// What stands beside a line of the view in the margin of the line numbers; null for nothing.
    /// </summary>
    internal string? NumberOf(int shown)
    {
        if (_lines.Length == 0 || shown < 1 || shown > _lines.Length)
        {
            return shown.ToString(CultureInfo.CurrentCulture);
        }

        var line = _lines[shown - 1];

        return line.Number?.ToString(CultureInfo.CurrentCulture) ?? line.Kind switch
        {
            CodeLineKind.HookHeader => null,
            CodeLineKind.Removed => "−",
            _ => "+",
        };
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (_action.Owns(e.OriginalSource))
        {
            _press = null;
            _firstLine = e.ClickCount == 1 ? 0 : _firstLine;

            return;
        }

        var at = PointerPosition(e, _editor.TextArea.TextView);
        var line = PointerModifiers() == ModifierKeys.None ? LineAt(at) : null;

        // A header or a drawn line is no line of the code: a click on it picks nothing.
        if (line is { } on && SourceOf(on) == 0)
        {
            line = null;
        }

        // A double click is on one line, that of its first press: by the second, the lines may have moved under the pointer.
        if (e.ClickCount == 1)
        {
            _firstLine = line ?? 0;
        }
        else if (line is not null && _firstLine is { } first)
        {
            line = first == 0 ? null : first;
        }

        _press = line is { } pressed ? (pressed, at, e.ClickCount) : null;
    }

    // On the release: only then is it known that the press was not the start of a drag, and the editor has let go of the mouse (a listener may open a dialog).
    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (_press is not { } press)
        {
            return;
        }

        _press = null;
        var moved = PointerPosition(e, _editor.TextArea.TextView) - press.At;
        if (Math.Abs(moved.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(moved.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        if (press.Clicks == 1)
        {
            Activate(press.Line, keepInPlace: true);
        }
        // Only on the code itself, which starts at 0: the margins left of it (the hook dots, the line numbers) are on a line too, but a double click there asks for nothing.
        else if (press.Clicks == 2 && press.At.X >= 0 && HasShownLine(press.Line) && SourceOf(press.Line) > 0)
        {
            if (SelectedLine != SourceOf(press.Line))
            {
                Activate(press.Line);
            }
            else if (_editor.TextArea.Caret.Line != press.Line)
            {
                // The editor has selected the word that came under the pointer, on another line.
                MoveCaret(press.Line);
            }

            LineHookRequested?.Invoke(this, new CodeLineEventArgs(SourceOf(press.Line)));
        }
    }

    private void OnKeyDone(object sender, KeyEventArgs e)
    {
        // While text is selected the caret is only the end of it (Ctrl+A, Shift and an arrow): like a drag, that picks no line.
        if (!_editor.TextArea.Selection.IsEmpty)
        {
            return;
        }

        // A key that drops the selected text picks the line the caret is on then, although it may have been there before.
        var line = PassOverDrawnLines();
        if (line != _caretLineBeforeKey || (_textSelectedBeforeKey && SourceOf(line) != SelectedLine))
        {
            _caretLineBeforeKey = line;
            _textSelectedBeforeKey = false;
            Activate(line);
        }
    }

    // A key that brought the caret to a header or a drawn line takes it on to the next line of the code, the way it was going.
    private int PassOverDrawnLines()
    {
        var caret = _editor.TextArea.Caret;
        var line = caret.Line;
        if (_lines.Length == 0 || SourceOf(line) > 0)
        {
            return line;
        }

        var step = line >= _caretLineBeforeKey ? 1 : -1;
        var next = line;
        while (next >= 1 && next <= _lines.Length && SourceOf(next) == 0)
        {
            next += step;
        }

        // Nothing that way: back the other way.
        if (next < 1 || next > _lines.Length)
        {
            next = line;
            while (next >= 1 && next <= _lines.Length && SourceOf(next) == 0)
            {
                next -= step;
            }
        }

        if (next < 1 || next > _lines.Length)
        {
            return line;
        }

        caret.Line = next;
        caret.BringCaretToView();

        return next;
    }

    private int? LineAt(Point point)
    {
        var view = _editor.TextArea.TextView;
        view.EnsureVisualLines();

        return view.GetVisualLineFromVisualTop(point.Y + view.VerticalOffset)?.FirstDocumentLine.LineNumber;
    }

    // With keepInPlace (a click), the line stays where it is on the screen, although the room of a line above it goes with the selection.
    private void Activate(int line, bool keepInPlace = false)
    {
        var source = HasShownLine(line) ? SourceOf(line) : 0;
        if (source == 0)
        {
            return;
        }

        // A click in the line-number margin leaves the caret on the next line.
        if (_editor.TextArea.Caret.Line != line)
        {
            MoveCaret(line);
        }

        double? place = keepInPlace ? PlaceOf(line) : null;
        var roomsAbove = _action.Rooms.Where(room => room < line).ToList();

        _activating = source;
        try
        {
            // Not SetValue: that would remove a one-way binding.
            SetCurrentValue(SelectedLineProperty, source);
        }
        finally
        {
            _activating = 0;
        }

        // Where the view cannot scroll that far, the lines left behind keep their room, empty, and nothing moves.
        if (place is { } top && roomsAbove.Count > 0 && !ScrollBack(line, top))
        {
            _action.Leave(roomsAbove);
            ScrollBack(line, top);
        }

        LineActivated?.Invoke(this, new CodeLineEventArgs(source));
    }

    // How far down the view the top of a line is.
    private double PlaceOf(int line)
    {
        var view = _editor.TextArea.TextView;
        view.EnsureVisualLines();

        return view.GetVisualTopByDocumentLine(line) - view.VerticalOffset;
    }

    // Scrolls a line back to its place after a change of the heights; false when the view cannot scroll that far.
    private bool ScrollBack(int line, double place)
    {
        _editor.UpdateLayout();
        var moved = PlaceOf(line) - place;
        if (Math.Abs(moved) < 0.5)
        {
            return true;
        }

        _editor.ScrollToVerticalOffset(_editor.TextArea.TextView.VerticalOffset + moved);
        _editor.UpdateLayout();

        return Math.Abs(PlaceOf(line) - place) < 0.5;
    }

    private void OnTextChanged()
    {
        // While there are lines, they are what is shown; the text follows when they go.
        if (_lines.Length == 0)
        {
            Replace(Text ?? string.Empty);
            GoToSelectedLine();
        }
    }

    // Lines that show the same code leave the view where it is: the line at the top stays, and the selection needs no scroll.
    private void OnLinesChanged()
    {
        var view = _editor.TextArea.TextView;
        var before = CodeText();
        var top = view.VerticalOffset > 0 ? TopLine() : null;

        var hadChange = _lines.Any(static line => line.IsStruck);
        _lines = [.. Lines ?? []];
        _shownLines = ShownLinesOf(_lines);
        var same = string.Equals(before, _lines.Length == 0 ? Text ?? string.Empty : string.Join('\n', _lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text)), StringComparison.Ordinal);
        Replace(_lines.Length == 0 ? Text ?? string.Empty : string.Join('\n', _lines.Select(static line => line.Kind == CodeLineKind.HookHeader ? string.Empty : line.Text)));

        if (!same)
        {
            GoToSelectedLine();

            return;
        }

        if (HasLine(SelectedLine))
        {
            MoveCaret(ShownOf(SelectedLine));
        }

        if (top is { } kept && HasLine(kept.Line))
        {
            _editor.UpdateLayout();
            _editor.ScrollToVerticalOffset(view.GetVisualTopByDocumentLine(ShownOf(kept.Line)) - kept.Place);
        }

        // A change that has just arrived is brought up with the line it starts at, where that line is on the screen.
        if (!hadChange && Array.FindIndex(_lines, static line => line.IsStruck) is >= 0 and var struck && view.ActualHeight > 0)
        {
            _editor.UpdateLayout();
            var place = view.GetVisualTopByDocumentLine(struck + 1) - view.VerticalOffset;
            if (place >= 0 && place < view.ActualHeight)
            {
                ShowChange(struck + 1, struck + 1);
            }
        }

        QueueScroll();
    }

    private void Replace(string text)
    {
        _press = null;
        _firstLine = null;
        _editor.Document = new TextDocument(text);
        _action.Reset();
        _strips.Reset();
        ShowMarkers();
        ShowInjectionLine();
    }

    // The code that is on show, without what is drawn into it.
    private string CodeText() =>
        _lines.Length == 0 ? _editor.Document.Text : string.Join('\n', _lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));

    // The first line of the code on the screen, and how far down the view it is.
    private (int Line, double Place)? TopLine()
    {
        var view = _editor.TextArea.TextView;
        if (view.ActualHeight <= 0)
        {
            return null;
        }

        view.EnsureVisualLines();
        foreach (var visual in view.VisualLines)
        {
            var source = SourceOf(visual.FirstDocumentLine.LineNumber);
            if (source > 0)
            {
                return (source, visual.VisualTop - view.VerticalOffset);
            }
        }

        return null;
    }

    private static int[] ShownLinesOf(CodeLine[] lines)
    {
        var shown = new int[lines.Length == 0 ? 0 : lines.Max(static line => line.SourceLine ?? 0)];
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].SourceLine is { } source)
            {
                shown[source - 1] = i + 1;
            }
        }

        return shown;
    }

    private void ShowMarkers() => _gutter.SetMarkers(_lines.Length == 0 ? Markers : Markers?.Select(marker => marker with { Line = ShownOf(marker.Line) }));

    // The bolt is amber where the hook it stands for is flagged.
    private void ShowInjectionLine() => _gutter.SetInjectionLine(
        InjectionLine is { } line && ShownOf(line) is > 0 and var shown ? shown : null, _lines.Any(static line => line is { IsOwn: true, IsFlagged: true }));

    // Copied text is the code on show without the lines of the headers, which are strips and no text.
    private void OnCopying(object sender, DataObjectCopyingEventArgs e)
    {
        var selection = _editor.TextArea.Selection;
        if (_lines.Length == 0 || selection.IsEmpty || e.DataObject is not DataObject data)
        {
            return;
        }

        var document = _editor.Document;
        var copied = new List<string>();
        foreach (var segment in selection.Segments)
        {
            for (var line = document.GetLineByOffset(segment.StartOffset); line is not null && line.Offset <= segment.EndOffset; line = line.NextLine)
            {
                if (HookLineAt(line.LineNumber) is { Kind: CodeLineKind.HookHeader })
                {
                    continue;
                }

                var from = Math.Max(line.Offset, segment.StartOffset);
                copied.Add(document.GetText(from, Math.Max(0, Math.Min(line.EndOffset, segment.EndOffset) - from)));
            }
        }

        data.SetText(string.Join(Environment.NewLine, copied));
    }

    private void OnSelectedLineChanged(int line)
    {
        _action.Reset();
        RedrawLines();
        if (line != _activating)
        {
            GoToSelectedLine();
        }
    }

    private void OnInjectionLineChanged(int? line)
    {
        ShowInjectionLine();
        RedrawLines();
    }

    private void OnLineActionChanged() => _action.Show(LineAction, LineActionTemplate);

    // The line at the top stays there: with other heights the same offset would show another place.
    private void OnWordWrapChanged(bool wrap)
    {
        var view = _editor.TextArea.TextView;
        var top = view.ActualHeight > 0 ? view.GetDocumentLineByVisualTop(view.VerticalOffset)?.LineNumber : null;
        _editor.WordWrap = wrap;
        _action.Reset();
        if (top is > 1)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _editor.ScrollToVerticalOffset(view.GetVisualTopByDocumentLine(Math.Min(top.Value, _editor.Document.LineCount))));
        }
    }

    private void RedrawLines() => _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);

    private void GoToSelectedLine()
    {
        _pendingScroll = null;
        if (HasLine(SelectedLine))
        {
            MoveCaret(ShownOf(SelectedLine));
            ScrollToLine(SelectedLine);
        }
    }

    private void MoveCaret(int line)
    {
        _editor.TextArea.ClearSelection();
        _editor.TextArea.Caret.Position = new ICSharpCode.AvalonEdit.TextViewPosition(line, 1);
    }

    // Scrolling needs a laid-out view: it waits for the layout, and for the view to be shown and have a size.
    private void QueueScroll()
    {
        if (_pendingScroll is not null && !_scrollQueued)
        {
            _scrollQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Scroll);
        }
    }

    private void Scroll()
    {
        _scrollQueued = false;
        var view = _editor.TextArea.TextView;
        if (_pendingScroll is not { } wanted || !IsVisible || view.ActualHeight <= 0)
        {
            return;
        }

        _pendingScroll = null;
        if (!HasLine(wanted))
        {
            return;
        }

        // The lines drawn in front of it belong to what is looked for.
        var line = ShownOf(wanted);
        var first = line;
        while (first > 1 && SourceOf(first - 1) == 0)
        {
            first--;
        }

        if (view.GetVisualTopByDocumentLine(first) < view.VerticalOffset || view.GetVisualTopByDocumentLine(line) + view.DefaultLineHeight > view.VerticalOffset + view.ActualHeight)
        {
            _editor.ScrollToLine(line);
        }

        ShowChange(line, first);
    }

    // Where a line of the view starts a change, the end of it (the struck lines and what they read as) is brought up from under the edge, as far as the line at the
    // top of what belongs together allows.
    private void ShowChange(int line, int top)
    {
        if (HookLineAt(line) is not { IsStruck: true })
        {
            return;
        }

        // There is one change, and it ends with the last line of the shown hook.
        var last = Math.Max(line, Array.FindLastIndex(_lines, static each => each.Kind == CodeLineKind.OwnHook) + 1);

        _editor.UpdateLayout();
        var view = _editor.TextArea.TextView;
        // The whole height of the last line, which may be wrapped.
        var end = view.GetVisualTopByDocumentLine(last) + view.GetOrConstructVisualLine(_editor.Document.GetLineByNumber(last)).Height;
        var under = end - (view.VerticalOffset + view.ActualHeight);
        if (under > 0)
        {
            _editor.ScrollToVerticalOffset(Math.Min(view.VerticalOffset + under, view.GetVisualTopByDocumentLine(top)));
        }
    }

    /// <summary>
    /// Strikes through the code of the lines a hook changes, from their first letter on, and mutes it.
    /// </summary>
    private sealed class StrikeColorizer(CodeView owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            if (owner.HookLineAt(line.LineNumber) is not { IsStruck: true })
            {
                return;
            }

            var text = CurrentContext.Document.GetText(line);
            var from = line.Offset + text.Length - text.TrimStart().Length;
            if (from >= line.EndOffset)
            {
                return;
            }

            var muted = owner.TryFindResource("Brush.TextMuted") as Brush;
            ChangeLinePart(from, line.EndOffset, element =>
            {
                element.TextRunProperties.SetTextDecorations(TextDecorations.Strikethrough);
                if (muted is not null)
                {
                    element.TextRunProperties.SetForegroundBrush(muted);
                }
            });
        }
    }

    /// <summary>
    /// Fills the lines that stand out behind the text: the highlighted ones, the selected one, and over those the translucent fill of the injection line.
    /// </summary>
    private sealed class LineRenderer(CodeView owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (!textView.VisualLinesValid || !owner.HasShownLine(1))
            {
                return;
            }

            foreach (var visual in textView.VisualLines)
            {
                var line = owner.SourceOf(visual.FirstDocumentLine.LineNumber);
                if (line == 0)
                {
                    continue;
                }

                var area = new Rect(0, visual.VisualTop - textView.VerticalOffset, textView.ActualWidth, visual.Height);
                void Fill(string key) => drawingContext.DrawRectangle(owner.TryFindResource(key) as Brush, null, area);
                if (owner.HighlightedLines is { } range && line >= range.From && line <= range.To)
                {
                    Fill("Brush.InfoSoft");
                }

                if (line == owner.SelectedLine)
                {
                    Fill("Brush.Code.SelectedLine");
                }

                if (line == owner.InjectionLine)
                {
                    Fill("Brush.InjectionRow");
                }
            }
        }
    }
}
