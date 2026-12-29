using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;
using Path = System.Windows.Shapes.Path;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The hooks drawn into the code view and the IL view: tints, headers, removed rows and the place of the shown hook.
/// </summary>
public class HookDrawingTests
{
    private static readonly HookId _earlier = new("earlier");
    private static readonly HookId _own = new("own");
    private static readonly HookId _flagged = new("flagged");

    // Code lines 1 to 5, with a hook before line 3 that is in the code (lines 3 and 4), a flagged one and the shown one drawn before line 5.
    private static readonly ImmutableArray<CodeLine> _lines =
    [
        Game(1, "public void Heal(int amount)"),
        Game(2, "{"),
        new(CodeLineKind.HookHeader, "OnEarlier", null, null, _earlier, "hook 1 · 2 lines", false),
        new(CodeLineKind.EarlierHook, "\tif (Interface.CallHook(\"OnEarlier\") != null)", 3, 3, _earlier, null, false),
        new(CodeLineKind.EarlierHook, "\t\treturn;", 4, 4, _earlier, null, false),
        new(CodeLineKind.HookHeader, "OnFlagged", null, null, _flagged, "hook 2, flagged: proposed position · 1 line", true),
        new(CodeLineKind.EarlierHook, "\tInterface.CallHook(\"OnFlagged\");", null, null, _flagged, null, true),
        new(CodeLineKind.HookHeader, "OnOwn", null, null, _own, "this hook · 1 line", false) { IsOwn = true },
        new(CodeLineKind.OwnHook, "\tInterface.CallHook(\"OnOwn\");", null, null, _own, null, false) { IsOwn = true },
        Game(5, "\tHealth += amount;"),
        Game(6, "}"),
    ];

    private static CodeLine Game(int number, string text) => new(CodeLineKind.Game, text, number, number, null, null, false);

    private static string Source => string.Join('\n', _lines.Where(static line => line.SourceLine is not null).Select(static line => line.Text));

