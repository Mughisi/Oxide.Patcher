using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.Desktop.Controls;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// Mouse input on the lines of a <see cref="CodeView"/>, without moving the pointer of the machine.
/// </summary>
internal static class CodeViewMouse
{
    /// <summary>
    /// The part of the view that draws the lines.
    /// </summary>
    public static TextView TextViewOf(CodeView view) => WindowHelpers.Descendants<TextView>(view).Single();

    /// <summary>
    /// The middle of a line of the code, in the coordinates of the text view.
    /// </summary>
    public static Point MiddleOf(CodeView view, int line) => MiddleOfShown(view, view.ShownOf(line));

    /// <summary>
    /// The middle of a line of the view, a header or a drawn line of a hook included, in the coordinates of the text view.
    /// </summary>
    public static Point MiddleOfShown(CodeView view, int line)
    {
        var text = TextViewOf(view);
        text.EnsureVisualLines();
        var visual = text.GetVisualLine(line) ?? throw new InvalidOperationException($"Line {line} of the view is not on the screen.");

        return new Point(20, visual.VisualTop - text.VerticalOffset + (visual.Height / 2));
    }

    /// <summary>
    /// Whether the whole line is on the screen.
    /// </summary>
    public static bool IsOnScreen(CodeView view, int line)
    {
        var text = TextViewOf(view);
        text.EnsureVisualLines();

        return text.GetVisualLine(view.ShownOf(line)) is { } visual && visual.VisualTop >= text.VerticalOffset - 0.5 && visual.VisualTop + visual.Height <= text.VerticalOffset + text.ActualHeight + 0.5;
    }

    /// <summary>
    /// Moves the pointer onto the code of a line, without a button down.
    /// </summary>
    public static void Move(CodeView view, int line)
    {
        var at = MiddleOf(view, line);
        view.PointerPosition = (_, _) => at;
        TextViewOf(view).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseMoveEvent });
    }

    /// <summary>
    /// Clicks a line of the code that is on the screen.
    /// </summary>
    public static void Click(CodeView view, int line, int clicks = 1) => ClickAt(view, MiddleOf(view, line), clicks);

    /// <summary>
    /// Clicks a line of the view that is on the screen.
    /// </summary>
    public static void ClickShown(CodeView view, int line, int clicks = 1) => ClickAt(view, MiddleOfShown(view, line), clicks);

    private static void ClickAt(CodeView view, Point at, int clicks)
    {
        Raise(view, Mouse.MouseDownEvent, at, clicks);
        Raise(view, Mouse.MouseUpEvent, at, clicks);
    }

    /// <summary>
    /// Clicks beside a line in a margin (the hook gutter, the line numbers), or on something in one.
    /// </summary>
    public static void ClickMargin(CodeView view, FrameworkElement target, int line, int clicks = 1)
    {
        var at = new Point(target.TranslatePoint(new Point(target.ActualWidth / 2, 0), TextViewOf(view)).X, MiddleOf(view, line).Y);
        view.PointerPosition = (_, _) => at;
        view.PointerModifiers = static () => ModifierKeys.None;

        // Only the two events the view listens to: the handler of the line numbers for the others reads the real pointer.
        KeyInput.WithNothingHeld(() =>
        {
            foreach (var routed in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseUpEvent })
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routed };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
                target.RaiseEvent(args);
            }
        });
    }

    // Mouse events carry no position of their own (WPF asks Windows where the pointer is, and a test must not move it), so the view is told where it is,
    // and which modifier keys are held: whatever someone holds at the machine is not part of the test.
    // The editor's own handlers cannot be told: they would move the caret to the pointer of the machine and scroll there. The presses and releases are raised
    // as handled, which leaves those handlers out and still reaches the view (its release handler takes handled events too).

    /// <summary>
    /// Raises a mouse event on the text of the view, a press preceded by its tunnelling event like the input system does.
    /// </summary>
    public static void Raise(CodeView view, RoutedEvent what, Point at, int clicks, bool shift = false)
    {
        if (what == Mouse.MouseDownEvent)
        {
            Raise(view, Mouse.PreviewMouseDownEvent, at, clicks, shift);
        }

        view.PointerPosition = (_, _) => at;
        view.PointerModifiers = () => shift ? ModifierKeys.Shift : ModifierKeys.None;
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = what, Handled = what != Mouse.PreviewMouseDownEvent };
        typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);

        // Code further up may ask for the real keyboard and buttons: none is held for it.
        KeyInput.WithNothingHeld(() => TextViewOf(view).RaiseEvent(args));
    }
}
