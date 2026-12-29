using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The statements an IL hook changes in the code view: the old ones struck through, the new ones in the block of the hook.
/// </summary>
public class HookChangeViewTests
{
    private static readonly HookId _own = new("own");

    // Code line 3 is changed by the hook; the line it reads as then follows in the block with the same number.
    private static readonly ImmutableArray<CodeLine> _lines =
    [
        Game(1, "public void Toggle(BaseEntity.RPCMessage msg)"),
        Game(2, "{"),
        Game(3, "\tSetFlagLocal(Flags.Reserved3, msg.read.Bit());") with { IsStruck = true },
        new(CodeLineKind.HookHeader, "OnToggle [patch]", null, null, _own, "this hook · changes line 3", false) { IsOwn = true },
        new(CodeLineKind.OwnHook, "\tSetFlagLocal(Flags.Reserved3, flag);", null, 3, _own, null, false) { IsOwn = true },
        Game(4, "\tSendNetworkUpdate();"),
        Game(5, "}"),
    ];

    private static CodeLine Game(int number, string text) => new(CodeLineKind.Game, text, number, number, null, null, false);

    private static string Source => string.Join('\n', _lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));

    private static async Task<ViewHost<CodeView>> ShowAsync(bool wrap = false, double width = 700)
    {
        var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = Source, Lines = _lines, WordWrap = wrap }, null, width, 300);
        await host.SettleAsync();

        return host;
    }

    // Whether every letter of a line of the view is struck through, and whether any is.
    private static (bool All, bool Any) Struck(CodeView view, int shownLine)
    {
        var text = CodeViewMouse.TextViewOf(view);
        text.EnsureVisualLines();
        var visual = text.GetVisualLine(shownLine);
        var line = visual.FirstDocumentLine;
        var content = text.Document.GetText(line);
        var indentation = content.Length - content.TrimStart().Length;
        var letters = visual.Elements.Where(element => element.RelativeTextOffset + element.DocumentLength > indentation).ToList();
        bool Has(VisualLineElement element) => element.TextRunProperties.TextDecorations?.Any(static each => each.Location == TextDecorationLocation.Strikethrough) == true;

        return (letters.Count > 0 && letters.All(Has), visual.Elements.Any(Has));
    }

    private static List<string> Names(AutomationPeer peer)
    {
        var names = new List<string> { peer.GetName() };
        foreach (var child in peer.GetChildren() ?? [])
        {
            names.AddRange(Names(child));
        }

        return names;
    }

    [Fact]
    public void The_pane_says_why_before_and_after_are_not_shown()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);

            // The IL hook of the project goes into the middle of a statement, and there is no preview of it.
            var id = rig.ViewModel.HookList.Items.Single(static row => row.Name == "OnPlayerInit").Id;
            using var pane = MethodCodeViewModel.ForHook(id, rig.Session, FakeGameCode.For(assemblies), assemblies, new NoPreviews());
            using var host = await ViewHost<MethodCodePaneView>.ShowAsync(new MethodCodePaneView(), pane, 900, 600);
            pane.LoadCommand.Execute(null);
            await StaRunner.WaitUntilAsync(() => pane.ChangeNote is not null);
            await host.SettleAsync();

            var note = host.Find<TextBlock>("Why before and after are not shown");
            Assert.True(note.IsVisible);
            Assert.Equal("Before and after are not shown: the method with this hook cannot be decompiled.", note.Text);
        });
    }

    [Fact]
    public void The_changed_line_is_struck_through_on_red_and_the_new_one_is_not()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;

            Assert.Equal((true, true), Struck(view, 3));
            Assert.All(new[] { 1, 5, 6 }, line => Assert.Equal((false, false), Struck(view, line)));

            var text = CodeViewMouse.TextViewOf(view);
            var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(view);
            Color Behind(int line)
            {
                var at = text.TranslatePoint(new Point(text.ActualWidth * 0.8, CodeViewMouse.MiddleOfShown(view, line).Y), view);
                var pixel = new byte[4];
                bitmap.CopyPixels(new Int32Rect((int)at.X, (int)at.Y, 1, 1), pixel, 4, 0);

                return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
            }

            var plain = Behind(6);
            Assert.True(Behind(3).R > plain.R + 8 && Behind(3).R > Behind(3).G, "The struck line is not on red.");
            Assert.True(Behind(5).G > plain.G + 8 && Behind(5).G > Behind(5).R, "The added line is not on green.");

            // Both have the number of the line.
            Assert.Equal(["1", "2", "3", null, "3", "4", "5"], Enumerable.Range(1, _lines.Length).Select(view.NumberOf));
        });
    }

    [Fact]
    public void A_screen_reader_is_told_which_line_is_struck()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();

            var told = Assert.Single(Names(UIElementAutomationPeer.CreatePeerForElement(Window.GetWindow(host.View))), static name => name.StartsWith("Struck through", StringComparison.Ordinal));
            Assert.Equal("Struck through, the hook changes this line: SetFlagLocal(Flags.Reserved3, msg.read.Bit());", told);
        });
    }

    [Fact]
    public void The_struck_line_is_the_one_that_is_picked_and_a_copy_has_both()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var asked = new List<int>();
            view.LineHookRequested += (_, e) => asked.Add(e.Line);

            CodeViewMouse.ClickShown(view, 3);
            Assert.Equal(3, view.SelectedLine);
            CodeViewMouse.ClickShown(view, 6);
            CodeViewMouse.ClickShown(view, 5);
            CodeViewMouse.ClickShown(view, 5, clicks: 2);
            Assert.Equal(4, view.SelectedLine);
            Assert.Empty(asked);
            Assert.Equal(3, view.ShownOf(3));

            var area = WindowHelpers.Descendants<TextArea>(view).Single();
            var document = area.Document;
            area.Selection = Selection.Create(area, document.GetLineByNumber(3).Offset, document.GetLineByNumber(5).EndOffset);
            var data = new DataObject();
            data.SetText(area.Selection.GetText());
            area.RaiseEvent(new DataObjectCopyingEventArgs(data, isDragDrop: false));
            Assert.Equal(
                string.Join(Environment.NewLine, "\tSetFlagLocal(Flags.Reserved3, msg.read.Bit());", "\tSetFlagLocal(Flags.Reserved3, flag);"),
                data.GetText());
        });
    }

    [Fact]
    public void Bringing_a_struck_line_into_view_brings_what_it_reads_as_with_it()
    {
        StaRunner.RunAsync(async () =>
        {
            // Seven struck lines and seven new ones behind them, far down: more than half the view.
            var lines = Enumerable.Range(1, 29).Select(static i => Game(i, "A();"))
                .Concat(Enumerable.Range(30, 7).Select(static i => Game(i, "B();") with { IsStruck = true }))
                .Append(new CodeLine(CodeLineKind.HookHeader, "OnToggle [patch]", null, null, _own, "this hook · changes lines 30–36", false) { IsOwn = true })
                .Concat(Enumerable.Range(30, 7).Select(static i => new CodeLine(CodeLineKind.OwnHook, "C();", null, i, _own, null, false) { IsOwn = true }))
                .Concat(Enumerable.Range(37, 30).Select(static i => Game(i, "D();")))
                .ToImmutableArray();
            var source = string.Join('\n', lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = source, Lines = lines }, null, 700, 300);
            await host.SettleAsync();

            host.View.ScrollToLine(30);
            await host.SettleAsync();

            var text = CodeViewMouse.TextViewOf(host.View);
            text.EnsureVisualLines();
            var first = text.GetVisualLine(30);
            var last = text.GetVisualLine(44);
            Assert.True(first is not null && first.VisualTop >= text.VerticalOffset - 0.5, "The struck line is not on the screen.");
            Assert.True(last is not null && last.VisualTop + last.Height <= text.VerticalOffset + text.ActualHeight + 0.5, "The new lines are not on the screen.");
        });
    }

    [Fact]
    public void A_change_that_comes_under_the_line_on_the_screen_is_brought_up_and_the_scroll_stays_otherwise()
    {
        StaRunner.RunAsync(async () =>
        {
            var plain = Enumerable.Range(1, 80).Select(static i => Game(i, "A();")).ToImmutableArray();
            var changed = plain.Take(15)
                .Append(plain[15] with { IsStruck = true })
                .Append(new CodeLine(CodeLineKind.HookHeader, "OnToggle [patch]", null, null, _own, "this hook · changes line 16", false) { IsOwn = true })
                .Concat(Enumerable.Range(0, 3).Select(static _ => new CodeLine(CodeLineKind.OwnHook, "C();", null, 16, _own, null, false) { IsOwn = true }))
                .Concat(plain.Skip(16))
                .ToImmutableArray();
            var source = string.Join('\n', plain.Select(static line => line.Text));
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = source, Lines = plain }, null, 700, 300);
            await host.SettleAsync();
            var view = host.View;
            var text = CodeViewMouse.TextViewOf(view);
            Assert.True(CodeViewMouse.IsOnScreen(view, 16));

            view.Lines = changed;
            await host.SettleAsync();

            text.EnsureVisualLines();
            var last = text.GetVisualLine(20);
            Assert.True(last is not null && last.VisualTop + last.Height <= text.VerticalOffset + text.ActualHeight + 0.5, "The new lines are not on the screen.");
            Assert.True(CodeViewMouse.IsOnScreen(view, 16));

            // Where the line that changes is not on the screen, the view stays.
            view.Lines = plain;
            await host.SettleAsync();
            view.ScrollToLine(60);
            await host.SettleAsync();
            var offset = text.VerticalOffset;
            var top = text.GetDocumentLineByVisualTop(offset).LineNumber;

            view.Lines = changed;
            await host.SettleAsync();

            // The same line of the code is at the top, four lines of the view further down.
            Assert.Equal(top + 4, text.GetDocumentLineByVisualTop(text.VerticalOffset).LineNumber);
        });
    }

    [Fact]
    public void A_wrapped_line_at_the_end_of_a_change_is_brought_up_whole()
    {
        StaRunner.RunAsync(async () =>
        {
            var plain = Enumerable.Range(1, 60).Select(static i => Game(i, "A();")).ToImmutableArray();
            var call = "C(" + string.Join(", ", Enumerable.Range(1, 12).Select(static i => "argument" + i)) + ");";
            var changed = plain.Take(15)
                .Append(plain[15] with { IsStruck = true })
                .Append(new CodeLine(CodeLineKind.OwnHook, call, null, 16, _own, null, false) { IsOwn = true })
                .Concat(plain.Skip(16))
                .ToImmutableArray();
            var source = string.Join('\n', plain.Select(static line => line.Text));
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = source, Lines = plain, WordWrap = true }, null, 300, 300);
            await host.SettleAsync();

            host.View.Lines = changed;
            await host.SettleAsync();

            var text = CodeViewMouse.TextViewOf(host.View);
            text.EnsureVisualLines();
            var last = text.GetVisualLine(17);
            Assert.True(last is not null && last.TextLines.Count > 1);
            Assert.True(last.VisualTop + last.Height <= text.VerticalOffset + text.ActualHeight + 0.5, "The end of the new line is not on the screen.");
        });
    }

    // A block of struck lines with a remark of the decompiler among them, which is not struck, and the block as it reads with the hook.
    private static ImmutableArray<CodeLine> Block(int before, int struck, int added)
    {
        var lines = Enumerable.Range(1, before).Select(static i => Game(i, "A();")).ToList();
        for (var i = 0; i < struck; i++)
        {
            var line = Game(before + 1 + i, i == 1 ? "//IL_0001: Unknown result type" : "B" + i + "();");
            lines.Add(i == 1 ? line : line with { IsStruck = true });
        }

        lines.Add(new CodeLine(CodeLineKind.HookHeader, "OnToggle [patch]", null, null, _own, "this hook · changes lines", false) { IsOwn = true });
        lines.AddRange(Enumerable.Range(0, added).Select(i => new CodeLine(CodeLineKind.OwnHook, "C" + i + "();", null, null, _own, null, false) { IsOwn = true }));
        lines.AddRange(Enumerable.Range(before + struck + 1, 30).Select(static i => Game(i, "D();")));

        return [.. lines];
    }

    private static string CodeOf(ImmutableArray<CodeLine> lines) => string.Join('\n', lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));

    [Fact]
    public void In_a_struck_block_every_line_is_picked_by_itself_and_the_keys_markers_button_and_words_stay_right()
    {
        StaRunner.RunAsync(async () =>
        {
            // Code lines 3 to 6 change, 4 being a remark; behind them the header and three new lines, then code line 7.
            var lines = Block(2, 4, 3);
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = CodeOf(lines), Lines = lines }, null, 700, 500);
            var view = host.View;
            var button = new FrameworkElementFactory(typeof(Button));
            button.SetValue(AutomationProperties.NameProperty, "Act");
            button.SetValue(ContentControl.ContentProperty, "Move hook here");
            view.LineActionTemplate = new DataTemplate { VisualTree = button };
            view.LineAction = "data";
            view.Markers = [new HookMarkerItem(5, "OnOther", false)];
            await host.SettleAsync();
            var text = CodeViewMouse.TextViewOf(view);

            foreach (var code in new[] { 3, 5, 6 })
            {
                CodeViewMouse.ClickShown(view, code);
                await host.SettleAsync();
                Assert.Equal(code, view.SelectedLine);
                var act = Assert.Single(WindowHelpers.Descendants<Button>(view), static each => AutomationProperties.GetName(each) == "Act" && each.IsVisible);
                Assert.Equal(CodeViewMouse.MiddleOfShown(view, code).Y, act.TranslatePoint(new Point(0, act.ActualHeight / 2), text).Y, 2.0);
            }

            var area = WindowHelpers.Descendants<TextArea>(view).Single();
            area.Focus();
            KeyInput.Press(area, Key.Down);
            Assert.Equal(7, view.SelectedLine);
            Assert.Equal(11, area.Caret.Line);
            KeyInput.Press(area, Key.Up);
            Assert.Equal(6, view.SelectedLine);

            var dot = Assert.Single(WindowHelpers.Descendants<Border>(WindowHelpers.Descendants<HookGutterMargin>(view).Single()));
            Assert.Equal(CodeViewMouse.MiddleOfShown(view, 5).Y, dot.TranslatePoint(new Point(0, dot.ActualHeight / 2), text).Y, 1.0);
            Assert.Equal((false, false), Struck(view, 4));
            Assert.Equal(
                ["B0();", "B2();", "B3();"],
                Names(UIElementAutomationPeer.CreatePeerForElement(Window.GetWindow(view)))
                    .Where(static name => name.StartsWith("Struck through", StringComparison.Ordinal)).Select(static name => name[^5..]).Order());

            var document = area.Document;
            area.Selection = Selection.Create(area, document.GetLineByNumber(5).Offset, document.GetLineByNumber(8).EndOffset);
            var data = new DataObject();
            data.SetText(area.Selection.GetText());
            area.RaiseEvent(new DataObjectCopyingEventArgs(data, isDragDrop: false));
            Assert.Equal(string.Join(Environment.NewLine, "B2();", "B3();", "C0();"), data.GetText());
        });
    }

    [Fact]
    public void A_block_with_an_unstruck_remark_in_it_is_brought_up_to_its_last_new_line()
    {
        StaRunner.RunAsync(async () =>
        {
            var changed = Block(12, 4, 6);
            var plain = changed.Where(static line => line.SourceLine is not null).Select(static line => line with { IsStruck = false }).ToImmutableArray();
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = CodeOf(changed), Lines = plain }, null, 700, 300);
            await host.SettleAsync();

            host.View.Lines = changed;
            await host.SettleAsync();

            // Line 23 of the view is the last new one: 12 lines, 4 struck, the header, 6 new.
            var text = CodeViewMouse.TextViewOf(host.View);
            text.EnsureVisualLines();
            var last = text.GetVisualLine(23);
            Assert.True(last is not null && last.VisualTop + last.Height <= text.VerticalOffset + text.ActualHeight + 0.5, "The new lines are not on the screen.");
        });
    }

    private sealed class NoPreviews : IMethodPreviewService
    {
        private static ValueTask<PreviewedMethod> None => ValueTask.FromResult(new PreviewedMethod(null, null, "No preview."));

        public ValueTask<PreviewedMethod> PreviewAsync(ProjectSession session, string gameFolder, MethodKey method, HookId? before, CancellationToken ct) => None;

        public ValueTask<PreviewedMethod> PreviewThroughAsync(ProjectSession session, string gameFolder, MethodKey method, HookId hook, CancellationToken ct) => None;

        public ValueTask<PreviewedMethod> WeaveAsync(ProjectSession session, string gameFolder, MethodKey method, HookId before, CancellationToken ct) => None;
    }

    [Fact]
    public void With_wrap_on_every_row_of_a_struck_line_is_struck_and_the_strike_goes_with_the_change()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync(wrap: true, width: 260);
            var view = host.View;
            var text = CodeViewMouse.TextViewOf(view);
            text.EnsureVisualLines();
            Assert.True(text.GetVisualLine(3).TextLines.Count > 1);
            Assert.Equal((true, true), Struck(view, 3));

            view.Lines = [.. _lines.Where(static line => line.Kind == CodeLineKind.Game).Select(static line => line with { IsStruck = false })];
            await host.SettleAsync();

            Assert.Equal((false, false), Struck(view, 3));
            Assert.DoesNotContain(Names(UIElementAutomationPeer.CreatePeerForElement(Window.GetWindow(view))), static name => name.StartsWith("Struck through", StringComparison.Ordinal));
        });
    }
}
