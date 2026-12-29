using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The patch drawer, the status chip and the failed-hook marks of the hook list, through the editor window over a real session and a fake patch runner.
/// </summary>
public class PatchRunDrawerTests
{
    /// <summary>
    /// What ILVerify says for a method it rejects: long, with the offsets and types, so that it wraps over several lines.
    /// </summary>
    internal static readonly string LongReason =
        "ILVerify: [IL]: Error [StackUnexpected]: [Assembly-CSharp.dll : BasePlayer::Hurt(float32, string)][offset 0x0000004B][found Int32][expected ref 'System.Object'] Unexpected type on the stack. "
        + "The patched method no longer passes verification, so the engine rolled the hook back: the value pushed at 0x0000004B is not assignable to the parameter of Interface::CallHook(string, object). "
        + "Check the argument behaviour of the hook and the injection index, then run the patch again; the original method was left as it was. [IL]: Error [ReturnMissing]: [offset 0x00000090] Return value missing on the stack. "
        + "[IL]: Error [BackwardBranch]: [offset 0x000000A2][found Int32][expected Int32] A branch target of the hook points into the middle of the instruction that was injected before it, which the verifier does not accept.";

    private static PatchRunDrawer DrawerOf(EditorRig rig) => (PatchRunDrawer)rig.Window.FindName("PatchDrawer");

    private static Button ChipOf(EditorRig rig) => (Button)rig.Window.FindName("StatusChip");

    // Before the first run the chip starts Verify, so a test that wants the drawer then asks for it as the menu does.
    private static void ShowDrawer(EditorRig rig) => PatchDrawerCommands.Show.Execute(PatchDrawerTab.Problems, (IInputElement)rig.Window.FindName("EditorBody"));

    private static RowDefinition DrawerRowOf(EditorRig rig) => (RowDefinition)rig.Window.FindName("DrawerRow");

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static TextBlock SummaryOf(PatchRunDrawer drawer) => (TextBlock)drawer.FindName("Summary");

    private static ListBox ProblemList(EditorRig rig) => rig.Find<ListBox>("Problems list");

    private static TextBox VerifierBox(EditorRig rig) => rig.Find<TextBox>("ILVerify text");

    private static TextBlock GlyphOf(ListBoxItem row) => WindowHelpers.Descendants<TextBlock>(row).Single(static block => block.Name == "Glyph");

    private const string _ignored = "Hook 'OnPlayerInit' is ignored: A clone replaces this hook.";

    private static void SelectTab(RadioButton tab) => ((ISelectionItemProvider)new RadioButtonAutomationPeer(tab).GetPattern(PatternInterface.SelectionItem)).Select();

    private static List<ListBoxItem> RowsOf(ListBox list) => WindowHelpers.Descendants<ListBoxItem>(list).ToList();

