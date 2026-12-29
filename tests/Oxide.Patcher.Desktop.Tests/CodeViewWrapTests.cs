using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.TextFormatting;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Long lines of the code view: wrapping, and the button at the far right of the selected line, which never covers code.
/// </summary>
public class CodeViewWrapTests
{
    private const string _indent = "        ";

    private static readonly string _long = _indent + "Interface.CallHook(\"OnSomething\", " + string.Join(", ", Enumerable.Range(1, 40).Select(static i => "argument" + i.ToString(CultureInfo.InvariantCulture))) + ");";

    private static async Task<ViewHost<CodeView>> ShowAsync(string text, bool wrap, DataTemplate? action = null)
    {
        var view = new CodeView { Text = text, WordWrap = wrap, LineActionTemplate = action, LineAction = action is null ? null : "data" };
        var host = await ViewHost<CodeView>.ShowAsync(view, null, 700, 500);
        await host.SettleAsync();

        return host;
    }

    private static DataTemplate ButtonTemplate(RoutedEventHandler? clicked = null)
    {
        var button = new FrameworkElementFactory(typeof(Button));
        button.SetValue(ContentControl.ContentProperty, "Move hook here");
        button.SetValue(AutomationProperties.NameProperty, "Act");
        button.SetResourceReference(FrameworkElement.StyleProperty, "Style.Button.Line");
        if (clicked is not null)
        {
            button.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, clicked);
        }

