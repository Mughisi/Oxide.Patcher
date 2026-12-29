using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The patch log tab of the drawer, the Copy log button, the line that says what the run wrote, and the clipboard service behind Copy log.
/// </summary>
public class PatchRunDrawerLogTests
{
    private static PatchRunDrawer DrawerOf(EditorRig rig) => (PatchRunDrawer)rig.Window.FindName("PatchDrawer");

    private static Button ChipOf(EditorRig rig) => (Button)rig.Window.FindName("StatusChip");

    // Before the first run the status is hidden or leads to the review, so a test that wants the drawer then asks for it as the menu does.
    private static void ShowDrawer(EditorRig rig) => PatchDrawerCommands.Show.Execute(PatchDrawerTab.Problems, (IInputElement)rig.Window.FindName("EditorBody"));

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static TextBlock ResultOf(PatchRunDrawer drawer) => (TextBlock)drawer.FindName("ResultText");

    private static TextBlock StatusLineOf(EditorRig rig) => (TextBlock)rig.Window.FindName("PatchStatus");

    private static void SelectTab(RadioButton tab) => ((ISelectionItemProvider)new RadioButtonAutomationPeer(tab).GetPattern(PatternInterface.SelectionItem)).Select();

    private static TextEditor LogBox(EditorRig rig) => rig.Find<TextEditor>("Patch log text");

    private static async Task<TextEditor> ShowLogTabAsync(EditorRig rig)
    {
        DrawerOf(rig).Show(PatchDrawerTab.Log);
        await rig.SettleAsync();

        return LogBox(rig);
    }

    /// <summary>
    /// An in-place run that wrote two patched assemblies and their two originals: three hooks applied and one failed (when <paramref name="withFailure"/>).
    /// </summary>
    internal static PatchRunResult Written(EditorRig rig, bool withFailure = true, string? outputFolder = null) =>
        new(
            new PatchReport(
                [
                    new HookResult(IdOf(rig, "OnPlayerHurt"), "OnPlayerHurt", withFailure ? HookOutcome.Failed : HookOutcome.Applied, withFailure ? "ILVerify found 1 error: StackUnexpected at offset 0x4B." : null, EditorProjects.Main),
                    new HookResult(IdOf(rig, "OnPlayerInit"), "OnPlayerInit", HookOutcome.Applied, null, EditorProjects.Main),
                    new HookResult(IdOf(rig, "InitOxide"), "InitOxide", HookOutcome.Applied, null, EditorProjects.Main),
                    new HookResult(IdOf(rig, "OnEntitySpawned"), "OnEntitySpawned", HookOutcome.Applied, null, EditorProjects.Other),
                ],
                withFailure ? [new Diagnostic("OXP2201", Severity.Error, "ILVerify rejected the patched method.", IdOf(rig, "OnPlayerHurt"), EditorProjects.Main)] : [])
            {
                WrittenFiles = ["Assembly-CSharp_Original.dll", "Rust.Global_Original.dll", "Assembly-CSharp.dll", "Rust.Global.dll"],
            },
            TimeSpan.FromSeconds(3.2),
            PatchWriteMode.InPlace,
            outputFolder ?? rig.GameFolder);

    /// <summary>
    /// A write that failed: the engine reports it and keeps the pristine copies it had made.
    /// </summary>
    internal static PatchRunResult FailedWrite(EditorRig rig) =>
        new(
            new PatchReport(
                [new HookResult(IdOf(rig, "OnPlayerHurt"), "OnPlayerHurt", HookOutcome.Applied, null, EditorProjects.Main)],
                [new Diagnostic(DiagnosticCodes.OutputWriteFailed, Severity.Error, "'Assembly-CSharp.dll' could not be written (The process cannot access the file because it is being used by another process.); the assemblies after it were not written.")])
            {
                OtherProblems = 1,
                WrittenFiles = ["Assembly-CSharp_Original.dll"],
            },
            TimeSpan.FromSeconds(1),
            PatchWriteMode.InPlace,
            rig.GameFolder);

    private static async Task PatchAsync(EditorRig rig, PatchRunResult result)
    {
        rig.Runner.OnRun = null;
        rig.Runner.Result = result;
        await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
        await rig.SettleAsync();
    }

