using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Themes;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The read-only code view: its text, selection, marks, colours and what it tells its user.
/// </summary>
public class CodeViewTests
{
    private static string Lines(int count) => string.Join('\n', Enumerable.Range(1, count).Select(static i => "int line" + i.ToString(CultureInfo.InvariantCulture) + " = 0;"));

    private static async Task<ViewHost<CodeView>> ShowAsync(string text, object? dataContext = null)
    {
        var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = text }, dataContext, 700, 500);
        await host.SettleAsync();

        return host;
    }

    private static T Part<T>(ViewHost<CodeView> host)
        where T : DependencyObject =>
        WindowHelpers.Descendants<T>(host.View).Single();

    private static TextEditor Editor(ViewHost<CodeView> host) => Part<TextEditor>(host);

    private static TextArea Area(ViewHost<CodeView> host) => Part<TextArea>(host);

    private static TextView TextViewOf(ViewHost<CodeView> host) => Part<TextView>(host);

    /// <summary>
    /// What the view told its user, in order: <c>activated 3</c>, <c>hook 3</c>.
    /// </summary>
    private static List<string> Record(CodeView view)
    {
        var told = new List<string>();
        view.LineActivated += (_, e) => told.Add(string.Create(CultureInfo.InvariantCulture, $"activated {e.Line}"));
        view.LineHookRequested += (_, e) => told.Add(string.Create(CultureInfo.InvariantCulture, $"hook {e.Line}"));

        return told;
    }

    private static Point MiddleOf(ViewHost<CodeView> host, int line) => CodeViewMouse.MiddleOf(host.View, line);

    private static void RaiseMouse(ViewHost<CodeView> host, RoutedEvent what, Point at, int clicks, bool shift = false) => CodeViewMouse.Raise(host.View, what, at, clicks, shift);

    private static void Click(ViewHost<CodeView> host, int line, int clicks = 1) => CodeViewMouse.Click(host.View, line, clicks);

    /// <summary>
    /// The colour of the background of a line, at the right end of the text view, where there is no text.
    /// </summary>
    private static Color BackgroundOf(ViewHost<CodeView> host, int line)
    {
        var view = TextViewOf(host);
        var at = view.TranslatePoint(new Point(view.ActualWidth - 30, MiddleOf(host, line).Y), host.View);
        var bitmap = new RenderTargetBitmap((int)host.View.ActualWidth, (int)host.View.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host.View);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect((int)at.X, (int)at.Y, 1, 1), pixel, 4, 0);

        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static Color Theme(ViewHost<CodeView> host, string key) => ((SolidColorBrush)host.View.FindResource(key)).Color;

    private static bool IsOnScreen(ViewHost<CodeView> host, int line) => CodeViewMouse.IsOnScreen(host.View, line);

    [Fact]
    public void Shows_the_text_read_only_and_with_line_numbers()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(5));
            var editor = Editor(host);

            Assert.Equal(Lines(5), editor.Text);
            Assert.True(editor.IsReadOnly);
            Assert.True(editor.ShowLineNumbers);
            Assert.False(editor.WordWrap);
            Assert.Single(WindowHelpers.Descendants<LineNumberMargin>(host.View));
            Assert.Equal("Decompiled code", AutomationProperties.GetName(host.View));
            Assert.Equal("Decompiled code", AutomationProperties.GetName(Area(host)));

            // Typing changes nothing.
            Area(host).Focus();
            Area(host).PerformTextInput("x");
            Assert.Equal(Lines(5), editor.Text);

            host.View.Text = "return;";
            Assert.Equal("return;", editor.Text);
        });
    }

    [Fact]
    public void A_null_text_is_an_empty_view()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(5));
            var told = Record(host.View);

            host.View.Text = null!;
            await host.SettleAsync();
            Assert.Equal(string.Empty, Editor(host).Text);

            // Nothing to select: the empty document has a line of its own, which is not a line of code.
            Click(host, 1);
            KeyInput.Press(Area(host), Key.Down);
            KeyInput.Press(Area(host), Key.Enter, control: true);
            Assert.Empty(told);
            Assert.Equal(0, host.View.SelectedLine);
        });
    }

    [Fact]
    public void Setting_SelectedLine_highlights_that_line_and_clicking_a_line_sets_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            var told = Record(host.View);
            var plain = BackgroundOf(host, 3);
            Assert.Equal(Theme(host, "Brush.Surface"), plain);

            host.View.SelectedLine = 3;
            await host.SettleAsync();
            Assert.Equal(Theme(host, "Brush.Code.SelectedLine"), BackgroundOf(host, 3));
            Assert.Equal(plain, BackgroundOf(host, 4));

            Click(host, 7);
            await host.SettleAsync();
            Assert.Equal(7, host.View.SelectedLine);
            Assert.Equal(plain, BackgroundOf(host, 3));
            Assert.Equal(Theme(host, "Brush.Code.SelectedLine"), BackgroundOf(host, 7));
            Assert.Equal(["activated 7"], told);

            // A click on the line that is selected already is a gesture too: the selection may stand for a part of the line.
            Click(host, 7);
            Assert.Equal(["activated 7", "activated 7"], told);

            // No line, and a line the text does not have: nothing is highlighted.
            foreach (var none in new[] { 0, 99, -1 })
            {
                host.View.SelectedLine = none;
                await host.SettleAsync();
                Assert.All(Enumerable.Range(1, 10), line => Assert.Equal(plain, BackgroundOf(host, line)));
            }
        });
    }

    [Fact]
    public void A_drag_a_shift_click_and_a_click_below_the_text_do_not_activate_a_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            var told = Record(host.View);
            var view = TextViewOf(host);

            RaiseMouse(host, Mouse.MouseDownEvent, MiddleOf(host, 2), 1);
            RaiseMouse(host, Mouse.MouseUpEvent, MiddleOf(host, 6), 1);

            // Shift and a click extend the selected text.
            RaiseMouse(host, Mouse.MouseDownEvent, MiddleOf(host, 4), 1, shift: true);
            RaiseMouse(host, Mouse.MouseUpEvent, MiddleOf(host, 4), 1, shift: true);

            var below = new Point(20, view.ActualHeight - 2);
            RaiseMouse(host, Mouse.MouseDownEvent, below, 1);
            RaiseMouse(host, Mouse.MouseUpEvent, below, 1);

            Assert.Empty(told);
            Assert.Equal(0, host.View.SelectedLine);
        });
    }

    private sealed class Model : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        // Like the view model of the application: only the model itself sets the line.
        public int SelectedLine { get; private set; }

        public int TwoWayLine { get; set; }

        public List<int> Selected { get; } = [];

        public void SelectFromIl(int line)
        {
            SelectedLine = line;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedLine)));
        }

        public void SelectLine(int line)
        {
            Selected.Add(line);
            SelectFromIl(line);
        }
    }

    [Fact]
    public void A_line_the_model_selects_is_followed_without_telling_the_model_that_the_user_selected_a_line()
    {
        StaRunner.RunAsync(async () =>
        {
            var model = new Model();
            using var host = await ShowAsync(Lines(200), model);
            host.View.SetBinding(CodeView.SelectedLineProperty, new Binding(nameof(Model.SelectedLine)) { Mode = BindingMode.OneWay });
            host.View.LineActivated += (_, e) => model.SelectLine(e.Line);
            var told = Record(host.View);

            // A row of the IL was picked: the view goes there and says nothing, also when the caret has to move and the text has to scroll.
            model.SelectFromIl(150);
            await host.SettleAsync();
            Assert.Equal(150, host.View.SelectedLine);
            Assert.Equal(150, Area(host).Caret.Line);
            Assert.True(IsOnScreen(host, 150));
            model.SelectFromIl(0);
            model.SelectFromIl(3);
            host.View.Text = Lines(100);
            await host.SettleAsync();
            Assert.Equal(3, host.View.SelectedLine);
            Assert.Empty(told);
            Assert.Empty(model.Selected);

            // The user's gestures are told once each, and the binding survives them.
            Click(host, 5);
            KeyInput.Press(Area(host), Key.Down);
            Assert.Equal([5, 6], model.Selected);
            Assert.Equal(["activated 5", "activated 6"], told);
            model.SelectFromIl(9);
            Assert.Equal(9, host.View.SelectedLine);
            Assert.Equal([5, 6], model.Selected);

            // "Hook here" on the line the model selected does not select it again: that would lose which part of the line is meant.
            KeyInput.Press(Area(host), Key.Enter, control: true);
            Assert.Equal([5, 6], model.Selected);
            Assert.Equal("hook 9", told[^1]);
        });
    }

    [Fact]
    public void SelectedLine_binds_two_way_by_default()
    {
        StaRunner.RunAsync(async () =>
        {
            var model = new Model();
            using var host = await ShowAsync(Lines(10), model);
            host.View.SetBinding(CodeView.SelectedLineProperty, new Binding(nameof(Model.TwoWayLine)));

            Click(host, 4);
            Assert.Equal(4, model.TwoWayLine);
        });
    }

    [Fact]
    public void The_arrow_keys_move_the_selected_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(200));
            var told = Record(host.View);
            var area = Area(host);
            area.Focus();

            // Without a selection the first key selects the line the caret is on.
            KeyInput.Press(area, Key.Down);
            Assert.Equal(1, host.View.SelectedLine);
            KeyInput.Press(area, Key.Down);
            KeyInput.Press(area, Key.Down);
            Assert.Equal(3, host.View.SelectedLine);
            KeyInput.Press(area, Key.Up);
            Assert.Equal(2, host.View.SelectedLine);
            Assert.Equal(["activated 1", "activated 2", "activated 3", "activated 2"], told);

            // A key that stays on the line is not a new selection.
            KeyInput.Press(area, Key.Right);
            Assert.Equal(4, told.Count);

            // From where the model put the selection.
            host.View.SelectedLine = 120;
            await host.SettleAsync();
            KeyInput.Press(area, Key.Down);
            Assert.Equal(121, host.View.SelectedLine);
            KeyInput.Press(area, Key.End, control: true);
            Assert.Equal(200, host.View.SelectedLine);
        });
    }

    [Fact]
    public void Selecting_all_the_text_does_not_pick_a_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(20));
            var area = Area(host);
            area.Focus();
            host.View.SelectedLine = 3;
            await host.SettleAsync();
            var told = Record(host.View);

            KeyInput.Press(area, Key.A, control: true);
            Assert.Equal(Lines(20), area.Selection.GetText());
            Assert.Equal(3, host.View.SelectedLine);
            Assert.Empty(told);

            // Copying what is selected does not either, and Ctrl+Enter still means the selected line.
            KeyInput.Press(area, Key.Enter, control: true);
            Assert.Equal(["hook 3"], told);

            // A plain arrow drops the selected text and picks the line it ends up on, also when that is the line the caret was on.
            KeyInput.Press(area, Key.Down);
            Assert.True(area.Selection.IsEmpty);
            Assert.Equal(20, host.View.SelectedLine);
            Assert.Equal(["hook 3", "activated 20"], told);
        });
    }

    [Fact]
    public void Extending_the_selected_text_with_the_keyboard_does_not_pick_lines()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(20));
            var area = Area(host);
            area.Focus();
            host.View.SelectedLine = 3;
            await host.SettleAsync();
            var told = Record(host.View);

            for (var i = 0; i < 2; i++)
            {
                KeyInput.Press(area, Key.Down, shift: true);
            }

            Assert.Equal(5, area.Caret.Line);
            Assert.False(area.Selection.IsEmpty);
            Assert.Equal(3, host.View.SelectedLine);
            Assert.Empty(told);

            KeyInput.Press(area, Key.Down);
            Assert.Equal(6, host.View.SelectedLine);
            Assert.Equal(["activated 6"], told);
        });
    }

    [Fact]
    public void Tab_goes_into_the_code_and_out_of_it_in_one_step_each_way()
    {
        StaRunner.RunAsync(async () =>
        {
            var before = new Button { Content = "before" };
            var after = new Button { Content = "after" };
            var code = new CodeView { Text = Lines(5), Height = 200 };
            using var host = await ViewHost<StackPanel>.ShowAsync(new StackPanel { Children = { before, code, after } }, null);
            var area = WindowHelpers.Descendants<TextArea>(code).Single();

            // The editor leaves the key to the window, which moves the focus with it.
            area.Focus();
            Assert.Same(area, Keyboard.FocusedElement);
            Assert.False(KeyInput.Press(area, Key.Tab));
            area.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            Assert.Same(after, Keyboard.FocusedElement);

            after.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Assert.Same(area, Keyboard.FocusedElement);
            area.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Assert.Same(before, Keyboard.FocusedElement);
            before.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            Assert.Same(area, Keyboard.FocusedElement);
        });
    }

    [Fact]
    public void Ctrl_C_copies_the_selection()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            var area = Area(host);
            area.Focus();

            // Taken before it reaches the clipboard: a test must not change the clipboard of the machine.
            var copied = new List<string>();
            DataObject.AddCopyingHandler(area, (_, e) =>
            {
                copied.Add((string)e.DataObject.GetData(DataFormats.UnicodeText));
                e.CancelCommand();
            });
            host.View.SelectedLine = 2;
            area.Selection = Selection.Create(area, 4, 9);
            KeyInput.Press(area, Key.C, control: true);

            Assert.Equal(["line1"], copied);
        });
    }

    [Fact]
    public void The_injection_line_is_marked_distinctly_from_the_selection()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            var plain = BackgroundOf(host, 4);

            host.View.InjectionLine = 4;
            host.View.SelectedLine = 6;
            host.View.HighlightedLines = (8, 9);
            await host.SettleAsync();
            var injection = BackgroundOf(host, 4);
            var selection = BackgroundOf(host, 6);
            var highlighted = BackgroundOf(host, 8);
            Assert.Equal(4, new[] { plain, injection, selection, highlighted }.Distinct().Count());
            Assert.Equal(highlighted, BackgroundOf(host, 9));
            Assert.Equal(plain, BackgroundOf(host, 7));
            Assert.Equal(plain, BackgroundOf(host, 10));

            // Selected as well: still marked, and different from either alone.
            host.View.SelectedLine = 4;
            await host.SettleAsync();
            Assert.Equal(3, new[] { injection, selection, BackgroundOf(host, 4) }.Distinct().Count());

            host.View.InjectionLine = null;
            host.View.HighlightedLines = null;
            await host.SettleAsync();
            Assert.Equal(selection, BackgroundOf(host, 4));
            Assert.Equal(plain, BackgroundOf(host, 8));
        });
    }

    [Fact]
    public void Markers_are_drawn_in_the_gutter_with_a_tooltip_naming_the_hooks_and_two_markers_on_one_line_list_both()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(200));
            var gutter = Part<HookGutterMargin>(host);
            FrameworkElement[] Glyphs() => [.. WindowHelpers.Descendants<Border>(gutter)];
            Assert.Empty(Glyphs());

            host.View.Markers =
            [
                new HookMarkerItem(5, "OnPlayerHurt", false),
                new HookMarkerItem(2, "OnPlayerDeath", false),
                new HookMarkerItem(5, "CanBeHurt", true),
                new HookMarkerItem(180, "FarAway", false),
                new HookMarkerItem(0, "Nowhere", false),
                new HookMarkerItem(999, "BeyondTheText", false),
            ];
            await host.SettleAsync();

            var glyphs = Glyphs();
            Assert.Equal(["OnPlayerDeath", "OnPlayerHurt\nCanBeHurt"], glyphs.Select(static glyph => (string)glyph.ToolTip));
            Assert.Equal(Theme(host, "Brush.Info"), ((SolidColorBrush)((Border)glyphs[0]).Background).Color);
            Assert.Equal(Theme(host, "Brush.Danger"), ((SolidColorBrush)((Border)glyphs[1]).Background).Color);

            // Each beside its line.
            var view = TextViewOf(host);
            foreach (var (glyph, line) in glyphs.Zip([2, 5]))
            {
                Assert.True(glyph.ActualHeight > 5 && glyph.ActualWidth > 5);
                var middle = glyph.TranslatePoint(new Point(glyph.ActualWidth / 2, glyph.ActualHeight / 2), view);
                Assert.Equal(MiddleOf(host, line).Y, middle.Y, 1.0);
                Assert.True(middle.X < 0, "The marker is beside the text, not on it.");
            }

            // They scroll with the text.
            host.View.SelectedLine = 180;
            await host.SettleAsync();
            Assert.Equal("FarAway", Assert.Single(Glyphs()).ToolTip);

            host.View.Markers = null;
            await host.SettleAsync();
            Assert.Empty(Glyphs());
        });
    }

    private static IEnumerable<HighlightingColor> ColoursOf(IHighlightingDefinition definition)
    {
        var seen = new HashSet<HighlightingRuleSet>();
        var found = new List<HighlightingColor?>(definition.NamedHighlightingColors);
        void Visit(HighlightingRuleSet? rules)
        {
            if (rules is null || !seen.Add(rules))
            {
                return;
            }

            found.AddRange(rules.Rules.Select(static rule => rule.Color));
            foreach (var span in rules.Spans)
            {
                found.AddRange([span.StartColor, span.SpanColor, span.EndColor]);
                Visit(span.RuleSet);
            }
        }

        Visit(definition.MainRuleSet);

        return found.OfType<HighlightingColor>().Distinct(ReferenceEqualityComparer.Instance).Cast<HighlightingColor>();
    }

    private static string Describe(HighlightingColor colour) => $"{colour.Name}|{colour.Foreground}|{colour.Background}|{colour.FontWeight}|{colour.FontStyle}";

    [Fact]
    public void The_highlighting_is_dark_theme_coloured_no_token_colour_is_the_light_theme_default_and_the_shared_definition_is_unchanged()
    {
        StaRunner.RunAsync(async () =>
        {
            var shared = HighlightingManager.Instance.GetDefinition("C#");
            var before = ColoursOf(shared).Select(Describe).ToList();

            using var host = await ShowAsync("/// <summary>Doc.</summary>\n// TODO: later\nif (x) { return \"text\" + 12; }\nstring s;\n#region R");
            var own = Editor(host).SyntaxHighlighting;
            Assert.NotSame(shared, own);
            Assert.Equal(before, ColoursOf(shared).Select(Describe));

            // Every colour the definition can use, those of the comment markers and of the documentation tags too, is one of the theme and readable on its surface.
            var theme = CodeHighlighting.BrushKeys.Select(key => Theme(host, key)).ToHashSet();
            var colours = ColoursOf(own).Where(static colour => colour.Foreground is not null).ToList();
            Assert.True(colours.Count > 25, $"Only {colours.Count} colours were found.");
            Assert.All(colours, colour => Assert.Contains(colour.Foreground.GetColor(null)!.Value, theme));
            Assert.All(theme, colour => Assert.True(colour.R + colour.G + colour.B > 330, $"{colour} is too dark for the dark surface."));
            Assert.Empty(ColoursOf(shared).Intersect(ColoursOf(own), ReferenceEqualityComparer.Instance.AsColours()));

            // As drawn.
            var highlighter = new DocumentHighlighter(Editor(host).Document, own);
            Color? At(int line, string token)
            {
                var text = highlighter.Document.GetText(highlighter.Document.GetLineByNumber(line));
                var offset = highlighter.Document.GetLineByNumber(line).Offset + text.IndexOf(token, StringComparison.Ordinal);

                return highlighter.HighlightLine(line).Sections.LastOrDefault(section => section.Offset <= offset && offset < section.Offset + section.Length && section.Color.Foreground is not null)
                    ?.Color.Foreground.GetColor(null);
            }

            Assert.Equal(Theme(host, "Brush.Code.Comment"), At(1, "summary"));
            Assert.Equal(Theme(host, "Brush.Code.Comment"), At(2, "later"));
            Assert.Equal(Theme(host, "Brush.Code.Keyword"), At(3, "if"));
            Assert.Equal(Theme(host, "Brush.Code.String"), At(3, "text"));
            Assert.Equal(Theme(host, "Brush.Code.Number"), At(3, "12"));
            Assert.Equal(Theme(host, "Brush.Code.Type"), At(4, "string"));
            Assert.Equal(Theme(host, "Brush.Code.Preprocessor"), At(5, "region"));
        });
    }

    [Fact]
    public void A_20000_line_text_loads_and_scrolls_without_realising_all_lines()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(20000));
            var view = TextViewOf(host);
            Assert.Equal(20000, Editor(host).Document.LineCount);
            Assert.InRange(view.VisualLines.Count, 5, 199);

            host.View.SelectedLine = 15000;
            await host.SettleAsync();
            Assert.True(IsOnScreen(host, 15000));
            Assert.InRange(view.VisualLines.Count, 5, 199);

            // A line that is on the screen already does not move the text.
            var offset = view.VerticalOffset;
            host.View.SelectedLine = 15002;
            await host.SettleAsync();
            Assert.Equal(offset, view.VerticalOffset);
        });
    }

    [Fact]
    public void A_line_selected_before_the_view_is_shown_or_together_with_a_new_text_is_scrolled_to()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { SelectedLine = 900, Text = Lines(1000) }, null, 700, 500);
            await host.SettleAsync();
            Assert.True(IsOnScreen(host, 900));
            Assert.Equal(900, Area(host).Caret.Line);

            host.View.SelectedLine = 0;
            host.View.Text = "return;";
            host.View.SelectedLine = 4000;
            host.View.Text = Lines(5000);
            await host.SettleAsync();
            Assert.True(IsOnScreen(host, 4000));

            // Collapsed (the tab shows the IL only) while the line changes.
            host.View.Visibility = Visibility.Collapsed;
            await host.SettleAsync();
            host.View.SelectedLine = 50;
            await host.SettleAsync();
            host.View.Visibility = Visibility.Visible;
            await host.SettleAsync();
            Assert.True(IsOnScreen(host, 50));
        });
    }

    [Fact]
    public void Is_not_on_the_Aero2_scrollbar_default()
    {
        StaRunner.RunAsync(async () =>
        {
            var plain = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Visible, Content = new Border { Width = 5000, Height = 5000 } };
            var code = new CodeView { Text = new string('x', 5000) + "\n" + Lines(500) };
            using var host = await ViewHost<UniformGrid>.ShowAsync(new UniformGrid { Children = { plain, code } }, null);
            await host.SettleAsync();
            Assert.NotNull(code.Template);

            foreach (var orientation in new[] { Orientation.Vertical, Orientation.Horizontal })
            {
                ScrollBar Of(DependencyObject root) => WindowHelpers.Descendants<ScrollBar>(root).Single(bar => bar.Orientation == orientation && bar.TemplatedParent is ScrollViewer);
                var expected = Of(plain);
                var actual = Of(code);
                Assert.Equal(DependencyProperty.UnsetValue, actual.ReadLocalValue(FrameworkElement.StyleProperty));
                Assert.True(actual.IsVisible);
                Assert.NotNull(expected.Style);
                Assert.Same(expected.Style, actual.Style);
                Assert.Same(expected.Template, actual.Template);
            }

            // The editor itself: the surface of the theme, not the white of the system.
            var editor = WindowHelpers.Descendants<TextEditor>(code).Single();
            Assert.Same(code.FindResource("Brush.Surface"), editor.Background);
            Assert.Same(code.FindResource("Brush.Text"), editor.Foreground);
        });
    }

    [Fact]
    public void A_double_click_in_a_margin_asks_for_no_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            host.View.Markers = [new HookMarkerItem(3, "OnPlayerHurt", false)];
            await host.SettleAsync();
            var told = Record(host.View);
            var gutter = Part<HookGutterMargin>(host);
            var dot = WindowHelpers.Descendants<Border>(gutter).Single();
            var numbers = Part<LineNumberMargin>(host);

            foreach (var (target, line) in new (FrameworkElement, int)[] { (dot, 3), (gutter, 5), (numbers, 7) })
            {
                told.Clear();
                CodeViewMouse.ClickMargin(host.View, target, line);
                CodeViewMouse.ClickMargin(host.View, target, line, clicks: 2);

                // The click still selects the line, as it did; only the hook is not asked for.
                Assert.Equal(line, host.View.SelectedLine);
                Assert.Equal([string.Create(CultureInfo.InvariantCulture, $"activated {line}")], told);
            }
        });
    }

    [Fact]
    public void The_lines_that_only_one_of_two_compared_texts_has_are_numbered_and_said()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(string.Empty);

            host.View.Lines =
            [
                new CodeLine(CodeLineKind.Game, "var a = 1;", 1, 1, null, null, false),
                new CodeLine(CodeLineKind.Removed, "var b = 2;", null, null, null, null, false),
                new CodeLine(CodeLineKind.Added, "var b = 3;", 2, null, null, null, false),
            ];
            await host.SettleAsync();

            Assert.Equal(["1", "\u2212", "+"], new[] { 1, 2, 3 }.Select(host.View.NumberOf));
            var words = WindowHelpers.Descendants<TextBlock>(host.View).Select(static block => block.Text).ToList();
            Assert.Contains("Removed from the new build: var b = 2;", words);
            Assert.Contains("Added in the new build: var b = 3;", words);
        });
    }

    [Fact]
    public void LineHookRequested_fires_on_double_click_and_ctrl_enter()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(Lines(10));
            var told = Record(host.View);
            var area = Area(host);
            area.Focus();

            // No line is selected: there is nothing to hook. Enter alone is not the shortcut.
            KeyInput.Press(area, Key.Enter, control: true);
            Assert.Empty(told);

            Click(host, 3);
            Click(host, 3, clicks: 2);
            Assert.Equal(["activated 3", "hook 3"], told);

            told.Clear();
            Click(host, 5);
            KeyInput.Press(area, Key.Enter);
            Assert.Equal(["activated 5"], told);
            Assert.True(KeyInput.Press(area, Key.Enter, control: true));
            Assert.Equal(["activated 5", "hook 5"], told);
        });
    }
}

/// <summary>
/// Compares highlighting colours by identity: two definitions may have equal colours, but not the same objects.
/// </summary>
internal static class ColourIdentity
{
    public static IEqualityComparer<HighlightingColor> AsColours(this ReferenceEqualityComparer comparer) => EqualityComparer<HighlightingColor>.Create(comparer.Equals, comparer.GetHashCode);
}