    private static void DoubleClick(ListBoxItem row) =>
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent, Source = row });

    private static void Drag(GridSplitter splitter, double vertical)
    {
        splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
        splitter.RaiseEvent(new DragDeltaEventArgs(0, vertical));
        splitter.RaiseEvent(new DragCompletedEventArgs(0, vertical, false));
        splitter.UpdateLayout();
    }

    /// <summary>
    /// Two hooks not applied (one failed with a long ILVerify reason, one skipped), one applied, and three diagnostics as the engine reports them: the error and the warning
    /// that repeat the hooks' reasons, and a note.
    /// </summary>
    internal static PatchRunResult TwoFailuresAndThreeDiagnostics(EditorRig rig) =>
        new(
            new PatchReport(
                [
                    new HookResult(IdOf(rig, "OnPlayerHurt"), "OnPlayerHurt", HookOutcome.Failed, LongReason, EditorProjects.Main),
                    new HookResult(IdOf(rig, "OnPlayerInit"), "OnPlayerInit", HookOutcome.Skipped, "A clone replaces this hook.", EditorProjects.Main),
                    new HookResult(IdOf(rig, "OnEntitySpawned"), "OnEntitySpawned", HookOutcome.Applied, null, EditorProjects.Other),
                ],
                [
                    new Diagnostic("OXP2201", Severity.Error, LongReason, IdOf(rig, "OnPlayerHurt"), EditorProjects.Main),
                    new Diagnostic("OXP2301", Severity.Warning, _ignored, IdOf(rig, "OnPlayerInit"), EditorProjects.Main),
                    new Diagnostic("OXP9001", Severity.Info, "Verified 867 methods."),
                ]),
            TimeSpan.FromSeconds(3.2));

    private static PatchRunResult Clean() => new(new PatchReport([], []), TimeSpan.FromMilliseconds(40));

    /// <summary>
    /// A method whose second hook breaks it, a hook the run skipped, and a warning that belongs to no hook.
    /// </summary>
    internal static PatchRunResult CulpritTakenAndSkipped(EditorRig rig)
    {
        const string culprit = "This hook makes BasePlayer::Hurt invalid, so the method keeps its original code. At `pop` (instruction 0 of this hook): an instruction takes more values from the evaluation stack than there are.";
        const string taken = "Not applied because hook 'OnPlayerHurt' on the same method failed verification, so BasePlayer::Hurt keeps its original code.";
        var hurt = IdOf(rig, "OnPlayerHurt");
        var kill = IdOf(rig, "OnPlayerKilled");
        var init = IdOf(rig, "OnPlayerInit");

        return new PatchRunResult(
            new PatchReport(
                [
                    new HookResult(kill, "OnPlayerKilled", HookOutcome.Failed, taken, EditorProjects.Main) { CausedBy = hurt },
                    new HookResult(init, "OnPlayerInit", HookOutcome.Skipped, "it is flagged: the method changed", EditorProjects.Main),
                    new HookResult(hurt, "OnPlayerHurt", HookOutcome.Failed, culprit, EditorProjects.Main) { CausedBy = hurt },
                ],
                [
                    new Diagnostic(DiagnosticCodes.VerifierRejectedMethod, Severity.Error, taken, kill, EditorProjects.Main),
                    new Diagnostic(DiagnosticCodes.VerifierRejectedMethod, Severity.Error, culprit, hurt, EditorProjects.Main),
                    new Diagnostic(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, "Assembly-CSharp.dll may be a newer game build than Assembly-CSharp_Original.dll."),
                ])
            { Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true) },
            TimeSpan.FromSeconds(3.2));
    }

    private static async Task RunWithAsync(EditorRig rig, PatchRunResult result)
    {
        rig.Runner.OnRun = null;
        rig.Runner.Result = result;
        await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
        await rig.SettleAsync();
    }

    [Fact]
    public void The_drawer_is_closed_at_first_and_says_what_to_do_when_the_user_opens_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            Assert.False(drawer.IsOpen);
            Assert.False(drawer.IsVisible);
            Assert.Equal(0, DrawerRowOf(rig).ActualHeight);

            // Before there is a run there is no chip; the drawer opens on the problems.
            Assert.False(ChipOf(rig).IsVisible);
            ShowDrawer(rig);
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.True(drawer.IsVisible);
            Assert.True(DrawerRowOf(rig).ActualHeight > 100);
            Assert.True(rig.Find<RadioButton>("Problems tab").IsChecked);
            Assert.Contains("Problems (0)", WindowHelpers.VisibleTexts(drawer));
            Assert.Contains("Nothing has run yet.", WindowHelpers.VisibleTexts(drawer));
            Assert.Equal(string.Empty, SummaryOf(drawer).Text);
            Assert.Empty(RowsOf(ProblemList(rig)));

            // The ILVerify tab has its own words.
            SelectTab(rig.Find<RadioButton>("ILVerify tab"));
            await rig.SettleAsync();
            Assert.Equal(PatchDrawerTab.Verifier, drawer.SelectedTab);
            Assert.Equal("Runs when you press Verify, and with every patch unless it is off in Project settings.", VerifierBox(rig).Text);
        });
    }

    [Fact]
    public void The_status_chip_shows_the_failed_count_after_a_run()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var chip = ChipOf(rig);

            // The words, and the colour that goes with them: muted text in a plain frame for a neutral status.
            void AssertChip(string text, string tone)
            {
                Assert.Equal(text, AutomationProperties.GetName(chip));
                Assert.Contains(text, WindowHelpers.VisibleTexts(chip));
                Assert.Same(rig.Window.FindResource(tone), chip.Foreground);
                Assert.Same(rig.Window.FindResource(tone == "Brush.TextMuted" ? "Brush.Border" : tone), chip.BorderBrush);
            }

            // Nothing ran and nothing is flagged: there is no chip.
            Assert.False(chip.IsVisible);

            // One hook failed and one was skipped: the failure is what the chip says.
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.Equal(2, rig.ViewModel.PatchRun.FailedHooks.Count);
            AssertChip("1 failed", "Brush.Danger");

            // A real button: enabled, in the tab order, with the keyboard.
            Assert.True(chip.IsEnabled);
            Assert.True(chip.IsVisible);
            Assert.True(chip.Focusable && chip.IsTabStop);
            Assert.True(chip.Focus());
            Assert.StartsWith("1 failed. ", AutomationProperties.GetHelpText(chip), StringComparison.Ordinal);
            Assert.Equal(AutomationProperties.GetHelpText(chip), chip.ToolTip);
            Assert.True(chip.IsVisible && chip.IsEnabled);

            var hurt = IdOf(rig, "OnPlayerHurt");
            var init = IdOf(rig, "OnPlayerInit");
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([new HookResult(hurt, "OnPlayerHurt", HookOutcome.Failed, "boom", EditorProjects.Main), new HookResult(init, "OnPlayerInit", HookOutcome.Failed, "bang", EditorProjects.Main)], []), TimeSpan.FromSeconds(1)));
            AssertChip("2 failed", "Brush.Danger");

            // Only skipped hooks: "N skipped", never "failed".
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([new HookResult(init, "OnPlayerInit", HookOutcome.Skipped, "A clone replaces this hook.", EditorProjects.Main)], []), TimeSpan.FromSeconds(1)));
            AssertChip("1 skipped", "Brush.Warning");

            // A run that found nothing says so, and the chip stays.
            await RunWithAsync(rig, Clean());
            AssertChip("All hooks match", "Brush.Success");

            // Problems that belong to no hook are still problems.
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([], []) { OtherProblems = 3 }, TimeSpan.FromSeconds(1)));
            AssertChip("3 problems", "Brush.Warning");

            // A hook flagged for review is said, and that the results are older than the project.
            Assert.True(rig.ViewModel.ApplyEdit("Flag", project => HookEdits.UpdateSimple(project, hurt, hook => hook with { Flagged = true })));
            await rig.SettleAsync();
            AssertChip("1 hook needs review (before your last edit)", "Brush.Warning");

            // The run itself failing.
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            AssertChip("Patch failed", "Brush.Danger");
        });
    }

    [Fact]
    public void The_chip_says_what_the_run_is_doing_while_it_runs_and_after_a_cancel()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var chip = ChipOf(rig);
            rig.Runner.OnRun = async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);

                return Clean();
            };
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Contains("Patch running…", WindowHelpers.VisibleTexts(chip));

            rig.ViewModel.PatchRun.CancelCommand.Execute(null);
            await run;
            await rig.SettleAsync();
            Assert.Contains("Cancelled", WindowHelpers.VisibleTexts(chip));

            var check = rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Contains("Verify running…", WindowHelpers.VisibleTexts(chip));
            rig.ViewModel.PatchRun.CancelCommand.Execute(null);
            await check;
        });
    }

    [Fact]
    public void Clicking_the_status_chip_opens_the_drawer_on_the_problems()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.True(drawer.IsOpen);

            // The user looks at what ILVerify found and closes the drawer.
            SelectTab(rig.Find<RadioButton>("ILVerify tab"));
            drawer.Close();
            await rig.SettleAsync();
            Assert.False(drawer.IsVisible);

            // The chip opens it again, on the problems, whatever tab was in front.
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.True(drawer.IsVisible);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);
            Assert.True(rig.Find<RadioButton>("Problems tab").IsChecked);
            Assert.Equal(2, RowsOf(ProblemList(rig)).Count);

            // The chip is a button: it takes the keyboard focus (Space and Enter click it like any button) and opens the drawer again.
            drawer.Close();
            await rig.SettleAsync();
            Assert.True(ChipOf(rig).Focus());
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
        });
    }

    [Fact]
    public void The_drawer_opens_when_a_run_starts_and_when_it_ends_with_something_to_show()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => gate.Task;

            // A run starts: the drawer opens, so that its progress is seen.
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.True(drawer.IsVisible);

            // The user closes it; the run ends with failures: it opens again, on the problems, whatever tab was in front.
            SelectTab(rig.Find<RadioButton>("ILVerify tab"));
            drawer.Close();
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            gate.SetResult(TwoFailuresAndThreeDiagnostics(rig));
            await run;
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);

            // A run that finds nothing does not open it when it ends (it did when it started).
            drawer.Close();
            gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => gate.Task;
            run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            drawer.Close();
            gate.SetResult(Clean());
            await run;
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            Assert.False(drawer.IsVisible);

            // Problems that belong to no hook are problems too.
            drawer.Close();
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([], [new Diagnostic("OXP4001", Severity.Error, "The output folder is not valid.")]) { OtherProblems = 1 }, TimeSpan.FromSeconds(1)));
            Assert.True(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);

            // An error of the run itself.
            drawer.Close();
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);

            // An edit that makes the results stale (and an undo that makes them current) does not open a closed drawer.
            await RunWithAsync(rig, Clean());
            drawer.Close();
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            rig.ViewModel.UndoCommand.Execute(null);
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
        });
    }

    [Fact]
    public void Escape_closes_the_drawer_but_first_clears_the_search_when_the_search_box_has_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            var search = rig.Find<TextBox>("Search hooks");

            // Nothing to close: Escape is left alone.
            Assert.False(KeyInput.Press(rig.Find<ListBox>("Hook list"), Key.Escape));

            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.True(drawer.IsOpen);

            // The search box has text and the keyboard: the first Escape clears it and the drawer stays.
            search.Text = "kill";
            Assert.True(KeyInput.Press(search, Key.Escape));
            await rig.SettleAsync();
            Assert.Equal(string.Empty, search.Text);
            Assert.True(drawer.IsOpen);

            // The second one (the box is empty now) closes the drawer.
            Assert.True(KeyInput.Press(search, Key.Escape));
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            Assert.False(drawer.IsVisible);
            Assert.Equal(0, DrawerRowOf(rig).ActualHeight);

            // From the list of hooks and from inside the drawer too.
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.True(KeyInput.Press(rig.Find<ListBox>("Hook list"), Key.Escape));
            Assert.False(drawer.IsOpen);
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.True(KeyInput.Press(RowsOf(ProblemList(rig))[0], Key.Escape));
            Assert.False(drawer.IsOpen);

            // F5 still runs, with the drawer closed or open.
            var runs = rig.Runner.Requests.Count;
            Assert.True(KeyInput.Press(search, Key.F5));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == runs + 1);
        });
    }

    [Fact]
    public void The_close_button_closes_the_drawer_and_the_state_is_kept_while_the_window_lives()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.True(drawer.IsOpen);

            WindowHelpers.Click(rig.Find<Button>("Close the patch results"));
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            Assert.False(drawer.IsVisible);

            // The results stay in the view-model and in the chip while the drawer is closed.
            Assert.Equal(2, rig.ViewModel.PatchRun.FailedHooks.Count);
            Assert.Contains("1 failed", WindowHelpers.VisibleTexts(ChipOf(rig)));
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.Equal(2, RowsOf(ProblemList(rig)).Count);
        });
    }

    [Fact]
    public void The_splitter_resizes_the_drawer_with_a_minimum_and_the_editor_area_keeps_its_minimum()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            var drawerRow = DrawerRowOf(rig);
            var body = (Grid)rig.Window.FindName("EditorBody");
            var editorRow = body.RowDefinitions[1];
            var splitter = rig.Find<GridSplitter>("Resize the patch results");
            Assert.False(splitter.IsVisible);

            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.True(splitter.IsVisible);
            Assert.InRange(drawerRow.ActualHeight, 234, 238);
            Assert.Equal(120, drawerRow.MinHeight);
            Assert.True(editorRow.MinHeight >= 200);
            Assert.Equal(GridResizeDirection.Rows, splitter.ResizeDirection);

            // Dragged down as far as it goes, the drawer stops at its minimum; dragged up, the editor area stops at its own.
            Drag(splitter, 2000);
            await rig.SettleAsync();
            Assert.Equal(120, drawerRow.ActualHeight);
            Drag(splitter, -4000);
            await rig.SettleAsync();
            Assert.True(editorRow.ActualHeight >= editorRow.MinHeight - 0.5, $"The editor area is {editorRow.ActualHeight} high.");
            Assert.True(drawerRow.ActualHeight > 300);

            // A height in between is kept when the drawer is closed and opened again.
            Drag(splitter, 4000);
            Drag(splitter, -60);
            await rig.SettleAsync();
            Assert.InRange(drawerRow.ActualHeight, 178, 182);
            drawer.Close();
            await rig.SettleAsync();
            Assert.Equal(0, drawerRow.ActualHeight);
            WindowHelpers.Click(ChipOf(rig));
            await rig.SettleAsync();
            Assert.InRange(drawerRow.ActualHeight, 178, 182);

            // In the smallest window the whole shell still fits: the drawer gives way, never the editor area or the status bar.
            rig.Window.Height = rig.Window.MinHeight;
            await rig.SettleAsync();
            Assert.True(editorRow.ActualHeight >= editorRow.MinHeight - 0.5, $"The editor area is {editorRow.ActualHeight} high.");
            Assert.True(drawerRow.ActualHeight >= 120 - 0.5);
            Assert.True(body.RowDefinitions.Sum(static row => row.ActualHeight) <= body.ActualHeight + 0.5, "The rows are taller than the window.");
        });
    }

    [Fact]
    public void Problem_rows_show_the_hook_and_why_with_the_counts_on_the_tab_and_beside_the_tabs()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));

            // The diagnostics repeat what the rows say and the note stays in the log: two rows.
            var rows = RowsOf(ProblemList(rig));
            Assert.Equal(["OnPlayerHurt", "OnPlayerInit"], rows.Select(static row => AutomationProperties.GetName(row)));
            var first = WindowHelpers.VisibleTexts(rows[0]).ToList();
            Assert.Contains("OnPlayerHurt", first);
            Assert.Contains(LongReason, first);
            Assert.Contains("Fix in editor", first);
            var second = WindowHelpers.VisibleTexts(rows[1]).ToList();
            Assert.Contains("OnPlayerInit", second);
            Assert.Contains("A clone replaces this hook.", second);
            Assert.Contains("Open hook", second);

            Assert.Equal("Patch done: 1 failed, 1 skipped", SummaryOf(drawer).Text);
            var texts = WindowHelpers.VisibleTexts(drawer).ToList();
            Assert.Contains("Patch log", texts);
            Assert.Contains("Problems (2)", texts);
            Assert.Contains("ILVerify", texts);
        });
    }

    [Fact]
    public void Problems_come_first_after_a_run_that_has_some_and_the_log_otherwise()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);

            var tabs = () => WindowHelpers.Descendants<RadioButton>(drawer).Select(static tab => AutomationProperties.GetName(tab)).ToList();
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.Equal(["Patch log tab", "Problems tab", "ILVerify tab"], tabs());
            Assert.True(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);

            await RunWithAsync(rig, Clean());
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);
            SelectTab(rig.Find<RadioButton>("Problems tab"));
            await rig.SettleAsync();
            Assert.Contains("No problems. Every hook was applied.", WindowHelpers.VisibleTexts(drawer));
            Assert.Contains("Problems (0)", WindowHelpers.VisibleTexts(drawer));

            // A warning alone is listed, and does not open a drawer the user closed.
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, _) => gate.Task;
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            drawer.Close();
            gate.SetResult(new PatchRunResult(new PatchReport([], [new Diagnostic("OXP9002", Severity.Warning, "Something is off.")]), TimeSpan.FromSeconds(1)));
            await run;
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Problems, drawer.SelectedTab);
        });
    }

    [Fact]
    public void The_culprit_is_red_the_ones_it_took_along_blue_and_the_skipped_amber()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await RunWithAsync(rig, CulpritTakenAndSkipped(rig));

            var rows = RowsOf(ProblemList(rig));
            Assert.Equal(["OnPlayerHurt", "OnPlayerKilled", "OnPlayerInit", DiagnosticCodes.OriginalMayBeStale], rows.Select(static row => AutomationProperties.GetName(row)));
            Assert.Equal(
                new[] { "Brush.Danger", "Brush.Info", "Brush.Warning", "Brush.Warning" }.Select(rig.Window.FindResource),
                rows.Select(static row => (object)GlyphOf(row).Foreground));
            Assert.EndsWith("This hook could not be verified.", WindowHelpers.VisibleTexts(rows[1]).Single(static text => text.StartsWith("Not applied", StringComparison.Ordinal)), StringComparison.Ordinal);

            // The strip says what the run came to once: the band does not repeat it.
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Single(WindowHelpers.VisibleTexts(DrawerOf(rig)), static text => text.StartsWith("Verify done, nothing written", StringComparison.Ordinal));
            rows = RowsOf(ProblemList(rig));

            // The warning is about no hook: it has no button.
            Assert.DoesNotContain(WindowHelpers.Descendants<Button>(rows[3]), static button => button.IsVisible);
        });
    }

    [Fact]
    public void The_button_of_a_problem_opens_the_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await RunWithAsync(rig, CulpritTakenAndSkipped(rig));
            Assert.Empty(rig.ViewModel.Tabs);

            var fix = rig.Find<Button>("Fix in editor: OnPlayerHurt");
            Assert.Equal("Fix in editor", fix.Content);
            WindowHelpers.Click(fix);
            await rig.SettleAsync();
            Assert.Equal("OnPlayerHurt", rig.ViewModel.SelectedTab!.Title);

            WindowHelpers.Click(rig.Find<Button>("Open hook: OnPlayerKilled"));
            await rig.SettleAsync();
            Assert.Equal("OnPlayerKilled", rig.ViewModel.SelectedTab!.Title);
            Assert.True(DrawerOf(rig).IsOpen);
        });
    }

    [Fact]
    public void The_ILVerify_tab_lists_what_a_run_rejected()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var result = CulpritTakenAndSkipped(rig);
            await RunWithAsync(rig, result);
            SelectTab(rig.Find<RadioButton>("ILVerify tab"));
            await rig.SettleAsync();

            var box = VerifierBox(rig);
            Assert.True(box.IsVisible);
            Assert.True(box.IsReadOnly);
            Assert.Equal(TextWrapping.Wrap, box.TextWrapping);
            Assert.Equal(
                $"OnPlayerHurt: {result.Report.Hooks[2].Reason}\n\nEvery other changed method: 0 errors\n\nA method with an error is put back to its original code, so nothing broken is written.",
                box.Text);
        });
    }

    [Fact]
    public void The_ILVerify_tab_says_when_it_did_not_run()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            Assert.True(rig.ViewModel.ApplyEdit("Do not verify", static project => project with { VerifyWhenPatching = false }));
            await RunWithAsync(rig, Clean());
            SelectTab(rig.Find<RadioButton>("ILVerify tab"));
            await rig.SettleAsync();
            Assert.Equal("ILVerify was off for this patch. Turn it on in Project settings, or press Verify.", VerifierBox(rig).Text);
        });
    }

    [Fact]
    public void The_progress_bar_is_green_when_the_run_is_done()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            ShowDrawer(rig);
            await rig.SettleAsync();
            var running = rig.Find<ProgressBar>("Patch progress");
            var done = rig.Find<ProgressBar>("Patch finished");
            Assert.False(running.IsVisible);
            Assert.False(done.IsVisible);

            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, ct) => gate.Task.WaitAsync(ct);
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(running.IsVisible);
            Assert.False(done.IsVisible);

            gate.SetResult(TwoFailuresAndThreeDiagnostics(rig));
            await run;
            await rig.SettleAsync();
            Assert.False(running.IsVisible);
            Assert.True(done.IsVisible);
            Assert.Equal(done.Maximum, done.Value);
            Assert.False(done.IsIndeterminate);
            Assert.Same(rig.Window.FindResource("Brush.Success"), done.Foreground);

            // The theme's indicator is drawn in that colour, over the whole width.
            var indicator = WindowHelpers.Descendants<System.Windows.Shapes.Rectangle>(done).Single(static part => part.Name == "Indicator");
            Assert.Same(rig.Window.FindResource("Brush.Success"), indicator.Fill);
            Assert.Equal(done.ActualWidth, indicator.ActualWidth, 2.0);

            // Stale results are still of a finished run; a cancelled one is not done.
            Assert.True(rig.ViewModel.ApplyEdit("Rename", static project => project with { Name = "Edited" }));
            await rig.SettleAsync();
            Assert.True(done.IsVisible);
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.False(done.IsVisible);
        });
    }

    [Fact]
    public void A_long_reason_is_wrapped_to_a_few_lines_and_has_the_full_text_as_its_tooltip()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));

            var list = ProblemList(rig);
            var reason = WindowHelpers.Descendants<TextBlock>(RowsOf(list)[0]).Single(block => block.Text == LongReason);
            Assert.Equal(TextWrapping.Wrap, reason.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, reason.TextTrimming);
            Assert.InRange(reason.MaxHeight / reason.LineHeight, 2, 4);

            // Wrapped (more than one line) and cut at its last line, not as tall as the whole text would be.
            Assert.True(reason.ActualHeight > reason.LineHeight * 1.5, $"The reason is {reason.ActualHeight} high: it is not wrapped.");
            Assert.True(reason.ActualHeight <= reason.MaxHeight + 1, $"The reason is {reason.ActualHeight} high: it is not cut.");

            // The full text is the tooltip, in a box that wraps (a plain string tooltip does not wrap and runs off the screen).
            var tip = Assert.IsType<TextBlock>(reason.ToolTip);
            Assert.Equal(LongReason, tip.Text);
            Assert.Equal(TextWrapping.Wrap, tip.TextWrapping);
            Assert.True(tip.MaxWidth is > 200 and < 900);

            // No horizontal scroll bar at 1280x800.
            var viewer = WindowHelpers.Descendants<ScrollViewer>(list).First();
            Assert.Equal(0, viewer.ScrollableWidth);
            Assert.NotEqual(Visibility.Visible, viewer.ComputedHorizontalScrollBarVisibility);
        });
    }

    [Fact]
    public void Double_clicking_a_problem_opens_its_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));
            Assert.Empty(rig.ViewModel.Tabs);

            // Double click: the hook's tab opens and comes to the front.
            var rows = RowsOf(ProblemList(rig));
            DoubleClick(rows[1]);
            await rig.SettleAsync();
            Assert.Equal("OnPlayerInit", Assert.Single(rig.ViewModel.Tabs).Title);
            Assert.Equal("OnPlayerInit", rig.ViewModel.SelectedTab!.Title);
            Assert.Single(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Window));

            // Enter does the same for the focused row, and brings a tab that is open to the front.
            Assert.True(KeyInput.Press(rows[0], Key.Enter));
            await rig.SettleAsync();
            Assert.Equal(["OnPlayerInit", "OnPlayerHurt"], rig.ViewModel.Tabs.Select(static tab => tab.Title));
            Assert.Equal("OnPlayerHurt", rig.ViewModel.SelectedTab!.Title);
            DoubleClick(rows[1]);
            Assert.Equal("OnPlayerInit", rig.ViewModel.SelectedTab!.Title);
            Assert.Equal(2, rig.ViewModel.Tabs.Count);

            // The drawer stays open: the user is working through the failures.
            Assert.True(DrawerOf(rig).IsOpen);
        });
    }

    [Fact]
    public void A_problem_that_is_about_no_hook_opens_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await RunWithAsync(rig, CulpritTakenAndSkipped(rig));

            var row = RowsOf(ProblemList(rig))[^1];
            DoubleClick(row);
            _ = KeyInput.Press(row, Key.Enter);
            await rig.SettleAsync();
            Assert.Empty(rig.ViewModel.Tabs);
        });
    }

    [Fact]
    public void The_progress_bar_shows_only_while_the_run_goes_and_the_summary_follows_the_run()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);

            // The controls of a closed drawer are not built yet: open it, before there is a run.
            ShowDrawer(rig);
            await rig.SettleAsync();
            var bar = rig.Find<ProgressBar>("Patch progress");

            // The bar keeps the theme's own style (a style of its own without BasedOn would drop to the light default look): it has the very template of the status bar's busy bar, and no style of its own.
            var working = rig.Find<ProgressBar>("Working");
            Assert.Same(working.Template, bar.Template);
            Assert.Same(working.Style, bar.Style);
            Assert.Equal(DependencyProperty.UnsetValue, bar.ReadLocalValue(FrameworkElement.StyleProperty));
            var cancel = rig.Find<Button>("Cancel the patch run");
            Assert.False(bar.IsVisible);
            Assert.False(cancel.IsVisible);

            // Running: the stage and the step, a progress bar that follows them, and a way to stop.
            IProgress<PatchProgress>? report = null;
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, progress, ct) =>
            {
                report = progress;

                return gate.Task.WaitAsync(ct);
            };
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(bar.IsVisible);
            Assert.True(cancel.IsVisible);
            Assert.True(bar.IsIndeterminate);
            Assert.Equal("Starting...", SummaryOf(drawer).Text);

            report!.Report(new PatchProgress("Applying hooks", 12, 54));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.ProgressDone == 12);
            await rig.SettleAsync();
            Assert.Equal("Patch running: Applying hooks (12 of 54)", SummaryOf(drawer).Text);
            Assert.False(bar.IsIndeterminate);
            Assert.Equal(54, bar.Maximum);
            Assert.Equal(12, bar.Value);

            // Done: the bar and the Cancel button go, the summary is the result.
            gate.SetResult(TwoFailuresAndThreeDiagnostics(rig));
            await run;
            await rig.SettleAsync();
            Assert.False(bar.IsVisible);
            Assert.False(cancel.IsVisible);
            Assert.Equal("Patch done: 1 failed, 1 skipped", SummaryOf(drawer).Text);

            // An edit after the run: the results are still there and say they are out of date.
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            await rig.SettleAsync();
            Assert.Equal(PatchRunState.Stale, rig.ViewModel.PatchRun.State);
            Assert.Contains("out of date", SummaryOf(drawer).Text, StringComparison.Ordinal);
            Assert.Equal(2, RowsOf(ProblemList(rig)).Count);

            // Cancel button: the run ends as cancelled and says so.
            gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, ct) => gate.Task.WaitAsync(ct);
            run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(bar.IsVisible);
            WindowHelpers.Click(cancel);
            await run;
            await rig.SettleAsync();
            Assert.Equal(PatchRunState.Cancelled, rig.ViewModel.PatchRun.State);
            Assert.Equal("Cancelled.", SummaryOf(drawer).Text);
            Assert.False(bar.IsVisible);
            Assert.False(cancel.IsVisible);

            // An error of the run: its message.
            rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Equal("Patch failed.", SummaryOf(drawer).Text);
            Assert.Contains("The engine broke.", WindowHelpers.VisibleTexts(drawer));

            // A warning alone, then a problem of no hook, and the empty list says what happened.
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([], [new Diagnostic("OXP9001", Severity.Warning, "One thing.")]), TimeSpan.FromMilliseconds(40)));
            Assert.Equal("Patch done: 1 warning", SummaryOf(drawer).Text);
            await RunWithAsync(rig, new PatchRunResult(new PatchReport([], []) { OtherProblems = 1 }, TimeSpan.FromSeconds(75)));
            Assert.Equal("Patch done: 1 problem", SummaryOf(drawer).Text);
            await RunWithAsync(rig, Clean());
            Assert.Equal("Patch done: no problems", SummaryOf(drawer).Text);
            SelectTab(rig.Find<RadioButton>("Problems tab"));
            await rig.SettleAsync();
            Assert.Contains("No problems. Every hook was applied.", WindowHelpers.VisibleTexts(drawer));
        });
    }

    [Fact]
    public void Copy_puts_the_selected_row_on_the_clipboard()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var drawer = DrawerOf(rig);
            var copied = new List<string>();
            drawer.SetClipboardText = copied.Add;
            await RunWithAsync(rig, TwoFailuresAndThreeDiagnostics(rig));

            var list = ProblemList(rig);
            Assert.False(ApplicationCommands.Copy.CanExecute(null, list));
            list.SelectedIndex = 0;
            Assert.True(ApplicationCommands.Copy.CanExecute(null, list));
            ApplicationCommands.Copy.Execute(null, list);
            Assert.Equal($"OnPlayerHurt\t{LongReason}", Assert.Single(copied));
        });
    }

    [Fact]
    public void Every_interactive_element_of_the_drawer_has_an_automation_name()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, ct) => gate.Task.WaitAsync(ct);
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            gate.SetResult(TwoFailuresAndThreeDiagnostics(rig));
            await run;
            await rig.SettleAsync();

            // The parts of the theme's text box template (its clear button) are not elements of the drawer.
            var interactive = WindowHelpers.Descendants<Control>(DrawerOf(rig))
                .Where(static control => control is Button or RadioButton or ListBox or ListBoxItem or ProgressBar or GridSplitter or ToggleButton or TextBox or MenuItem)
                .Where(static control => control.TemplatedParent is not TextBox)
                .Append(ChipOf(rig))
                .Append(rig.Find<GridSplitter>("Resize the patch results"))
                .ToList();
            var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
            foreach (var expected in new[]
            {
                "Patch log tab", "Problems tab", "ILVerify tab", "Close the patch results", "Cancel the patch run", "Patch progress", "Patch finished", "Problems list", "OnPlayerHurt", "OnPlayerInit",
                "Fix in editor: OnPlayerHurt", "Open hook: OnPlayerInit", "1 failed", "Resize the patch results",
            })
            {
                Assert.Contains(expected, names);
            }

            Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} has no automation name."));

        });
    }

    [Fact]
    public void The_failed_hook_row_of_the_hook_list_shows_the_Failed_marker_after_a_run_started_in_the_window()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            static bool HasFailedMarker(ListBoxItem row) => WindowHelpers.Descendants<TextBlock>(row).Any(block => block.IsVisible && AutomationProperties.GetName(block) == "Failed in the last patch run");
            ListBoxItem RowOf(string name) => (ListBoxItem)rig.Find<ListBox>("Hook list").ItemContainerGenerator.ContainerFromItem(rig.ViewModel.HookList.Items.Single(row => row.Name == name));

            Assert.False(HasFailedMarker(RowOf("OnPlayerHurt")));

            // The Patch button, the fake runner, and no call to SetFailedHooks from the test: the shell does it.
            rig.Runner.Result = TwoFailuresAndThreeDiagnostics(rig);
            WindowHelpers.Click(rig.Find<Button>("Patch"));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.State == PatchRunState.Completed);
            await rig.SettleAsync();
            Assert.True(HasFailedMarker(RowOf("OnPlayerHurt")));
            Assert.True(HasFailedMarker(RowOf("OnPlayerInit")));
            Assert.False(HasFailedMarker(RowOf("OnEntitySpawned")));

            // The Failed-only filter shows exactly those two.
            rig.Find<CheckBox>("Show only failed hooks").IsChecked = true;
            await rig.SettleAsync();
            Assert.Equal(["OnPlayerHurt", "OnPlayerInit"], rig.Find<ListBox>("Hook list").Items.Cast<HookListItemViewModel>().Select(static row => row.Name));

            // A new run clears them as it starts.
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, _, ct) => gate.Task.WaitAsync(ct);
            WindowHelpers.Click(rig.Find<Button>("Patch"));
            await rig.SettleAsync();
            Assert.Empty(rig.Find<ListBox>("Hook list").Items);
            gate.SetResult(Clean());
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.State == PatchRunState.Completed);
            await rig.SettleAsync();
            Assert.Empty(rig.Find<ListBox>("Hook list").Items);
            rig.Find<CheckBox>("Show only failed hooks").IsChecked = false;
            await rig.SettleAsync();
            Assert.False(HasFailedMarker(RowOf("OnPlayerHurt")));
        });
    }

    /// <summary>
    /// Puts the drawer of <paramref name="rig"/> through every state it has (empty, running with and without a step count, done with failures and diagnostics, stale, an error, cancelled, a clean run),
    /// every tab, a selection, the Copy command and the keys, so that a binding that does not resolve shows up in a <see cref="BindingErrorListener"/> that was attached before the window was made.
    /// </summary>
    internal static async Task ExerciseDrawerAsync(EditorRig rig)
    {
        var drawer = DrawerOf(rig);

        // Empty (or with the last results), every tab.
        ShowDrawer(rig);
        await rig.SettleAsync();
        Assert.True(drawer.IsVisible);
        Assert.Equal(rig.ViewModel.PatchRun.State == PatchRunState.None, WindowHelpers.VisibleTexts(drawer).Contains("Nothing has run yet."));
        SelectTab(rig.Find<RadioButton>("ILVerify tab"));
        await rig.SettleAsync();
        SelectTab(rig.Find<RadioButton>("Patch log tab"));
        await rig.SettleAsync();
        SelectTab(rig.Find<RadioButton>("Problems tab"));

        // Running: before the first report and with one.
        IProgress<PatchProgress>? report = null;
        var gate = new TaskCompletionSource<PatchRunResult>();
        rig.Runner.OnRun = (_, progress, ct) =>
        {
            report = progress;

            return gate.Task.WaitAsync(ct);
        };
        var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
        await rig.SettleAsync();
        Assert.True(rig.Find<ProgressBar>("Patch progress").IsVisible);
        report!.Report(new PatchProgress("Applying hooks", 3, 9));
        await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.ProgressDone == 3);
        await rig.SettleAsync();
        Assert.Contains("Patch running: Applying hooks (3 of 9)", WindowHelpers.VisibleTexts(drawer));

        // Done with two hooks not applied: the rows, a selection, Copy, the keys, and the ILVerify text.
        gate.SetResult(TwoFailuresAndThreeDiagnostics(rig));
        await run;
        await rig.SettleAsync();
        Assert.Equal(2, RowsOf(ProblemList(rig)).Count);
        Assert.Contains(LongReason, WindowHelpers.VisibleTexts(drawer));
        drawer.SetClipboardText = static _ => { };
        ProblemList(rig).SelectedIndex = 1;
        ApplicationCommands.Copy.Execute(null, ProblemList(rig));
        DoubleClick(RowsOf(ProblemList(rig))[0]);
        await rig.SettleAsync();
        Assert.Equal("OnPlayerHurt", rig.ViewModel.SelectedTab!.Title);
        SelectTab(rig.Find<RadioButton>("ILVerify tab"));
        await rig.SettleAsync();
        SelectTab(rig.Find<RadioButton>("Problems tab"));
        await rig.SettleAsync();

        // Stale: an edit after the run.
        Assert.True(rig.ViewModel.ApplyEdit("Rename for the drawer", project => project with { Name = "Edited for the drawer" }));
        await rig.SettleAsync();
        Assert.Contains("out of date", SummaryOf(drawer).Text, StringComparison.Ordinal);
        rig.ViewModel.UndoCommand.Execute(null);

        // An error, a cancel, a clean run, and the drawer closed and opened again in between.
        rig.Runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
        await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
        await rig.SettleAsync();
        Assert.Contains("Patch failed.", WindowHelpers.VisibleTexts(drawer));
        Assert.Contains("The engine broke.", WindowHelpers.VisibleTexts(drawer));
        drawer.Close();
        await rig.SettleAsync();
        gate = new TaskCompletionSource<PatchRunResult>();
        rig.Runner.OnRun = (_, _, ct) => gate.Task.WaitAsync(ct);
        run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
        await rig.SettleAsync();
        rig.ViewModel.PatchRun.CancelCommand.Execute(null);
        await run;
        await rig.SettleAsync();
        Assert.Contains("Cancelled.", WindowHelpers.VisibleTexts(drawer));
        await RunWithAsync(rig, Clean());
        Assert.Contains("Patch done: no problems", WindowHelpers.VisibleTexts(drawer));
        _ = KeyInput.Press(rig.Find<ListBox>("Hook list"), Key.Escape);
        await rig.SettleAsync();
        Assert.False(drawer.IsVisible);
        rig.Runner.OnRun = null;
    }
}