    [Fact]
    public void The_drawer_has_a_Patch_log_tab_that_shows_the_log_and_Copy_log_copies_it()
    {
        StaRunner.RunAsync(async () =>
        {
            var clipboard = new FakeClipboardService();
            using var rig = await EditorRig.ShowAsync(clipboard: clipboard);
            var drawer = DrawerOf(rig);

            // Before a run: nothing to copy, and the log says what to do.
            ShowDrawer(rig);
            await rig.SettleAsync();
            var empty = await ShowLogTabAsync(rig);
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);
            Assert.Equal(string.Empty, empty.Text);
            var copy = rig.Find<Button>("Copy log");
            Assert.False(copy.IsEnabled);
            Assert.True(copy.Opacity < 1, "A button that can't be pressed is dimmed.");
            Assert.Contains("Nothing has run yet. Verify checks without writing, Patch writes the files.", WindowHelpers.VisibleTexts(drawer));

            var tabs = WindowHelpers.Descendants<RadioButton>(drawer).Select(static tab => AutomationProperties.GetName(tab)).ToList();
            Assert.Equal(["Patch log tab", "Problems tab", "ILVerify tab"], tabs);

            await PatchAsync(rig, Written(rig));
            var box = await ShowLogTabAsync(rig);
            Assert.Equal(rig.ViewModel.PatchRun.Log, box.Text);
            Assert.Contains("[failed] OnPlayerHurt: ILVerify found 1 error", box.Text, StringComparison.Ordinal);
            Assert.Contains("Written: Rust.Global.dll", box.Text, StringComparison.Ordinal);
            Assert.True(box.IsVisible);
            Assert.True(copy.IsEnabled);
            Assert.Equal(1.0, copy.Opacity);
            Assert.DoesNotContain("Nothing has run yet. Verify checks without writing, Patch writes the files.", WindowHelpers.VisibleTexts(drawer));

            WindowHelpers.Click(copy);
            await rig.SettleAsync();
            Assert.Equal(rig.ViewModel.PatchRun.Log, Assert.Single(clipboard.Texts));
            Assert.DoesNotContain("The log could not be copied.", WindowHelpers.VisibleTexts(drawer));

            // A copy that fails is said in the drawer, and it is not a failed run.
            clipboard.Succeeds = false;
            WindowHelpers.Click(copy);
            await rig.SettleAsync();
            Assert.Contains("The log could not be copied.", WindowHelpers.VisibleTexts(drawer));
            Assert.Equal(PatchRunState.Completed, rig.ViewModel.PatchRun.State);
            Assert.DoesNotContain(WindowHelpers.VisibleTexts(drawer), static text => text.StartsWith("Patch failed", StringComparison.Ordinal));

            clipboard.Succeeds = true;
            WindowHelpers.Click(copy);
            await rig.SettleAsync();
            Assert.DoesNotContain("The log could not be copied.", WindowHelpers.VisibleTexts(drawer));
        });
    }

    [Fact]
    public void Each_line_of_the_log_has_the_colour_of_what_it_says_and_not_of_the_names_in_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            await PatchAsync(rig, new PatchRunResult(
                new PatchReport(
                    [
                        new HookResult(IdOf(rig, "OnPlayerInit"), "[failed] looks bad", HookOutcome.Applied, null, EditorProjects.Main),
                        new HookResult(IdOf(rig, "OnPlayerHurt"), "[applied] looks fine", HookOutcome.Failed, "no", EditorProjects.Main),
                        new HookResult(IdOf(rig, "InitOxide"), "InitOxide", HookOutcome.Skipped, "why", EditorProjects.Main),
                    ],
                    [new Diagnostic("OXP0001", Severity.Warning, "Something is off.")]),
                TimeSpan.FromSeconds(1)));
            var box = await ShowLogTabAsync(rig);
            var row = (RowDefinition)rig.Window.FindName("DrawerRow");
            row.Height = new GridLength(420);
            await rig.SettleAsync();

            Color Theme(string key) => ((SolidColorBrush)box.FindResource(key)).Color;
            (Color Colour, FontWeight Weight) Of(string start)
            {
                var line = box.Document.Lines.First(line => box.Document.GetText(line).StartsWith(start, StringComparison.Ordinal));
                var view = box.TextArea.TextView;
                var visual = view.GetOrConstructVisualLine(line);
                var element = visual.Elements[0];
                var brush = element.TextRunProperties.ForegroundBrush;

                return (((SolidColorBrush)brush).Color, element.TextRunProperties.Typeface.Weight);
            }

            Assert.Equal((Theme("Brush.Success"), FontWeights.Normal), Of("[applied] [failed] looks bad"));
            Assert.Equal((Theme("Brush.Danger"), FontWeights.Normal), Of("[failed] [applied] looks fine"));
            Assert.Equal((Theme("Brush.Warning"), FontWeights.Normal), Of("[skipped] InitOxide"));
            Assert.Equal((Theme("Brush.Warning"), FontWeights.Normal), Of("[warning] OXP0001"));
            Assert.Equal((Theme("Brush.TextMuted"), FontWeights.Normal), Of("Project: "));
            Assert.Equal((Theme("Brush.Text"), FontWeights.Bold), Of("1 of 3 hooks applied"));

            // A run that failed: the reason is red, and the colours are those of the new log.
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Equal(Theme("Brush.Danger"), Of("Failed: The engine broke.").Colour);
            Assert.Equal(Theme("Brush.TextMuted"), Of("Oxide Patcher patch log").Colour);
        });
    }

    [Fact]
    public void The_log_text_is_selectable_read_only_and_scrolls()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var hooks = Enumerable.Range(0, 1000)
                .Select(i => new HookResult(IdOf(rig, "OnPlayerInit"), $"Hook{i:D4}" + new string('x', i == 3 ? 300 : 0), HookOutcome.Applied, null, EditorProjects.Main))
                .ToArray();
            await PatchAsync(rig, new PatchRunResult(new PatchReport([.. hooks], []), TimeSpan.FromSeconds(1)));
            var box = await ShowLogTabAsync(rig);

            Assert.True(box.IsReadOnly);
            Assert.False(box.ShowLineNumbers);
            Assert.False(box.WordWrap);
            Assert.StartsWith("Consolas", box.FontFamily.Source, StringComparison.Ordinal);
            Assert.Equal(ScrollBarVisibility.Auto, box.VerticalScrollBarVisibility);
            Assert.Equal(ScrollBarVisibility.Auto, box.HorizontalScrollBarVisibility);
            Assert.True(box.LineCount > 1000, $"The log box has {box.LineCount} lines.");
            Assert.True(box.ExtentHeight > box.ViewportHeight * 10, $"{box.ExtentHeight} in {box.ViewportHeight}");
            Assert.True(AtEnd(box), $"The newest line is in sight: {box.VerticalOffset} of {box.ExtentHeight}.");

            // The long line is near the top; it is as wide as the view reaches once it is in sight.
            box.ScrollToHome();
            await rig.SettleAsync();
            Assert.True(box.ExtentWidth > box.ViewportWidth, $"{box.ExtentWidth} in {box.ViewportWidth}");
            box.ScrollToEnd();
            await rig.SettleAsync();
            Assert.True(AtEnd(box));

            // Selectable: all of it, and a part of it (Ctrl+C is the editor's own).
            box.SelectAll();
            Assert.Equal(box.Text, box.SelectedText);
            box.Select(0, "Oxide Patcher".Length);
            Assert.Equal("Oxide Patcher", box.SelectedText);

            // What is copied has the line ends of the log, not those the editor would write. Copy with nothing selected takes nothing.
            var area = box.TextArea;
            box.Select(0, box.Document.GetLineByNumber(3).EndOffset);
            var data = area.Selection.CreateDataObject(area);
            area.RaiseEvent(new DataObjectCopyingEventArgs(data, false));
            Assert.Equal(box.Text[..box.Document.GetLineByNumber(3).EndOffset], data.GetData(DataFormats.UnicodeText));
            Assert.DoesNotContain('\r', (string)data.GetData(DataFormats.UnicodeText)!);
            box.Select(0, 0);
            Assert.False(ApplicationCommands.Copy.CanExecute(null, area));
            Assert.False(box.Options.CutCopyWholeLine);

            Assert.False(ApplicationCommands.Paste.CanExecute(null, area));
            Assert.False(ApplicationCommands.Cut.CanExecute(null, area));
            var menu = Assert.IsType<ContextMenu>(box.ContextMenu);
            Assert.Equal([ApplicationCommands.Copy, ApplicationCommands.SelectAll], menu.Items.OfType<MenuItem>().Select(static item => item.Command));

            // Escape in the log closes the drawer, like in the lists.
            Assert.True(area.Focus());
            Assert.True(KeyInput.Press(area, Key.Escape));
            await rig.SettleAsync();
            Assert.False(DrawerOf(rig).IsOpen);
        });
    }

    private static bool AtEnd(TextEditor box) => box.VerticalOffset >= box.ExtentHeight - box.ViewportHeight - 1;

    /// <summary>
    /// A run held open on the Patch log tab, with a way to report outcomes and wait until the log shows them.
    /// </summary>
    private sealed class LiveRun(EditorRig rig)
    {
        private readonly TaskCompletionSource<PatchRunResult> _end = new();
        private IProgress<PatchProgress> _progress = null!;
        private Task _run = Task.CompletedTask;
        private int _reported;

        public TextEditor Box { get; private set; } = null!;

        public List<HookResult> Hooks { get; } = [];

        public async Task StartAsync()
        {
            rig.Runner.OnRun = (_, progress, _) =>
            {
                _progress = progress!;

                return _end.Task;
            };
            _run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            Box = await ShowLogTabAsync(rig);
        }

        public async Task ReportAsync(int count, string tail = "")
        {
            for (var i = 0; i < count; i++)
            {
                var hook = new HookResult(IdOf(rig, "OnPlayerInit"), $"Hook{_reported++:D4}{tail}", HookOutcome.Applied, null, EditorProjects.Main);
                Hooks.Add(hook);
                _progress.Report(new PatchProgress(PatchEngine.HooksStage, _reported, 1000) { Hook = hook });
            }

            var last = $"Hook{_reported - 1:D4}";
            await StaRunner.WaitUntilAsync(() => Box.Text.Contains(last, StringComparison.Ordinal));
            await rig.SettleAsync();
        }

        public async Task EndAsync()
        {
            // As the engine reports a run that was checked.
            var report = new PatchReport([.. Hooks], []) { Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true) };
            _end.SetResult(new PatchRunResult(report, TimeSpan.FromSeconds(1), PatchWriteMode.InPlace, rig.GameFolder));
            await _run;
            await rig.SettleAsync();
        }
    }

    [Fact]
    public void The_log_fills_while_the_run_goes_and_follows_the_newest_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();

            // The header is there before the engine has said anything, instead of the text for a log without lines.
            Assert.StartsWith("Oxide Patcher patch log\nProject: ", live.Box.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Still running.", WindowHelpers.VisibleTexts(DrawerOf(rig)));

            await live.ReportAsync(1);
            var lines = live.Box.LineCount;
            await live.ReportAsync(1);
            Assert.Equal(lines + 1, live.Box.LineCount);

            await live.ReportAsync(200);
            Assert.True(live.Box.VerticalOffset > 0);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");
            await live.ReportAsync(50);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");

            // Scrolled sideways to read a long line, the view goes on following downwards only.
            await live.ReportAsync(1, new string('x', 400));
            live.Box.ScrollToHorizontalOffset(120);
            await rig.SettleAsync();
            await live.ReportAsync(1, new string('y', 400));
            Assert.Equal(120, live.Box.HorizontalOffset);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");

            // Each line that came is coloured by what it says.
            var view = live.Box.TextArea.TextView;
            var line = live.Box.Document.GetLineByNumber(live.Box.LineCount);
            var brush = (SolidColorBrush)view.GetOrConstructVisualLine(line).Elements[0].TextRunProperties.ForegroundBrush;
            Assert.Equal(((SolidColorBrush)live.Box.FindResource("Brush.Success")).Color, brush.Color);

            await live.EndAsync();
            Assert.Equal(rig.ViewModel.PatchRun.Log, live.Box.Text);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");
        });
    }

    [Fact]
    public void A_log_the_user_scrolled_up_stays_put_until_it_is_scrolled_back_to_the_end()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            await live.ReportAsync(200);

            live.Box.ScrollToVerticalOffset(40);
            await rig.SettleAsync();
            await live.ReportAsync(50);
            Assert.Equal(40, live.Box.VerticalOffset);
            await live.ReportAsync(1);
            Assert.Equal(40, live.Box.VerticalOffset);

            // Nor while another tab is in front or the drawer is closed.
            DrawerOf(rig).Show(PatchDrawerTab.Problems);
            await rig.SettleAsync();
            await live.ReportAsync(20);
            DrawerOf(rig).Close();
            await rig.SettleAsync();
            await live.ReportAsync(20);
            await ShowLogTabAsync(rig);
            await rig.SettleAsync();
            Assert.Equal(40, live.Box.VerticalOffset);

            live.Box.ScrollToEnd();
            await rig.SettleAsync();
            await live.ReportAsync(50);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");

            // The end of the run does not move a log that was scrolled up either.
            live.Box.ScrollToVerticalOffset(40);
            await rig.SettleAsync();
            await live.EndAsync();
            Assert.Equal(40, live.Box.VerticalOffset);
            Assert.Equal(rig.ViewModel.PatchRun.Log, live.Box.Text);

            // The next run is followed again.
            var next = new LiveRun(rig);
            await next.StartAsync();
            await next.ReportAsync(200);
            Assert.True(AtEnd(next.Box), $"{next.Box.VerticalOffset} of {next.Box.ExtentHeight} in {next.Box.ViewportHeight}");
            await next.EndAsync();
        });
    }

    [Fact]
    public void A_log_whose_newest_line_is_wider_than_the_view_can_be_scrolled_up()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            await live.ReportAsync(200);
            await live.ReportAsync(1, new string('x', 600));
            Assert.True(AtEnd(live.Box));
            Assert.True(live.Box.ExtentWidth > live.Box.ViewportWidth, $"{live.Box.ExtentWidth} in {live.Box.ViewportWidth}");

            // A few lines up, past the wide one: the horizontal bar goes.
            var up = live.Box.VerticalOffset - (4 * live.Box.TextArea.TextView.DefaultLineHeight);
            live.Box.ScrollToVerticalOffset(up);
            await rig.SettleAsync();
            Assert.Equal(up, live.Box.VerticalOffset, 1.0);
            Assert.True(live.Box.ExtentWidth <= live.Box.ViewportWidth, "The wide line is out of view.");
            await live.ReportAsync(5);
            Assert.Equal(up, live.Box.VerticalOffset, 1.0);
            await live.EndAsync();
            Assert.Equal(up, live.Box.VerticalOffset, 1.0);
        });
    }

    [Fact]
    public void The_horizontal_scroll_bar_leaves_the_newest_line_clear()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            await live.ReportAsync(200);
            await live.ReportAsync(1, new string('x', 600));
            Assert.True(AtEnd(live.Box));
            var bar = Assert.Single(WindowHelpers.Descendants<ScrollBar>(live.Box), static bar => bar.Orientation == Orientation.Horizontal && bar.IsVisible);
            var view = live.Box.TextArea.TextView;
            var last = live.Box.Document.GetLineByNumber(live.Box.Document.GetText(0, live.Box.Document.TextLength).TrimEnd('\n').Split('\n').Length);
            var bottom = view.GetVisualPosition(new TextViewPosition(last.LineNumber, 1), VisualYPosition.LineBottom) - view.ScrollOffset;

            var textEnds = view.TranslatePoint(bottom, live.Box).Y;
            var barStarts = bar.TranslatePoint(default, live.Box).Y;
            Assert.True(textEnds <= barStarts + 0.5, $"The newest line ends at {textEnds}, the bar starts at {barStarts}.");
            await live.EndAsync();
        });
    }

    [Fact]
    public void A_scroll_up_that_comes_with_a_taller_view_holds_and_a_taller_view_alone_goes_on_following()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            await live.ReportAsync(200);
            var height = live.Box.ActualHeight;

            // A view that only grows, and so moves up to stay full, has not been scrolled.
            live.Box.Height = height + 30;
            await rig.SettleAsync();
            await live.ReportAsync(50);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");

            // Both in one layout pass: what the view grew by does not explain the move.
            var up = live.Box.VerticalOffset - (8 * live.Box.TextArea.TextView.DefaultLineHeight);
            live.Box.Height = height + 60;
            live.Box.ScrollToVerticalOffset(up);
            await rig.SettleAsync();
            Assert.Equal(up, live.Box.VerticalOffset, 1.0);
            await live.ReportAsync(5);
            Assert.Equal(up, live.Box.VerticalOffset, 1.0);
            await live.EndAsync();
        });
    }

    [Fact]
    public void A_log_with_selected_text_stays_put_and_keeps_the_selection()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            await live.ReportAsync(200);
            var offset = live.Box.VerticalOffset;

            // A selection made from the bottom up, as by a drag that is still going: lines that come leave it the way round it is.
            var area = live.Box.TextArea;
            area.Caret.Offset = 10;
            area.Selection = Selection.Create(area, 40, 10);
            var from = area.Selection.StartPosition;
            await live.ReportAsync(10);
            Assert.Equal(from, area.Selection.StartPosition);
            Assert.Equal(30, area.Selection.Length);

            live.Box.SelectAll();
            var selected = live.Box.SelectedText;
            await live.ReportAsync(50);
            Assert.Equal(offset, live.Box.VerticalOffset);
            Assert.Equal(selected, live.Box.SelectedText);

            await live.EndAsync();
            Assert.Equal(offset, live.Box.VerticalOffset);
            Assert.Equal(selected, live.Box.SelectedText);
        });
    }

    [Fact]
    public void A_log_that_was_hidden_while_it_filled_shows_its_newest_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var live = new LiveRun(rig);
            await live.StartAsync();
            DrawerOf(rig).Show(PatchDrawerTab.Problems);
            await rig.SettleAsync();

            await live.ReportAsync(200);
            await ShowLogTabAsync(rig);
            await rig.SettleAsync();

            Assert.True(live.Box.VerticalOffset > 0);
            Assert.True(AtEnd(live.Box), $"{live.Box.VerticalOffset} of {live.Box.ExtentHeight} in {live.Box.ViewportHeight}");
            await live.EndAsync();
        });
    }

    [Fact]
    public void After_a_clean_run_the_drawer_opens_on_the_log_and_after_a_failing_run_on_the_problems()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);

            await PatchAsync(rig, Written(rig, withFailure: false));
            Assert.True(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);
            Assert.True(LogBox(rig).IsVisible);

            await PatchAsync(rig, Written(rig));
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);

            // Problems that belong to no hook are listed with the others.
            await PatchAsync(rig, new PatchRunResult(new PatchReport([], [new Diagnostic("OXP4001", Severity.Error, "Bad folder.")]) { OtherProblems = 1 }, TimeSpan.FromSeconds(1)));
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);

            // A verify run behaves like a patch.
            rig.Runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromMilliseconds(4));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);

            // A run that failed has no rows: the log is what says why.
            SelectTab(rig.Find<RadioButton>("Problems tab"));
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);
            Assert.Contains("Failed: The engine broke.", LogBox(rig).Text, StringComparison.Ordinal);

            // A clean run of a drawer the user closed while it ran does not open it again, but it is on the log for the next time.
            SelectTab(rig.Find<RadioButton>("Problems tab"));
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => gate.Task;
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            drawer.Close();
            gate.SetResult(Written(rig, withFailure: false));
            await run;
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);

            // The chip still opens the problems.
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);
        });
    }

    [Fact]
    public void The_summary_line_shows_the_result_summary()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            ShowDrawer(rig);
            await rig.SettleAsync();
            Assert.False(ResultOf(drawer).IsVisible);
            Assert.False(StatusLineOf(rig).IsVisible);

            // A patch: what was written, wrapped, with the whole text as its tooltip; the status bar says it in short.
            await PatchAsync(rig, Written(rig));
            var result = ResultOf(drawer);
            Assert.True(result.IsVisible);
            Assert.Equal(rig.ViewModel.PatchRun.ResultSummary, result.Text);
            Assert.Equal($"Wrote 2 files to {rig.GameFolder} (originals kept as *_Original.dll)", result.Text);
            Assert.Equal(TextWrapping.Wrap, result.TextWrapping);
            var tip = Assert.IsType<ToolTip>(result.ToolTip);
            Assert.NotNull(tip.Content);
            Assert.True(StatusLineOf(rig).IsVisible);
            Assert.Equal("Wrote 2 files", StatusLineOf(rig).Text);

            // A verify run.
            rig.Runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromMilliseconds(4));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Equal("Verify done, nothing written", ResultOf(drawer).Text);
            Assert.Equal("Verify finished, nothing was written", StatusLineOf(rig).Text);

            // A verify run that took over from a patch that was writing: the folder has changed, and the status bar and the drawer say so.
            var writing = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => writing.Task;
            var superseded = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            rig.Runner.OnRun = null;
            var dry = rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            writing.SetResult(Written(rig));
            await superseded;
            await dry;
            await rig.SettleAsync();
            Assert.Equal("The previous patch wrote 2 files", StatusLineOf(rig).Text);
            Assert.EndsWith($"The previous patch had already written 2 files to {rig.GameFolder}", ResultOf(drawer).Text, StringComparison.Ordinal);

            // A failed write: what was not written and the whole message of why.
            await PatchAsync(rig, FailedWrite(rig));
            Assert.Equal("The patched assemblies were not written (1 pristine *_Original.dll copy was made)", ResultOf(drawer).Text);
            var error = (TextBlock)drawer.FindName("RunErrorText");
            Assert.True(error.IsVisible);
            Assert.Equal(rig.ViewModel.PatchRun.ErrorMessage, error.Text);
            Assert.Equal(TextWrapping.Wrap, error.TextWrapping);
            Assert.False(StatusLineOf(rig).IsVisible);

            // Cancelled after the engine had written (a runner that does not stop).
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => gate.Task;
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.False(ResultOf(drawer).IsVisible);
            Assert.False(StatusLineOf(rig).IsVisible);
            rig.ViewModel.PatchRun.CancelCommand.Execute(null);
            gate.SetResult(Written(rig));
            await run;
            await rig.SettleAsync();
            Assert.Equal("Cancelled after writing 2 files", ResultOf(drawer).Text);
            Assert.Equal("Cancelled after writing 2 files", StatusLineOf(rig).Text);

            // A long folder wraps inside the drawer of the narrowest window instead of being cut off.
            rig.Window.Width = rig.Window.MinWidth;
            await PatchAsync(rig, Written(rig, outputFolder: @"D:\Games\Steam Library\steamapps\common\rust_dedicated_server_staging_branch\RustDedicated_Data\Managed"));
            result = ResultOf(drawer);
            Assert.True(result.ActualWidth <= drawer.ActualWidth, $"{result.ActualWidth} of {drawer.ActualWidth}");
            Assert.True(result.ActualHeight > result.FontSize * 2, $"The summary is {result.ActualHeight} high: it is not wrapped.");
        });
    }

    [Fact]
    public void The_status_bar_stays_in_the_window_when_it_shrinks_while_the_drawer_is_open()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            await rig.SettleAsync();
            await PatchAsync(rig, Written(rig));
            Assert.True(DrawerOf(rig).IsOpen);

            // In one step, from a large window to the smallest one: the drawer gives way, the status bar stays.
            rig.Window.Height = rig.Window.MinHeight;
            rig.Window.Width = rig.Window.MinWidth;
            await rig.SettleAsync();
            await rig.SettleAsync();

            var client = (FrameworkElement)VisualTreeHelper.GetChild(rig.Window, 0);
            var status = StatusLineOf(rig);
            var bottom = status.TransformToAncestor(client).Transform(new Point(0, status.ActualHeight)).Y;
            Assert.True(bottom <= client.ActualHeight + 0.5, $"The status bar ends at {bottom} in a window {client.ActualHeight} high.");
            var row = (RowDefinition)rig.Window.FindName("DrawerRow");
            Assert.True(row.ActualHeight >= 120 - 0.5, $"The drawer is {row.ActualHeight} high.");

            // Back to a large window: the drawer has its height again.
            rig.Window.Height = 800;
            await rig.SettleAsync();
            await rig.SettleAsync();
            Assert.InRange(row.ActualHeight, 234, 238);
        });
    }

    [Fact]
    public void The_status_line_says_what_a_run_did_to_the_disk()
    {
        static string Line(PatchWriteMode mode, PatchRunState state, bool wrote, int files, int earlier = 0) => Oxide.Patcher.Desktop.Converters.PatchRunTexts.StatusLine(mode, state, wrote, files, earlier);

        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.None, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.DryRun, PatchRunState.None, false, 0));
        Assert.Equal("Wrote 1 file", Line(PatchWriteMode.InPlace, PatchRunState.Completed, true, 1));
        Assert.Equal("Wrote 7 files", Line(PatchWriteMode.InPlace, PatchRunState.Completed, true, 7));
        Assert.Equal("Wrote 7 files", Line(PatchWriteMode.InPlace, PatchRunState.Stale, true, 7));
        Assert.Equal("Cancelled after writing 3 files", Line(PatchWriteMode.InPlace, PatchRunState.Cancelled, true, 3));
        Assert.Equal("Verify finished, nothing was written", Line(PatchWriteMode.DryRun, PatchRunState.Completed, false, 0));
        Assert.Equal("Verify finished, nothing was written", Line(PatchWriteMode.DryRun, PatchRunState.Stale, false, 0));

        // The run took over from a patch that had written: "nothing was written" alone would be wrong about the folder.
        Assert.Equal("The previous patch wrote 7 files", Line(PatchWriteMode.DryRun, PatchRunState.Completed, false, 0, 7));
        Assert.Equal("The previous patch wrote 1 file", Line(PatchWriteMode.InPlace, PatchRunState.Cancelled, false, 0, 1));
        Assert.Equal("Wrote 2 files", Line(PatchWriteMode.InPlace, PatchRunState.Completed, true, 2, 7));
        Assert.Equal(string.Empty, Line(PatchWriteMode.DryRun, PatchRunState.Running, false, 0, 0));

        // Nothing to say: a run that goes, a cancel before a write, a failed run (also one that left files it could not take back: the drawer says that).
        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.Running, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.DryRun, PatchRunState.Running, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.Cancelled, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.DryRun, PatchRunState.Cancelled, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.DryRun, PatchRunState.Failed, false, 0));
        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.Failed, false, 1));
        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.Cancelled, false, 1));
        Assert.Equal(string.Empty, Line(PatchWriteMode.InPlace, PatchRunState.Completed, false, 0));
    }

    [Fact]
    public void At_the_smallest_drawer_the_band_of_a_failed_write_leaves_log_lines_in_sight()
    {
        StaRunner.RunAsync(async () =>
        {
            var clipboard = new FakeClipboardService { Succeeds = false };
            using var rig = await EditorRig.ShowAsync(clipboard: clipboard);
            rig.Window.Width = rig.Window.MinWidth;
            rig.Window.Height = 800;
            await PatchAsync(rig, FailedWrite(rig));
            rig.ViewModel.PatchRun.CopyLogCommand.Execute(null);
            var box = await ShowLogTabAsync(rig);
            var drawer = DrawerOf(rig);
            var band = (ScrollViewer)drawer.FindName("BandScroll");
            var row = (RowDefinition)rig.Window.FindName("DrawerRow");

            foreach (var height in new[] { 120d, 170d })
            {
                row.Height = new GridLength(height);
                await rig.SettleAsync();
                await rig.SettleAsync();

                var bottom = box.TransformToAncestor(drawer).Transform(new Point(0, box.ActualHeight)).Y;
                Assert.True(bottom <= drawer.ActualHeight + 0.5, $"The log ends at {bottom} in a drawer {drawer.ActualHeight} high.");
                Assert.True(box.ActualHeight >= 54, $"The log is {box.ActualHeight} high in a drawer of {height}.");

                // What the band cannot show is a scroll away, and the answer to Copy log is at its top.
                var copyError = (TextBlock)drawer.FindName("CopyErrorText");
                var top = copyError.TransformToAncestor(band).Transform(new Point()).Y;
                Assert.True(top >= 0 && top + copyError.ActualHeight <= band.ActualHeight + 0.5, $"The copy error is at {top} of {band.ActualHeight}.");
                Assert.False(band.Focusable);
            }

            // A drawer with room shows the whole band.
            row.Height = new GridLength(300);
            await rig.SettleAsync();
            await rig.SettleAsync();
            Assert.Equal(0, band.ScrollableHeight);
        });
    }

    [Fact]
    public void A_bare_c_does_not_copy_the_log_and_a_bare_l_does_not_switch_tabs()
    {
        StaRunner.RunAsync(async () =>
        {
            var clipboard = new FakeClipboardService();
            using var rig = await EditorRig.ShowAsync(clipboard: clipboard);
            await PatchAsync(rig, Written(rig));
            var drawer = DrawerOf(rig);
            drawer.Show(PatchDrawerTab.Problems);
            await rig.SettleAsync();

            // A button takes no text, so a letter typed on it goes on to the access keys of the window.
            var button = rig.Find<Button>("Patch");
            TextInput.Type(button, "c");
            TextInput.Type(button, "l");
            await rig.SettleAsync();

            Assert.Empty(clipboard.Texts);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);
        });
    }

    [Fact]
    public void Automation_names_exist_for_Copy_log_and_the_log_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await PatchAsync(rig, Written(rig));
            await ShowLogTabAsync(rig);

            var drawer = DrawerOf(rig);
            var interactive = WindowHelpers.Descendants<Control>(drawer)
                .Where(static control => control is Button or RadioButton or TextBox or TextEditor or ToggleButton && !IsInTemplateOfText(control))
                .ToList();
            var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
            foreach (var expected in new[] { "Patch log tab", "Copy log", "Patch log text" })
            {
                Assert.Contains(expected, names);
            }

            Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} has no automation name."));
        });
    }

    private static bool IsInTemplateOfText(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is TextBoxBase or TextEditor or ScrollBar)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void The_new_controls_are_themed_not_Aero2()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await PatchAsync(rig, Written(rig));
            var box = await ShowLogTabAsync(rig);

            // The log has the colours of the theme and the scroll bars of the other scrolled views of the window.
            Assert.True(Brightness(box.Foreground) > 500, "The log text is light on the dark drawer.");
            var bar = WindowHelpers.Descendants<ScrollBar>(box).First(static bar => bar.Orientation == Orientation.Vertical);
            Assert.Equal(DependencyProperty.UnsetValue, bar.ReadLocalValue(FrameworkElement.StyleProperty));
            Assert.Same(bar.FindResource(typeof(ScrollBar)), bar.Style);

            // Copy log is a quiet button, the new tab the same tab as the others.
            var copy = rig.Find<Button>("Copy log");
            Assert.Same(rig.Find<Button>("Close the patch results").Template, copy.Template);
            Assert.Same(rig.Find<RadioButton>("Problems tab").Template, rig.Find<RadioButton>("Patch log tab").Template);
        });
    }

    private static int Brightness(Brush brush) => brush is SolidColorBrush { Color: var colour } ? colour.R + colour.G + colour.B : 0;