    private static async Task<ViewHost<CodeView>> ShowAsync()
    {
        var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = Source, Lines = _lines }, null, 700, 500);
        await host.SettleAsync();

        return host;
    }

    private static T Part<T>(FrameworkElement view)
        where T : DependencyObject =>
        WindowHelpers.Descendants<T>(view).Single();

    private static Color Theme(FrameworkElement view, string key) => ((SolidColorBrush)view.FindResource(key)).Color;

    /// <summary>
    /// The colour a translucent tint gives over a background.
    /// </summary>
    private static Color Over(Color tint, Color back)
    {
        byte Mix(byte over, byte under) => (byte)Math.Round(((over * tint.A) + (under * (255 - tint.A))) / 255.0);

        return Color.FromRgb(Mix(tint.R, back.R), Mix(tint.G, back.G), Mix(tint.B, back.B));
    }

    private static Color PixelOf(FrameworkElement element, Point at)
    {
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect((int)at.X, (int)at.Y, 1, 1), pixel, 4, 0);

        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    /// <summary>
    /// The colour behind a line of the view, at a place right of the code and left of what a header has there.
    /// </summary>
    private static Color BackgroundOf(CodeView view, int shownLine)
    {
        var text = CodeViewMouse.TextViewOf(view);
        var y = CodeViewMouse.MiddleOfShown(view, shownLine).Y;

        return PixelOf(view, text.TranslatePoint(new Point(text.ActualWidth * 0.6, y), view));
    }

    private static void AssertColour(Color expected, Color actual)
    {
        Assert.InRange(actual.R, expected.R - 2, expected.R + 2);
        Assert.InRange(actual.G, expected.G - 2, expected.G + 2);
        Assert.InRange(actual.B, expected.B - 2, expected.B + 2);
    }

    [Fact]
    public void Earlier_hooks_are_tinted_blue_the_own_hook_green_and_a_flagged_one_amber()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var plain = BackgroundOf(view, 10);

            AssertColour(plain, BackgroundOf(view, 2));
            AssertColour(Over(Theme(view, "Brush.EarlierHook"), plain), BackgroundOf(view, 5));
            AssertColour(Over(Theme(view, "Brush.WarningSoft"), plain), BackgroundOf(view, 7));
            AssertColour(Over(Theme(view, "Brush.SuccessSoft"), plain), BackgroundOf(view, 9));
            AssertColour(Over(Theme(view, "Brush.HookStrip.Earlier"), plain), BackgroundOf(view, 3));
            AssertColour(Over(Theme(view, "Brush.HookStrip.Flagged"), plain), BackgroundOf(view, 6));
            AssertColour(Over(Theme(view, "Brush.HookStrip.Own"), plain), BackgroundOf(view, 8));

            // The lines keep their height; the numbers are those of the code, a drawn line has a plus and a header nothing.
            var text = CodeViewMouse.TextViewOf(view);
            Assert.All(text.VisualLines, line => Assert.Equal(text.DefaultLineHeight, line.Height, 0.5));
            Assert.Equal(["1", "2", null, "3", "4", null, "+", null, "+", "5", "6"], Enumerable.Range(1, _lines.Length).Select(view.NumberOf));
        });
    }

    [Fact]
    public void Open_in_a_header_opens_the_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            var own = rig.ViewModel.HookList.Items.Single(row => row.Name == "OnPlayerHurt").Id;
            var earlier = rig.ViewModel.HookList.Items.Single(row => row.Name == "OnPlayerInit").Id;

            // A flagged hook in front of the shown one, on the same method, with a place that is certain: it is drawn with "Open".
            Assert.True(rig.ViewModel.ApplyEdit("Arrange", project => project with
            {
                Layers =
                [
                    .. project.Layers.Select(layer => layer with
                    {
                        Manifests =
                        [
                            .. layer.Manifests.Select(manifest => manifest with { Hooks = [.. Arranged(manifest.Hooks, own, earlier)] }),
                        ],
                    }),
                ],
            }));
            using var pane = MethodCodeViewModel.ForHook(own, rig.Session, FakeGameCode.For(assemblies), assemblies);
            var opened = new List<HookId>();
            pane.GoToHookRequested += (_, id) => opened.Add(id);
            using var host = await ViewHost<MethodCodePaneView>.ShowAsync(new MethodCodePaneView(), pane);
            pane.LoadCommand.Execute(null);
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready });
            await host.SettleAsync();
            var code = Part<CodeView>(host.View);

            var open = Assert.Single(WindowHelpers.Descendants<Button>(code), static button => AutomationProperties.GetName(button).StartsWith("Open ", StringComparison.Ordinal));
            Assert.Equal("Open OnPlayerInit", AutomationProperties.GetName(open));

            ((IInvokeProvider)new ButtonAutomationPeer(open).GetPattern(PatternInterface.Invoke)).Invoke();
            await host.SettleAsync();

            Assert.Equal([earlier], opened);

            // The same in the header of the IL.
            HookDefinition[] hooks = [.. MethodHooks.Listed(rig.Session, pane.Key!.Value)];
            var preview = new MethodPreview(
                [.. pane.Il.Instructions.Select((instruction, i) => new PreviewRow(instruction, i < 2 ? null : i - 2, i < 2 ? earlier : null))],
                pane.Il.Instructions.Length - 2,
                [new PreviewedHook(earlier, HookOutcome.Applied, null)],
                null,
                true,
                null);
            pane.Il.Arrange(IlLayout.Of(preview, null, null, hooks, pane.Il.Rows));
            var list = Part<ListBox>(Part<MethodListingView>(host.View));
            list.ScrollIntoView(list.Items[0]);
            await host.SettleAsync();
            var header = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var openRow = Assert.Single(WindowHelpers.Descendants<Button>(header), static button => button.IsVisible);
            Assert.Equal("Open OnPlayerInit", AutomationProperties.GetName(openRow));

            ((IInvokeProvider)new ButtonAutomationPeer(openRow).GetPattern(PatternInterface.Invoke)).Invoke();
            await host.SettleAsync();

            Assert.Equal([earlier, earlier], opened);
        });

        static IEnumerable<HookDefinition> Arranged(IEnumerable<HookDefinition> hooks, HookId own, HookId earlier)
        {
            var all = hooks.ToList();
            var shown = all.OfType<SimpleHook>().FirstOrDefault(hook => hook.Id == own);
            foreach (var hook in all)
            {
                if (shown is not null && hook.Id == earlier && hook is ModifyHook other)
                {
                    yield return other with
                    {
                        TypeName = shown.TypeName,
                        Signature = shown.Signature,
                        Order = shown.Order - 1,
                        Flagged = true,
                        InjectionIndex = 0,
                        IndexBase = IndexBase.Original,
                    };
                }
                else
                {
                    yield return hook;
                }
            }
        }
    }

    [Fact]
    public void With_hook_lines_a_double_click_and_Ctrl_Enter_ask_for_the_line_of_the_code()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var asked = new List<int>();
            view.LineHookRequested += (_, e) => asked.Add(e.Line);

            // Line 5 of the code is line 10 of the view.
            CodeViewMouse.ClickShown(view, 10);
            CodeViewMouse.ClickShown(view, 10, clicks: 2);
            Assert.Equal([5], asked);

            // A drawn line asks for nothing.
            CodeViewMouse.ClickShown(view, 9);
            CodeViewMouse.ClickShown(view, 9, clicks: 2);
            Assert.Equal([5], asked);

            var area = Part<TextArea>(view);
            area.Focus();
            view.SelectedLine = 3;
            await host.SettleAsync();
            Assert.True(KeyInput.Press(area, Key.Enter, control: true));
            Assert.Equal([5, 3], asked);
        });
    }

    [Fact]
    public void With_hook_lines_a_marker_and_the_line_button_stand_on_their_line_of_the_code()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var button = new FrameworkElementFactory(typeof(Button));
            button.SetValue(ContentControl.ContentProperty, "Move hook here");
            button.SetValue(AutomationProperties.NameProperty, "Act");
            button.SetResourceReference(FrameworkElement.StyleProperty, "Style.Button.Line");
            view.LineActionTemplate = new DataTemplate { VisualTree = button };
            view.LineAction = "data";

            view.Markers = [new HookMarkerItem(5, "OnPlayerHurt", false)];
            view.SelectedLine = 5;
            await host.SettleAsync();

            // Line 5 of the code is line 10 of the view.
            var text = CodeViewMouse.TextViewOf(view);
            var line = CodeViewMouse.MiddleOfShown(view, 10).Y;
            var dot = Assert.Single(WindowHelpers.Descendants<Border>(Part<HookGutterMargin>(view)));
            Assert.Equal(line, dot.TranslatePoint(new Point(dot.ActualWidth / 2, dot.ActualHeight / 2), text).Y, 1.0);
            var act = Assert.Single(WindowHelpers.Descendants<Button>(view), static candidate => AutomationProperties.GetName(candidate) == "Act" && candidate.IsVisible);
            Assert.Equal(line, act.TranslatePoint(new Point(act.ActualWidth / 2, act.ActualHeight / 2), text).Y, 2.0);
        });
    }

    [Fact]
    public void With_wrap_on_hook_lines_keep_their_tint_and_the_numbers_their_lines()
    {
        StaRunner.RunAsync(async () =>
        {
            var call = "\tInterface.CallHook(\"OnOwn\", " + string.Join(", ", Enumerable.Range(1, 40).Select(static i => "argument" + i)) + ");";
            var lines = _lines.SetItem(8, _lines[8] with { Text = call });
            using var host = await ViewHost<CodeView>.ShowAsync(new CodeView { Text = Source, Lines = lines, WordWrap = true }, null, 700, 500);
            await host.SettleAsync();
            var view = host.View;
            var text = CodeViewMouse.TextViewOf(view);
            text.EnsureVisualLines();

            var wrapped = text.GetVisualLine(9);
            Assert.True(wrapped.TextLines.Count > 1);
            var plain = BackgroundOf(view, 10);
            var lastRow = wrapped.VisualTop - text.VerticalOffset + wrapped.Height - (text.DefaultLineHeight / 2);
            AssertColour(Over(Theme(view, "Brush.SuccessSoft"), plain), PixelOf(view, text.TranslatePoint(new Point(text.ActualWidth - 4, lastRow), view)));

            Assert.Equal("+", view.NumberOf(9));
            Assert.Equal("5", view.NumberOf(10));
            CodeViewMouse.ClickShown(view, 10);
            Assert.Equal(5, view.SelectedLine);
        });
    }

    [Fact]
    public void Removed_IL_rows_are_red_and_struck_through()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(20);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var viewer = new MethodListingViewModel(rig.ViewModel.HookList.Items[0].Id, rig.Session, assemblies);
            using var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer);
            viewer.LoadCommand.Execute(null);
            await StaRunner.WaitUntilAsync(() => viewer.State == MethodListingState.Ready);
            var list = Part<ListBox>(host.View);
            var signature = new MethodSignature(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);
            var own = new ModifyHook(_own, "OnOwn", "OnOwn", null, null, "a", "t", signature, "hash", false, null, null, 0, null) { InjectionIndex = 2, RemoveCount = 2 };
            var preview = new MethodPreview(
                [.. viewer.Instructions.Select((instruction, i) => new PreviewRow(instruction, i, null))],
                viewer.Instructions.Length,
                [],
                new PreviewedOwnHook(HookOutcome.Applied, null, [new ListedInstruction(2, 0, "ldarg.0", string.Empty, false, null)]),
                false,
                null);

            viewer.Arrange(IlLayout.Of(preview, own, 2, [own], viewer.Rows));
            await host.SettleAsync();

            ListBoxItem Item(int position) => (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(position);
            TextBlock Cell(int position, string text) => WindowHelpers.Descendants<TextBlock>(Item(position)).First(block => block.Text == text);
            Color Tint(int position) => WindowHelpers.Descendants<Border>(Item(position)).Where(static border => border.Name == "HookTint")
                .Select(static border => (border.Background as SolidColorBrush)?.Color ?? Colors.Transparent).Single();

            // Rows 0 and 1, the header, the inserted instruction, then the removed rows 2 and 3 with their numbers.
            Assert.Equal(["0", "1", string.Empty, "+", "2", "3", "4"], list.Items.Cast<ListedInstructionRow>().Take(7).Select(static row => row.NumberText));
            Assert.Equal(Theme(host.View, "Brush.HookStrip.Own"), Tint(2));
            Assert.Equal(Theme(host.View, "Brush.SuccessSoft"), Tint(3));
            Assert.Equal(Theme(host.View, "Brush.DangerSoft"), Tint(4));
            Assert.Equal(Theme(host.View, "Brush.DangerSoft"), Tint(5));
            Assert.Equal(Colors.Transparent, Tint(6));
            Assert.Equal(TextDecorations.Strikethrough, Cell(4, "2").TextDecorations);
            Assert.Equal(TextDecorations.Strikethrough, Cell(4, ((ListedInstructionRow)list.Items[4]!).OpCode).TextDecorations);
            Assert.Empty(Cell(6, "4").TextDecorations);

            // The header of the shown hook has no "Open".
            Assert.Equal("OnOwn", Cell(2, "OnOwn").Text);
            Assert.DoesNotContain(WindowHelpers.Descendants<Button>(Item(2)), static button => button.IsVisible);

            // Copying leaves the header out.
            string? copied = null;
            host.View.SetClipboardText = text => copied = text;
            list.SelectAll();
            ApplicationCommands.Copy.Execute(null, list);
            var copy = copied!.Split(Environment.NewLine);
            Assert.Equal(list.Items.Count - 1, copy.Length);
            Assert.StartsWith("+\t\tldarg_0", copy[2], StringComparison.Ordinal);
            Assert.StartsWith("2\tIL_", copy[3], StringComparison.Ordinal);
        });
    }

    [Fact]
    public void The_current_line_has_the_accent_bar_and_the_bolt()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var gutter = Part<HookGutterMargin>(view);
            Assert.Empty(WindowHelpers.Descendants<Path>(gutter));

            view.InjectionLine = 5;
            await host.SettleAsync();

            // Line 5 of the code is line 10 of the view.
            var text = CodeViewMouse.TextViewOf(view);
            var bolt = Assert.Single(WindowHelpers.Descendants<Path>(gutter));
            Assert.Equal("Hook position", AutomationProperties.GetName(bolt));
            var middle = bolt.TranslatePoint(new Point(bolt.ActualWidth / 2, bolt.ActualHeight / 2), text);
            Assert.Equal(CodeViewMouse.MiddleOfShown(view, 10).Y, middle.Y, 1.0);
            Assert.Equal(Theme(view, "Brush.Accent"), ((SolidColorBrush)bolt.Fill).Color);
            AssertColour(Theme(view, "Brush.Accent"), PixelOf(view, gutter.TranslatePoint(new Point(1, CodeViewMouse.MiddleOfShown(view, 10).Y), view)));
        });
    }

    [Fact]
    public void Selecting_and_copying_a_game_line_gives_the_game_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var area = Part<TextArea>(host.View);
            var document = area.Document;

            string Copied(int from, int to)
            {
                area.Selection = Selection.Create(area, document.GetLineByNumber(from).Offset, document.GetLineByNumber(to).EndOffset);
                var data = new DataObject();
                data.SetText(area.Selection.GetText());
                area.RaiseEvent(new DataObjectCopyingEventArgs(data, isDragDrop: false));

                return data.GetText();
            }

            Assert.Equal("\tHealth += amount;", Copied(10, 10));

            // A header in the selection is left out.
            Assert.Equal(string.Join(Environment.NewLine, "{", "\tif (Interface.CallHook(\"OnEarlier\") != null)"), Copied(2, 4));
        });
    }

    [Fact]
    public void A_click_on_a_line_after_a_hook_selects_the_right_statement()
    {
        StaRunner.RunAsync(async () =>
        {
            using var host = await ShowAsync();
            var view = host.View;
            var told = new List<int>();
            view.LineActivated += (_, e) => told.Add(e.Line);

            CodeViewMouse.ClickShown(view, 10);
            Assert.Equal(5, view.SelectedLine);
            CodeViewMouse.ClickShown(view, 4);
            Assert.Equal(3, view.SelectedLine);

            // A header and a drawn line are no lines of the code.
            CodeViewMouse.ClickShown(view, 3);
            CodeViewMouse.ClickShown(view, 9);
            Assert.Equal(3, view.SelectedLine);
            Assert.Equal([5, 3], told);

            // The keys pass over them, also where a click left the caret on one (a click in a test leaves it wherever the real pointer says).
            var area = Part<TextArea>(view);
            area.Focus();
            area.Caret.Line = 9;
            KeyInput.Press(area, Key.Down);
            Assert.Equal(4, view.SelectedLine);
            KeyInput.Press(area, Key.Down);
            Assert.Equal(5, view.SelectedLine);
            Assert.Equal(10, area.Caret.Line);
            KeyInput.Press(area, Key.Up);
            Assert.Equal(4, view.SelectedLine);
        });
    }
}