        return new DataTemplate { VisualTree = button };
    }

    private static TextView TextViewOf(ViewHost<CodeView> host) => CodeViewMouse.TextViewOf(host.View);

    private static TextEditor Editor(ViewHost<CodeView> host) => WindowHelpers.Descendants<TextEditor>(host.View).Single();

    private static VisualLine LineAt(ViewHost<CodeView> host, int number)
    {
        var view = TextViewOf(host);
        view.EnsureVisualLines();

        return view.GetVisualLine(number) ?? throw new InvalidOperationException($"Line {number} is not on the screen.");
    }

    // Where the first character of a row of a line is, in from the left of the text.
    private static double LeftOfRow(VisualLine line, int row)
    {
        var column = line.TextLines.Take(row).Sum(static text => text.Length);

        return line.TextLines[row].GetDistanceFromCharacterHit(new CharacterHit(column, 0));
    }

    private static Button? ButtonOf(ViewHost<CodeView> host) =>
        WindowHelpers.Descendants<Button>(host.View).SingleOrDefault(static button => AutomationProperties.GetName(button) == "Act" && button.IsVisible);

    private static Rect Bounds(ViewHost<CodeView> host, FrameworkElement element) => element.TransformToAncestor(TextViewOf(host)).TransformBounds(new Rect(element.RenderSize));

    // The rectangles of the text of a line, row by row, in the coordinates of the text view.
    private static List<Rect> TextOf(ViewHost<CodeView> host, int number)
    {
        var view = TextViewOf(host);
        var line = LineAt(host, number);
        var rows = new List<Rect>();
        var length = line.Document.GetLineByNumber(number).Length;
        var column = 0;
        foreach (var row in line.TextLines)
        {
            var last = Math.Min(column + row.Length, length);
            if (last > column)
            {
                var from = row.GetDistanceFromCharacterHit(new CharacterHit(column, 0));
                var to = row.GetDistanceFromCharacterHit(new CharacterHit(last - 1, 1));
                var top = line.GetTextLineVisualYPosition(row, VisualYPosition.TextTop) - view.VerticalOffset;
                var bottom = line.GetTextLineVisualYPosition(row, VisualYPosition.TextBottom) - view.VerticalOffset;
                rows.Add(new Rect(from - view.HorizontalOffset, top, to - from, bottom - top));
            }

            column += row.Length;
        }

        return rows;
    }

    // How many characters of the font fit in a row.
    private static int Columns(ViewHost<CodeView> host) => (int)(TextViewOf(host).ActualWidth / TextViewOf(host).WideSpaceWidth);

    private static void NeverCovers(ViewHost<CodeView> host, int line, Button button)
    {
        var bounds = Bounds(host, button);
        foreach (var row in TextOf(host, line))
        {
            var overlap = Rect.Intersect(bounds, row);
            Assert.True(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5, $"The button at {bounds} covers the text at {row}.");
        }

        // At the far right of the line.
        Assert.InRange(TextViewOf(host).ActualWidth - bounds.Right, 0, 12);
    }

    [Fact]
    public void A_long_line_wraps_with_the_rows_that_follow_indented_past_its_indentation()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a\n" + _long + "\nb", wrap: true);

            var line = LineAt(host, 2);
            Assert.True(line.TextLines.Count > 2);
            var indent = _indent.Length * TextViewOf(host).WideSpaceWidth;
            Assert.All(Enumerable.Range(1, line.TextLines.Count - 1), row => Assert.True(LeftOfRow(line, row) >= indent + 8, $"Row {row} starts at {LeftOfRow(line, row)}."));
            Assert.Equal(3, Editor(host).Document.LineCount);
            Assert.Equal(line.TextLines.Count * LineAt(host, 1).Height, line.Height, 1);

            // What is copied is the line as it is.
            Editor(host).Select(Editor(host).Document.GetLineByNumber(2).Offset, _long.Length);
            Assert.Equal(_long, Editor(host).SelectedText);

            host.View.WordWrap = false;
            await host.SettleAsync();
            Assert.Single(LineAt(host, 2).TextLines);
            Assert.True(Editor(host).ExtentWidth > Editor(host).ViewportWidth);
        });
    }

    [Fact]
    public void A_click_on_a_row_that_follows_selects_the_line_and_the_whole_line_is_highlighted()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a\n" + _long + "\nb", wrap: true);
            var view = TextViewOf(host);
            var line = LineAt(host, 2);
            var at = new Point(120, line.VisualTop - view.VerticalOffset + line.Height - 4);

            CodeViewMouse.Raise(host.View, Mouse.MouseDownEvent, at, 1);
            CodeViewMouse.Raise(host.View, Mouse.MouseUpEvent, at, 1);
            await host.SettleAsync();

            Assert.Equal(2, host.View.SelectedLine);
        });
    }

    [Fact]
    public void Scrolling_to_a_line_among_wrapped_lines_brings_it_on_the_screen()
    {
        StaRunner.RunAsync(async () =>
        {
            var text = string.Join('\n', Enumerable.Range(1, 300).Select(static i => i % 3 == 0 ? _long : "int a = 0;"));
            using var host = await ShowAsync(text, wrap: true);

            host.View.ScrollToLine(250);
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(host.View, 250));

            host.View.SelectedLine = 30;
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(host.View, 30));
        });
    }

    [Fact]
    public void The_hook_dot_of_a_wrapped_line_stands_beside_its_first_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a\n" + _long + "\nb", wrap: true);
            host.View.Markers = [new HookMarkerItem(2, "A hook", false)];
            await host.SettleAsync();

            var margin = WindowHelpers.Descendants<HookGutterMargin>(host.View).Single();
            var dot = WindowHelpers.Descendants<Border>(margin).Single();
            var middle = dot.TranslatePoint(new Point(0, dot.ActualHeight / 2), TextViewOf(host)).Y;
            var line = LineAt(host, 2);
            Assert.Equal(line.VisualTop + (TextViewOf(host).DefaultLineHeight / 2), middle, 1.5);
        });
    }

    [Fact]
    public void The_button_stands_at_the_right_of_the_selected_line_and_goes_with_the_selection()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("int a = 0;\nint b = 1;\nint c = 2;", wrap: true, ButtonTemplate());
            Assert.Null(ButtonOf(host));

            host.View.SelectedLine = 2;
            await host.SettleAsync();

            var button = ButtonOf(host)!;
            var line = LineAt(host, 2);
            var bounds = Bounds(host, button);
            Assert.Equal(line.VisualTop + (line.Height / 2), bounds.Top + (bounds.Height / 2), 1.5);
            Assert.Equal(TextViewOf(host).DefaultLineHeight, line.Height, 1);
            NeverCovers(host, 2, button);

            host.View.SelectedLine = 3;
            await host.SettleAsync();
            Assert.Equal(LineAt(host, 3).VisualTop, Bounds(host, ButtonOf(host)!).Top, 2.0);

            host.View.LineAction = null;
            await host.SettleAsync();
            Assert.Null(ButtonOf(host));
        });
    }

    [Theory]
    [InlineData(false, 3, 0)]
    [InlineData(true, 1, -2)]
    [InlineData(true, 2, -4)]
    public void A_line_without_room_beside_its_text_gets_room_under_it_for_the_button(bool wrap, int screens, int short_)
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a\nb\nc", wrap, ButtonTemplate());
            var line = new string('x', (screens * Columns(host)) + short_);
            host.View.Text = "a\n" + line + "\nc";
            await host.SettleAsync();
            var height = LineAt(host, 2).Height;

            host.View.SelectedLine = 2;
            await host.SettleAsync();

            var button = ButtonOf(host)!;
            var taken = LineAt(host, 2);
            Assert.True(taken.Height > height + (button.ActualHeight / 2), $"{taken.Height} after {height}.");
            NeverCovers(host, 2, button);
            var bounds = Bounds(host, button);
            Assert.InRange(bounds.Bottom, TextOf(host, 2)[^1].Bottom, taken.VisualTop + taken.Height + 1.5);

            // The text is as it was, and the line without the selection too.
            Assert.Equal("a\n" + line + "\nc", Editor(host).Text);
            host.View.SelectedLine = 1;
            await host.SettleAsync();
            Assert.Equal(height, LineAt(host, 2).Height, 1);
        });
    }

    [Fact]
    public void A_wrapped_line_whose_last_row_is_short_has_the_button_on_that_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a", wrap: true, ButtonTemplate());
            host.View.Text = new string('x', Columns(host) + 8) + "\nb";
            await host.SettleAsync();
            var height = LineAt(host, 1).Height;

            host.View.SelectedLine = 1;
            await host.SettleAsync();

            var button = ButtonOf(host)!;
            Assert.Equal(2, LineAt(host, 1).TextLines.Count);
            Assert.Equal(height, LineAt(host, 1).Height, 1);
            NeverCovers(host, 1, button);
            Assert.Equal(TextOf(host, 1)[^1].Top, Bounds(host, button).Top, 2.0);
        });
    }

    [Fact]
    public void A_narrower_view_gives_the_line_room_and_a_wider_one_takes_it_back()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a", wrap: false, ButtonTemplate());
            host.View.Text = new string('x', 50) + "\nb";
            host.View.SelectedLine = 1;
            await host.SettleAsync();
            var height = LineAt(host, 1).Height;
            Assert.Equal(TextViewOf(host).DefaultLineHeight, height, 1);

            host.Window.Width = 420;
            await host.SettleAsync();
            Assert.True(LineAt(host, 1).Height > height + 5);
            NeverCovers(host, 1, ButtonOf(host)!);

            host.Window.Width = 900;
            await host.SettleAsync();
            Assert.Equal(height, LineAt(host, 1).Height, 1);
            NeverCovers(host, 1, ButtonOf(host)!);
        });
    }

    [Fact]
    public void A_click_on_the_button_runs_it_and_is_no_click_on_the_line()
    {
        StaRunner.RunAsync(async () =>
        {
            var clicked = 0;
            using var host = await ShowAsync("int a = 0;\nint b = 1;", wrap: true, ButtonTemplate((_, _) => clicked++));
            host.View.SelectedLine = 2;
            await host.SettleAsync();
            var told = new List<int>();
            host.View.LineActivated += (_, e) => told.Add(e.Line);
            host.View.LineHookRequested += (_, e) => told.Add(e.Line);
            var button = ButtonOf(host)!;
            var at = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), TextViewOf(host));
            host.View.PointerPosition = (_, _) => at;
            host.View.PointerModifiers = static () => ModifierKeys.None;

            KeyInput.WithNothingHeld(() =>
            {
                foreach (var routed in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent, Mouse.MouseUpEvent })
                {
                    button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routed });
                }
            });
            WindowHelpers.Click(button);
            await host.SettleAsync();

            Assert.Empty(told);
            Assert.Equal(2, host.View.SelectedLine);
            Assert.Equal(1, clicked);
        });
    }

    private static double TopOnScreen(ViewHost<CodeView> host, int line) => LineAt(host, line).VisualTop - TextViewOf(host).VerticalOffset;

    private static void PressAt(ViewHost<CodeView> host, Point at, int clicks)
    {
        CodeViewMouse.Raise(host.View, Mouse.MouseDownEvent, at, clicks);
        CodeViewMouse.Raise(host.View, Mouse.MouseUpEvent, at, clicks);
    }

    // The view cannot scroll at all, is in the middle of its text, or is at the end of it: the room of the line left behind must move the line clicked in none of them.
    [Theory]
    [InlineData(6, 2, false)]
    [InlineData(80, 30, false)]
    [InlineData(80, 72, true)]
    public void A_double_click_below_a_line_with_room_asks_for_a_hook_on_the_line_clicked_which_stays_where_it_is(int lines, int longLine, bool atTheEnd)
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("a", wrap: true, ButtonTemplate());
            var long_ = new string('x', Columns(host) - 2);
            host.View.Text = string.Join('\n', Enumerable.Range(1, lines).Select(i => i == longLine ? long_ : "int a = 0;"));
            await host.SettleAsync();
            var view = TextViewOf(host);
            var one = view.DefaultLineHeight;
            var target = longLine + 3;
            if (lines > 20 && !atTheEnd)
            {
                Editor(host).ScrollToVerticalOffset((longLine - 5) * one);
                await host.SettleAsync();
            }

            host.View.SelectedLine = longLine;
            await host.SettleAsync();
            Assert.True(LineAt(host, longLine).Height > one + 5, "The long line has room under it.");
            if (atTheEnd)
            {
                Editor(host).ScrollToEnd();
                await host.SettleAsync();
            }

            var asked = new List<int>();
            host.View.LineHookRequested += (_, e) => asked.Add(e.Line);
            var before = TopOnScreen(host, target);
            var at = new Point(20, before + (one / 2));

            PressAt(host, at, 1);
            await host.SettleAsync();
            Assert.Equal(target, host.View.SelectedLine);
            Assert.Equal(before, TopOnScreen(host, target), 1.0);

            PressAt(host, at, 2);
            await host.SettleAsync();
            Assert.Equal([target], asked);
            Assert.Equal(target, host.View.SelectedLine);

            // Room that was left behind goes with the next line selected.
            host.View.SelectedLine = 1;
            await host.SettleAsync();
            host.View.ScrollToLine(longLine);
            await host.SettleAsync();
            Assert.Equal(one, LineAt(host, longLine).Height, 1);
        });
    }

    [Fact]
    public void The_second_press_of_a_double_click_is_on_the_line_of_the_first_although_the_lines_have_moved()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("int a = 0;\nint b = 1;\nint c = 2;", wrap: true, ButtonTemplate());
            var asked = new List<int>();
            host.View.LineHookRequested += (_, e) => asked.Add(e.Line);

            PressAt(host, CodeViewMouse.MiddleOf(host.View, 2), 1);
            await host.SettleAsync();
            var at = CodeViewMouse.MiddleOf(host.View, 3);
            CodeViewMouse.Raise(host.View, Mouse.MouseDownEvent, at, 2);

            // What the editor does itself at a second press: it selects the word under the pointer.
            Editor(host).Select(Editor(host).Document.GetLineByNumber(3).Offset, 3);
            CodeViewMouse.Raise(host.View, Mouse.MouseUpEvent, at, 2);
            await host.SettleAsync();

            Assert.Equal([2], asked);
            Assert.Equal(2, host.View.SelectedLine);
            Assert.Equal(2, Editor(host).TextArea.Caret.Line);
            Assert.True(Editor(host).TextArea.Selection.IsEmpty);
        });
    }

    // The editor's own mouse handlers ask Windows where the pointer is, and would move the caret and scroll to wherever the pointer of the machine happens to be.
    [Fact]
    public void A_press_of_the_tests_is_not_followed_to_the_pointer_of_the_machine()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync("int a = 0;\nint b = 1;\nint c = 2;", wrap: true);

            CodeViewMouse.Raise(host.View, Mouse.MouseDownEvent, CodeViewMouse.MiddleOf(host.View, 2), 1);

            Assert.False(Editor(host).TextArea.IsMouseCaptured, "The editor's own handler took the press.");
            Assert.Equal(1, Editor(host).TextArea.Caret.Line);
            CodeViewMouse.Raise(host.View, Mouse.MouseUpEvent, CodeViewMouse.MiddleOf(host.View, 2), 1);
        });
    }

    [Fact]
    public void The_button_of_a_line_that_is_off_the_screen_is_not_there_to_be_pressed()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(string.Join('\n', Enumerable.Repeat("int a = 0;", 300)), wrap: true, ButtonTemplate());
            host.View.SelectedLine = 2;
            await host.SettleAsync();
            Assert.NotNull(ButtonOf(host));

            Editor(host).ScrollToVerticalOffset(100 * TextViewOf(host).DefaultLineHeight);
            await host.SettleAsync();
            Assert.Null(ButtonOf(host));

            Editor(host).ScrollToVerticalOffset(0);
            await host.SettleAsync();
            Assert.NotNull(ButtonOf(host));
        });
    }
}
