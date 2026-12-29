using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.App.Models.Patching;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// The patch log: read-only, selectable text with each line coloured by its kind (<see cref="Kinds"/>), which comes from whoever wrote the line, never from its text.
/// The view follows the newest line while the log grows, unless the user has scrolled up or has text selected.
/// </summary>
internal sealed class LogView : TextEditor
{
    // Whether the end of the log was in sight when the user, or the view itself, last moved it: the end is then kept in sight.
    private bool _following = true;

    /// <summary>
    /// Identifies <see cref="Log"/>.
    /// </summary>
    public static readonly DependencyProperty LogProperty = DependencyProperty.Register(
        nameof(Log), typeof(string), typeof(LogView), new FrameworkPropertyMetadata(string.Empty, static (d, _) => ((LogView)d).OnLogChanged()));

    /// <summary>
    /// Identifies <see cref="Kinds"/>.
    /// </summary>
    public static readonly DependencyProperty KindsProperty = DependencyProperty.Register(
        nameof(Kinds), typeof(IReadOnlyList<PatchLogKind>), typeof(LogView), new FrameworkPropertyMetadata(null, static (d, _) => ((LogView)d).TextArea.TextView.Redraw()));

    /// <summary>
    /// Creates an empty view.
    /// </summary>
    public LogView()
    {
        IsReadOnly = true;
        WordWrap = false;
        ShowLineNumbers = false;
        HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;

        // The text area inside takes the focus; the editor around it would be a second stop that throws the focus back.
        IsTabStop = false;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.CutCopyWholeLine = false;
        Options.AllowScrollBelowDocument = false;
        SetResourceReference(ForegroundProperty, "Brush.Text");

        var area = TextArea;
        area.SetResourceReference(TextArea.SelectionBrushProperty, "Brush.Code.Selection");
        area.SelectionForeground = null;
        area.SelectionBorder = null;
        area.Caret.CaretBrush = Brushes.Transparent;
        area.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, new Binding { Source = this, Path = new PropertyPath(System.Windows.Automation.AutomationProperties.NameProperty), Mode = BindingMode.OneWay });
        area.TextView.LineTransformers.Add(new LineColours(this));
        DataObject.AddCopyingHandler(area, OnCopying);
        AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent, new System.Windows.Controls.ScrollChangedEventHandler(OnScrolled));

        // Nothing is undone in it, and every change of a log that grows would be remembered.
        Document.UndoStack.SizeLimit = 0;

        // Read-only text has no use for Tab, and the editor's own binding would keep the focus from leaving with it.
        var editing = area.DefaultInputHandler.Editing.InputBindings;
        foreach (var tab in editing.OfType<KeyBinding>().Where(static binding => binding.Key == Key.Tab).ToList())
        {
            editing.Remove(tab);
        }

        // Nor for undo and redo, which are the window's here.
        var commands = area.DefaultInputHandler.CommandBindings;
        foreach (var history in commands.Where(static binding => binding.Command == ApplicationCommands.Undo || binding.Command == ApplicationCommands.Redo).ToList())
        {
            commands.Remove(history);
        }
    }

    /// <summary>
    /// The log; its lines end with <c>\n</c>. Null is an empty log, which starts over: what comes next is followed. A change keeps what the old and the new text begin with, and the
    /// selection when the same text is still there.
    /// </summary>
    public string? Log
    {
        get => (string?)GetValue(LogProperty);
        set => SetValue(LogProperty, value);
    }

    /// <summary>
    /// What each line says, one entry a line. A line without one is in the plain colour.
    /// </summary>
    public IReadOnlyList<PatchLogKind>? Kinds
    {
        get => (IReadOnlyList<PatchLogKind>?)GetValue(KindsProperty);
        set => SetValue(KindsProperty, value);
    }

    private void OnLogChanged()
    {
        var log = Log ?? string.Empty;
        if (log.Length == 0)
        {
            Document.Text = string.Empty;
            _following = true;
            ScrollToHome();

            return;
        }

        var old = Document.Text;
        var start = SelectionStart;
        var selected = SelectedText;

        // Only what differs is replaced, so that the lines that stay keep their place.
        var kept = old.AsSpan().CommonPrefixLength(log);
        Document.Replace(kept, old.Length - kept, log[kept..]);
        if (selected.Length > 0)
        {
            var at = Math.Min(start, log.Length);
            var length = log.AsSpan(at).StartsWith(selected, StringComparison.Ordinal) ? selected.Length : 0;

            // Only when the change has moved or stretched it: selecting anew would turn round a selection that is being dragged upwards.
            if (SelectionStart != at || SelectionLength != length)
            {
                Select(at, length);
            }
        }
        else if (_following)
        {
            ScrollToNewest();
        }
    }

    // Down only: a long line the user has scrolled sideways to read stays where it is.
    private void ScrollToNewest() => ScrollToVerticalOffset(double.MaxValue);

    // Also raised when the log or the view changes size. A move up that shorter text does not explain is the user's, even when lines came or the view grew at the same moment: a view that
    // only grows moves up too, but stays at the end, where it goes on following anyway.
    private void OnScrolled(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        var resized = e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0;
        var movedByUser = resized ? e.VerticalChange < 0 && e.ExtentHeightChange >= 0 : e.VerticalChange != 0;
        if (!resized && !movedByUser)
        {
            return;
        }

        var atEnd = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 1;
        if (!movedByUser && _following && SelectionLength == 0 && !atEnd)
        {
            ScrollToNewest();
        }
        else
        {
            _following = atEnd;
        }
    }

    // The editor copies line ends as Windows writes them; the log is copied as it is.
    private static void OnCopying(object sender, DataObjectCopyingEventArgs e)
    {
        if (e.DataObject is DataObject data)
        {
            foreach (var format in new[] { DataFormats.UnicodeText, DataFormats.Text })
            {
                if (data.GetDataPresent(format, false) && data.GetData(format, false) is string text)
                {
                    data.SetData(format, text.ReplaceLineEndings("\n"));
                }
            }
        }
    }

    private sealed class LineColours(LogView owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            var index = line.LineNumber - 1;
            if (owner.Kinds is not { } kinds || index >= kinds.Count || line.Length == 0)
            {
                return;
            }

            var kind = kinds[index];
            var brush = owner.TryFindResource(kind switch
            {
                PatchLogKind.Applied => "Brush.Success",
                PatchLogKind.Skipped or PatchLogKind.Warning => "Brush.Warning",
                PatchLogKind.Failed => "Brush.Danger",
                PatchLogKind.Information => "Brush.TextMuted",
                _ => "Brush.Text",
            }) as Brush;
            ChangeLinePart(line.Offset, line.EndOffset, element =>
            {
                if (brush is not null)
                {
                    element.TextRunProperties.SetForegroundBrush(brush);
                }

                if (kind == PatchLogKind.Total)
                {
                    var face = element.TextRunProperties.Typeface;
                    element.TextRunProperties.SetTypeface(new Typeface(face.FontFamily, face.Style, FontWeights.Bold, face.Stretch));
                }
            });
        }
    }
}
