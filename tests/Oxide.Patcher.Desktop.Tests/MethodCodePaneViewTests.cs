using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Converters;
using Oxide.Patcher.Desktop.Models;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The pane beside a hook editor: the decompiled code and the original IL of the hook's method, on its own and in the editor shell.
/// </summary>
public class MethodCodePaneViewTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _spawned = "OnEntitySpawned";

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static void SetIndex(EditorRig rig, string name, int index, IndexBase indexBase = IndexBase.Original) =>
        Assert.True(rig.ViewModel.ApplyEdit("Set the index", project => HookEdits.UpdateSimple(project, IdOf(rig, name), hook => hook with { InjectionIndex = index, IndexBase = indexBase })));

    private static bool IsShown(UIElement element) => element.IsVisible;

    private static IEnumerable<string> Texts(DependencyObject root) => WindowHelpers.VisibleTexts(root);

    private static CodeView CodeOf(DependencyObject root) => WindowHelpers.Descendants<CodeView>(root).Single();

    private static ListBox RowsOf(DependencyObject root) => WindowHelpers.Descendants<ListBox>(root).Single(static list => AutomationProperties.GetName(list) == "Original IL instructions");

    private static T Named<T>(DependencyObject root, string name)
        where T : DependencyObject =>
        WindowHelpers.Descendants<T>(root).Single(element => AutomationProperties.GetName(element) == name);

    /// <summary>
    /// The indexes of the rows on the screen that have the tint of the selected statement.
    /// </summary>
    private static List<int> TintedRows(ListBox rows)
    {
        var tint = ((SolidColorBrush)rows.FindResource("Brush.InfoSoft")).Color;

        return
        [
            .. WindowHelpers.Descendants<ListBoxItem>(rows)
                .Where(item => WindowHelpers.Descendants<Border>(item).Any(border => border.Background is SolidColorBrush brush && brush.Color == tint))
                .Select(static item => ((ListedInstructionRow)item.DataContext).Index)
                .Order(),
        ];
    }

    private static bool IsRowOnScreen(ListBox rows, int index) =>
        rows.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem item
        && item.TransformToAncestor(rows).TransformBounds(new Rect(item.RenderSize)) is var bounds && bounds.Top >= -0.5 && bounds.Bottom <= rows.ActualHeight + 0.5;

    private static async Task ReadyAsync(MethodCodeViewModel pane) =>
        await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready });

    private static async Task<MethodCodeViewModel> OpenAsync(EditorRig rig, string name)
    {
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
        var pane = ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).OriginalCode!;
        await ReadyAsync(pane);
        await rig.SettleAsync();

        return pane;
    }

    /// <summary>
    /// The pane in a window of its own, over the hook <c>OnPlayerHurt</c>, loaded.
    /// </summary>
    private static async Task<ViewHost<MethodCodePaneView>> ShowReadyAsync(MethodCodeViewModel pane, double width = 900, double height = 600)
    {
        var host = await ViewHost<MethodCodePaneView>.ShowAsync(new MethodCodePaneView(), pane, width, height);
        pane.LoadCommand.Execute(null);
        await ReadyAsync(pane);
        await host.SettleAsync();

        return host;
    }

    // ------------------------------------------------------------------------------------------------------------------------ the panes

    [Fact]
    public void Both_shows_code_and_IL_and_the_toggle_hides_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);
            var code = CodeOf(host.View);
            var rows = RowsOf(host.View);
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(host.View).TransformBounds(new Rect(element.RenderSize));

            // Side by side, about half each.
            Assert.True(host.Find<RadioButton>("Show code and IL").IsChecked);
            Assert.True(IsShown(code));
            Assert.True(IsShown(rows));
            Assert.Equal(pane.Text, code.Text);
            Assert.Equal(60, rows.Items.Count);
            Assert.True(Bounds(code).Right <= Bounds(rows).Left + 1);
            Assert.InRange(Bounds(code).Width, 400, 500);

            // Told to stack them: the code above the IL, both over the whole width.
            host.View.Stacked = true;
            host.Window.Width = 420;
            await host.SettleAsync();
            Assert.True(Bounds(code).Bottom <= Bounds(rows).Top + 1);
            Assert.True(Bounds(code).Width > 380);
            Assert.True(Bounds(rows).Width > 380);
            Assert.True(Bounds(code).Height > 150);

            // One of them gets all the room.
            host.Find<RadioButton>("Show code").IsChecked = true;
            await host.SettleAsync();
            Assert.Equal(CodePaneMode.Code, pane.Mode);
            Assert.True(IsShown(code));
            Assert.False(IsShown(rows));
            Assert.True(Bounds(code).Height > 400);

            host.Find<RadioButton>("Show IL").IsChecked = true;
            await host.SettleAsync();
            Assert.Equal(CodePaneMode.Il, pane.Mode);
            Assert.False(IsShown(code));
            Assert.True(IsShown(rows));
            Assert.True(Bounds(rows).Height > 350);

            // The view-model decides too.
            pane.Mode = CodePaneMode.Both;
            await host.SettleAsync();
            Assert.True(host.Find<RadioButton>("Show code and IL").IsChecked);
            Assert.False(host.Find<RadioButton>("Show IL").IsChecked);
            Assert.True(IsShown(code) && IsShown(rows));
        });
    }

    [Fact]
    public void Selecting_a_code_line_highlights_the_IL_rows_and_back()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(200);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);
            var code = CodeOf(host.View);
            var rows = RowsOf(host.View);

            // A click on a line: its rows are tinted and scrolled to.
            code.ScrollToLine(FakeGameCode.LineOf(120));
            await host.SettleAsync();
            CodeViewMouse.Click(code, FakeGameCode.LineOf(120));
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(120), pane.SelectedLine);
            Assert.Equal([120, 121, 122, 123], TintedRows(rows));
            Assert.True(IsRowOnScreen(rows, 120));

            // The rows next to it: the line of the statement is selected and tinted, and the row that was picked stays the selection.
            rows.SelectedItem = pane.Il.Rows[126];
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(126), code.SelectedLine);
            Assert.Equal((FakeGameCode.LineOf(126), FakeGameCode.LineOf(126)), code.HighlightedLines);
            Assert.Equal([124, 125, 126, 127], TintedRows(rows));
            Assert.Same(pane.Il.Rows[126], rows.SelectedItem);

            // The arrow keys in the code do what a click does; the same row can then be picked again.
            var area = WindowHelpers.Descendants<TextArea>(code).Single();
            Assert.True(area.Focus());
            _ = KeyInput.Press(area, Key.Down);
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(128), pane.SelectedLine);
            Assert.Equal([128, 129, 130, 131], TintedRows(rows));
            Assert.Null(rows.SelectedItem);
            rows.SelectedItem = pane.Il.Rows[126];
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(126), code.SelectedLine);

            // Several rows are a selection to copy, not a question about a statement.
            rows.SelectedItems.Add(pane.Il.Rows[140]);
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(126), code.SelectedLine);

            // A line far away is brought into view from the IL.
            pane.Il.GoToCommand.Execute(8);
            await host.SettleAsync();
            rows.SelectedItem = pane.Il.Rows[8];
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(code, FakeGameCode.LineOf(8)));
        });
    }

    [Fact]
    public void A_row_whose_statement_shares_its_line_keeps_that_statement()
    {
        StaRunner.RunAsync(async () =>
        {
            // Two statements on line 3, like the parts of a loop header: the line alone stands for the first.
            using var assemblies = new ListingGameAssemblies(8);
            var offsets = assemblies.Offsets;
            var method = new DecompiledMethod("void Hurt()\n{\n\tfor (A(); B(); )\n}", [new StatementSpan(3, 3, 0, offsets[4], 0, 4, 0), new StatementSpan(3, 3, offsets[4], assemblies.CodeSize, 4, 8, 4)], [], offsets, assemblies.CodeSize);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, new FakeGameCode { Result = new DecompileResult(DecompileOutcome.Ok, null, method) }, assemblies);
            using var host = await ShowReadyAsync(pane);

            RowsOf(host.View).SelectedItem = pane.Il.Rows[6];
            await host.SettleAsync();

            Assert.Equal(3, CodeOf(host.View).SelectedLine);
            Assert.Equal((4, 7), pane.HighlightedIlIndexes);
            Assert.Equal([4, 5, 6, 7], TintedRows(RowsOf(host.View)));
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the injection point

    [Fact]
    public void The_injection_line_and_note_are_shown_for_an_Original_index_and_the_Modified_note_is_shown_otherwise()
    {
        StaRunner.RunAsync(async () =>
        {
            // Two hooks on one method; the Modify hook runs first and changes the body, so an index of the other that counts modified instructions has no place.
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod, assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, "OnPlayerInitDone"), rig.Session, FakeGameCode.For(assemblies), assemblies);
            SetIndex(rig, "OnPlayerInitDone", 12);
            using var host = await ShowReadyAsync(pane);
            var code = CodeOf(host.View);
            var note = host.Find<TextBlock>("Injection note");
            Assert.Equal(FakeGameCode.LineOf(12), code.InjectionLine);
            Assert.False(IsShown(note));

            // In the middle of a statement: the line and what is special about it.
            SetIndex(rig, "OnPlayerInitDone", 14);
            await host.SettleAsync();
            Assert.Equal(FakeGameCode.LineOf(14), code.InjectionLine);
            Assert.True(IsShown(note));
            Assert.Equal(pane.InjectionNote, note.Text);

            // No place: no line, and the reason once, although the IL viewer has the same one.
            SetIndex(rig, "OnPlayerInitDone", 14, IndexBase.Modified);
            await host.SettleAsync();
            Assert.Null(code.InjectionLine);
            Assert.NotNull(pane.InjectionNote);
            Assert.Equal(pane.InjectionNote, pane.Il.Message);
            Assert.Single(Texts(host.View), text => text == pane.InjectionNote);
            host.Find<RadioButton>("Show IL").IsChecked = true;
            await host.SettleAsync();
            Assert.Single(Texts(host.View), text => text == pane.InjectionNote);
        });
    }

    [Fact]
    public void Other_hooks_are_marked_beside_their_line_and_those_without_one_are_listed()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod, assemblies: assemblies);
            SetIndex(rig, "OnPlayerInitDone", 9);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _init), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);

            var marker = Assert.Single(CodeOf(host.View).Markers!);
            Assert.Equal(FakeGameCode.LineOf(9), marker.Line);
            Assert.StartsWith("OnPlayerInitDone", marker.Text, StringComparison.Ordinal);
            Assert.Contains(pane.Markers[0].Placement.Reason!, marker.Text, StringComparison.Ordinal);
            Assert.False(marker.IsError);
            Assert.False(IsShown(host.Find<TextBlock>("Hooks that are not marked")));

            SetIndex(rig, "OnPlayerInitDone", 500);
            await host.SettleAsync();
            Assert.Empty(CodeOf(host.View).Markers!);
            Assert.True(IsShown(host.Find<TextBlock>("Hooks that are not marked")));
            Assert.Equal(pane.MarkersNote, host.Find<TextBlock>("Hooks that are not marked").Text);
        });
    }

    [Fact]
    public void A_flagged_hook_is_marked_as_an_error_and_a_switched_off_one_says_so()
    {
        static HookMarker Marker(bool flagged, bool disabled, string? reason = null) =>
            new(new HookId("id"), "OnThing", 3, new HookPlacement(PlacementState.Placed, 0, 0, 3, AnchorKind.Boundary, reason)) { IsFlagged = flagged, IsDisabled = disabled };

        var items = Assert.IsType<HookMarkerItem[]>(new HookMarkerItemsConverter().Convert(
            ImmutableArray.Create(Marker(false, false), Marker(true, false), Marker(false, true, "A note.")), typeof(object), null, CultureInfo.InvariantCulture));

        Assert.Equal([false, true, false], items.Select(static item => item.IsError));
        Assert.Equal(["OnThing", "OnThing (flagged: not patched)", "OnThing (switched off): A note."], items.Select(static item => item.Text));
    }

    [Fact]
    public void The_injection_line_is_brought_into_view_when_the_code_loads_and_when_it_moves_and_the_scroll_is_the_users_otherwise()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(800);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            SetIndex(rig, _hurt, 600);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);
            var code = CodeOf(host.View);
            Assert.True(CodeViewMouse.IsOnScreen(code, FakeGameCode.LineOf(600)));

            // The user looks elsewhere: an edit that does not move the injection point leaves the code where it is, and so does another mode.
            code.ScrollToLine(5);
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(code, 5));
            Assert.True(rig.ViewModel.ApplyEdit("Describe", project => HookEdits.UpdateSimple(project, IdOf(rig, _hurt), static hook => hook with { Description = "d" })));
            pane.Mode = CodePaneMode.Il;
            await host.SettleAsync();
            pane.Mode = CodePaneMode.Both;
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(code, 5));

            // It moves: into view, also with a line selected.
            CodeViewMouse.Click(code, 5);
            SetIndex(rig, _hurt, 400);
            await host.SettleAsync();
            Assert.Equal(5, code.SelectedLine);
            Assert.True(CodeViewMouse.IsOnScreen(code, FakeGameCode.LineOf(400)));

            // It moves while the code is hidden: it is there when the code is shown.
            pane.Mode = CodePaneMode.Il;
            await host.SettleAsync();
            SetIndex(rig, _hurt, 40);
            await host.SettleAsync();
            pane.Mode = CodePaneMode.Code;
            await host.SettleAsync();
            Assert.True(CodeViewMouse.IsOnScreen(code, FakeGameCode.LineOf(40)));
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ states

    [Fact]
    public void Each_state_shows_its_message_and_no_empty_code_view()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(40);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            var service = new FakeGameCode { Gate = new TaskCompletionSource() };
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, service, assemblies);
            using var host = await ViewHost<MethodCodePaneView>.ShowAsync(new MethodCodePaneView(), pane);
            var code = CodeOf(host.View);
            var message = host.Find<TextBlock>("Code message");
            Color Theme(string key) => ((SolidColorBrush)host.View.FindResource(key)).Color;

            pane.LoadCommand.Execute(null);
            await host.SettleAsync();
            Assert.Equal(CodeViewState.Loading, pane.State);
            Assert.Contains("Decompiling the method…", Texts(host.View));
            Assert.True(IsShown(host.Find<ProgressBar>("Decompiling the method")));
            Assert.False(IsShown(code));
            Assert.False(IsShown(message));

            service.Gate.SetResult();
            service.Gate = null;
            foreach (var (outcome, state, brush) in new[]
            {
                (DecompileOutcome.MethodNotFound, CodeViewState.MethodNotFound, "Brush.Warning"),
                (DecompileOutcome.NoBody, CodeViewState.NoBody, "Brush.TextMuted"),
                (DecompileOutcome.Failed, CodeViewState.Failed, "Brush.Danger"),
            })
            {
                service.Result = new DecompileResult(outcome, "What happened: " + outcome, null);
                await pane.LoadCommand.ExecuteAsync(null);
                await host.SettleAsync();
                Assert.Equal(state, pane.State);
                Assert.False(IsShown(code));
                Assert.False(IsShown(host.Find<ProgressBar>("Decompiling the method")));
                Assert.True(IsShown(message));
                Assert.Equal("What happened: " + outcome, message.Text);
                Assert.Equal(Theme(brush), ((SolidColorBrush)message.Foreground).Color);

                // The IL is there all the same.
                Assert.True(IsShown(RowsOf(host.View)));
            }

            // Reload reads the files of the game again.
            service.Result = FakeGameCode.For(assemblies).Result;
            WindowHelpers.Click(host.Find<Button>("Reload original code"));
            await ReadyAsync(pane);
            await host.SettleAsync();
            Assert.Equal(1, service.Invalidations);
            Assert.True(IsShown(code));
            Assert.False(IsShown(message));
            Assert.Equal(pane.Text, code.Text);

            // Code that does not map to the instructions says so above the text.
            service.Result = new DecompileResult(DecompileOutcome.Ok, null, new DecompiledMethod("yield return 1;", noMapReason: "Nothing maps."));
            await pane.LoadCommand.ExecuteAsync(null);
            await host.SettleAsync();
            Assert.True(IsShown(code));
            Assert.Contains("Nothing maps.", Texts(host.View));

            Assert.True(rig.ViewModel.ApplyEdit("Clear the folder", static project => project with { TargetDirectory = string.Empty }));
            await StaRunner.WaitUntilAsync(() => pane.State == CodeViewState.GameFolderNotSet);
            await host.SettleAsync();
            // Both halves lack it for the same reason, which is said once.
            Assert.False(IsShown(code));
            Assert.False(IsShown(message));
            Assert.False(IsShown(RowsOf(host.View)));
            var shared = host.Find<TextBlock>("Why there is no code and no IL");
            Assert.True(IsShown(shared));
            Assert.Equal(pane.SharedMessage, shared.Text);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ in the editor

    [Fact]
    public void The_mode_is_kept_per_editor()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(400);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            SetIndex(rig, _hurt, 300);
            SetIndex(rig, _spawned, 300);

            MethodCodePaneView View() => WindowHelpers.Descendants<MethodCodePaneView>(rig.Window).Single();
            var first = await OpenAsync(rig, _hurt);
            rig.Find<RadioButton>("Show IL").IsChecked = true;
            await rig.SettleAsync();

            // A tab of the same kind gets the very same view, one of another kind a new one: both start with both panes.
            foreach (var name in new[] { _spawned, _init })
            {
                _ = await OpenAsync(rig, name);
                Assert.True(rig.Find<RadioButton>("Show code and IL").IsChecked);
                Assert.True(IsShown(CodeOf(View())));
                Assert.True(IsShown(RowsOf(View())));

                _ = await OpenAsync(rig, _hurt);
                Assert.Equal(CodePaneMode.Il, first.Mode);
                Assert.True(rig.Find<RadioButton>("Show IL").IsChecked);
                Assert.False(IsShown(CodeOf(View())));
                Assert.True(IsShown(RowsOf(View())));
            }
        });
    }

    [Fact]
    public void A_tab_of_the_same_kind_shows_its_own_place_in_the_code()
    {
        StaRunner.RunAsync(async () =>
        {
            // The view is the same one for both tabs, and so are the text and the injection line: nothing changes but the editor.
            using var assemblies = new ListingGameAssemblies(400);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            SetIndex(rig, _hurt, 300);
            SetIndex(rig, _spawned, 300);
            _ = await OpenAsync(rig, _spawned);
            _ = await OpenAsync(rig, _hurt);
            var code = CodeOf(rig.Window);
            var rows = RowsOf(rig.Window);
            code.ScrollToLine(4);
            rows.ScrollIntoView(rows.Items[0]);
            await rig.SettleAsync();
            CodeViewMouse.Click(code, 4);
            await rig.SettleAsync();

            _ = await OpenAsync(rig, _spawned);
            Assert.Same(code, CodeOf(rig.Window));
            // Its hook's own line is the selected one.
            Assert.Equal(FakeGameCode.LineOf(300), code.SelectedLine);
            Assert.True(CodeViewMouse.IsOnScreen(code, FakeGameCode.LineOf(300)));
            Assert.True(IsRowOnScreen(rows, 300));

            // Back: the line the user had selected, and its rows.
            _ = await OpenAsync(rig, _hurt);
            Assert.Equal(4, code.SelectedLine);
            Assert.True(CodeViewMouse.IsOnScreen(code, 4));
            Assert.True(IsRowOnScreen(rows, 4));
        });
    }

    [Fact]
    public void Every_kind_of_hook_has_the_pane_beside_its_editor()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            foreach (var name in new[] { _hurt, _init, "InitOxide" })
            {
                var pane = await OpenAsync(rig, name);
                var view = Assert.Single(WindowHelpers.Descendants<MethodCodePaneView>(rig.Window));
                Assert.Same(pane, view.DataContext);
                Assert.True(IsShown(CodeOf(view)));
                Assert.True(IsShown(RowsOf(view)));
                Assert.Equal(pane.InjectionLine, CodeOf(view).InjectionLine);
                Assert.NotNull(pane.InjectionLine);
            }
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ look

    [Fact]
    public void The_toggle_buttons_are_themed_not_Aero2()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(40);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);
            ControlTemplate TemplateOf(string style) =>
                (ControlTemplate)((Style)host.View.FindResource(style)).Setters.OfType<Setter>().Single(static setter => setter.Property == Control.TemplateProperty).Value;

            foreach (var name in new[] { "Show code", "Show IL", "Show code and IL" })
            {
                Assert.Same(TemplateOf("Style.RadioButton.Segment"), host.Find<RadioButton>(name).Template);
            }

            Assert.Same(host.View.FindResource("Style.Button.Icon"), host.Find<Button>("Reload original code").Style);

            // The progress bar has no style of its own, so it has the theme's.
            var progress = host.Find<ProgressBar>("Decompiling the method");
            Assert.Equal(DependencyProperty.UnsetValue, progress.ReadLocalValue(FrameworkElement.StyleProperty));
            Assert.Same(host.View.FindResource(typeof(ProgressBar)), progress.Style);

            // The one that is on stands out.
            var on = WindowHelpers.Descendants<Border>(host.Find<RadioButton>("Show code and IL")).First();
            var off = WindowHelpers.Descendants<Border>(host.Find<RadioButton>("Show code")).First();
            Assert.NotEqual(((SolidColorBrush)off.Background).Color, ((SolidColorBrush)on.Background).Color);
        });
    }

    [Fact]
    public void No_binding_errors_are_reported_in_the_code_pane()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var assemblies = new ListingGameAssemblies(200);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            SetIndex(rig, _hurt, 120);
            var pane = await OpenAsync(rig, _hurt);
            foreach (var mode in Enum.GetValues<CodePaneMode>())
            {
                pane.Mode = mode;
                await rig.SettleAsync();
            }

            pane.SelectLineCommand.Execute(FakeGameCode.LineOf(160));
            await rig.SettleAsync();
            Assert.NotEmpty(TintedRows(RowsOf(rig.Window)));
            _ = await OpenAsync(rig, _init);
            _ = await OpenAsync(rig, "InitOxide");
            _ = await OpenAsync(rig, _hurt);
            _ = await OpenAsync(rig, _spawned);
            rig.ViewModel.CloseTabCommand.Execute(rig.ViewModel.SelectedTab);
            await rig.SettleAsync();
            Assert.Empty(listener.Errors);
        });
    }

    // AvalonEdit binds some of these keys itself, and a binding it has marks the key handled even when it does nothing, as undo does in read-only text.
    [Fact]
    public void The_shortcuts_of_the_window_work_while_the_focus_is_in_the_code()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            var pane = await OpenAsync(rig, _hurt);
            var area = WindowHelpers.Descendants<TextArea>(CodeOf(rig.Window)).Single();
            int Index() => ((SimpleHook)HookEditsFind(rig, _hurt)).InjectionIndex;
            bool Press(Key key, bool control = false, bool shift = false)
            {
                area.Focus();
                Assert.Same(area, Keyboard.FocusedElement);

                return KeyInput.Press(area, key, control, shift);
            }

            // Undo and redo of an edit of the project.
            SetIndex(rig, _hurt, 20);
            await rig.SettleAsync();
            Assert.True(Press(Key.Z, control: true));
            Assert.Equal(1, Index());
            Assert.True(Press(Key.Y, control: true));
            Assert.Equal(20, Index());

            // With text selected in the code too.
            Assert.True(Press(Key.A, control: true));
            Assert.False(area.Selection.IsEmpty);
            Assert.True(Press(Key.Z, control: true));
            Assert.Equal(1, Index());
            Assert.True(Press(Key.Y, control: true));
            Assert.Equal(20, Index());
            Assert.Equal(pane.Text, CodeOf(rig.Window).Text);

            // Save.
            Assert.True(rig.Session.IsDirty);
            Assert.True(Press(Key.S, control: true));
            await StaRunner.WaitUntilAsync(() => !rig.Session.IsDirty && !rig.ViewModel.IsBusy);

            // Patch and verify.
            Assert.True(Press(Key.F5));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1 && !rig.ViewModel.PatchRun.IsRunning);
            Assert.Equal(PatchWriteMode.InPlace, rig.Runner.Requests[0].WriteMode);
            Assert.True(Press(Key.F7));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 2 && !rig.ViewModel.PatchRun.IsRunning);
            Assert.Equal(PatchWriteMode.DryRun, rig.Runner.Requests[1].WriteMode);

            // Escape closes the drawer the runs opened.
            var drawer = WindowHelpers.Descendants<PatchRunDrawer>(rig.Window).Single();
            await rig.SettleAsync();
            Assert.True(drawer.IsOpen);
            Assert.True(Press(Key.Escape));
            Assert.False(drawer.IsOpen);

            // Find goes to the search box of the hook list.
            Assert.True(Press(Key.F, control: true));
            Assert.Same(rig.Find<TextBox>("Search hooks"), Keyboard.FocusedElement);
        });
    }

    private static HookDefinition HookEditsFind(EditorRig rig, string name) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Last(hook => hook.Id == IdOf(rig, name));

    [Fact]
    public void Long_lines_wrap_from_the_start_and_the_Wrap_toggle_holds_for_every_pane_while_the_application_runs()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var pane = MethodCodeViewModel.ForHook(IdOf(rig, _hurt), rig.Session, FakeGameCode.For(assemblies), assemblies);
            using var host = await ShowReadyAsync(pane);
            try
            {
                var wrap = host.Find<ToggleButton>("Wrap long lines");
                Assert.Equal("Wrap", wrap.Content);
                Assert.True(wrap.IsVisible);
                Assert.True(wrap.IsChecked);
                Assert.True(CodeOf(host.View).WordWrap);

                wrap.IsChecked = false;
                await host.SettleAsync();
                Assert.False(CodeOf(host.View).WordWrap);

                using var other = await ShowReadyAsync(pane);
                Assert.False(other.Find<ToggleButton>("Wrap long lines").IsChecked);
                Assert.False(CodeOf(other.View).WordWrap);
                other.Find<ToggleButton>("Wrap long lines").IsChecked = true;
                await host.SettleAsync();
                Assert.True(wrap.IsChecked);
                Assert.True(CodeOf(host.View).WordWrap);

                // There is no code to wrap while the IL alone is shown.
                pane.Mode = CodePaneMode.Il;
                await host.SettleAsync();
                Assert.False(wrap.IsVisible);
            }
            finally
            {
                ViewSettings.Current.WrapCode = true;
            }
        });
    }

    [Fact]
    public void A_compiled_method_shows_its_real_code_and_the_injection_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var service = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: service);
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, _hurt));
            var pane = ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).OriginalCode!;
            await StaRunner.WaitUntilAsync(() => pane is { State: not CodeViewState.Loading, Il.State: not MethodListingState.Loading }, TimeSpan.FromSeconds(30));
            await rig.SettleAsync();

            Assert.True(pane.State == CodeViewState.Ready, pane.Message);
            var code = CodeOf(rig.Window);
            Assert.Contains("_log.Add(reason);", code.Text!, StringComparison.Ordinal);
            Assert.NotNull(code.InjectionLine);
            Assert.True(CodeViewMouse.IsOnScreen(code, code.InjectionLine.Value));
        });
    }
}