#pragma warning disable CA2201 // The tests throw what the clipboard of Windows throws.
    [Fact]
    public void The_clipboard_service_retries_a_locked_clipboard()
    {
        var calls = new List<string>();
        var waits = 0;

        // Locked twice, free the third time.
        var service = new WpfClipboardService(
            text =>
            {
                calls.Add(text);
                if (calls.Count < 3)
                {
                    throw new COMException("The clipboard is locked.", unchecked((int)0x800401D0));
                }
            },
            _ => waits++);
        Assert.True(service.TrySetText("the log"));
        Assert.Equal(["the log", "the log", "the log"], calls);
        Assert.Equal(2, waits);

        // Locked all the time: three tries, then false and no exception.
        calls.Clear();
        waits = 0;
        var locked = new WpfClipboardService(
            text =>
            {
                calls.Add(text);
                throw new COMException("The clipboard is locked.", unchecked((int)0x800401D0));
            },
            _ => waits++);
        Assert.False(locked.TrySetText("the log"));
        Assert.Equal(3, calls.Count);
        Assert.Equal(2, waits);

        // The base class of COMException counts too.
        Assert.False(new WpfClipboardService(static _ => throw new ExternalException("Locked."), static _ => { }).TrySetText("x"));
    }
#pragma warning restore CA2201

    [Fact]
    public void The_application_registers_the_clipboard_of_WPF_over_the_fallback()
    {
        StaRunner.Run(() =>
        {
            using var temp = new TempDirectory();
            using var host = App.BuildHost(TestApp.Paths(temp));

            Assert.IsType<WpfClipboardService>(host.Services.GetRequiredService<IClipboardService>());
        });
    }
}
