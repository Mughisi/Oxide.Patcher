using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The layout of the tab of a hook: the code at the left and the configuration at the right, or under it in a narrow window, and the splitters between them.
/// </summary>
public class HookTabLayoutTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _spawned = "OnEntitySpawned";
    private const string _configSplitter = "Resize the configuration";
    private const string _codeSplitter = "Resize C# and IL";

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static async Task<MethodCodeViewModel> OpenAsync(EditorRig rig, string name)
    {
        rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
        var pane = ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).OriginalCode!;
        await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready });
        await rig.SettleAsync();

        return pane;
    }

    private static async Task ResizeAsync(EditorRig rig, double width, double height)
    {
        rig.Window.Width = width;
        rig.Window.Height = height;
        await rig.SettleAsync();
        await rig.SettleAsync();
    }

    private static T One<T>(DependencyObject root)
        where T : DependencyObject =>
        WindowHelpers.Descendants<T>(root).Single();

    private static T Part<T>(FrameworkElement view, string name) => Assert.IsType<T>(view.FindName(name));

    private static Rect Bounds(FrameworkElement element, Visual within) => element.TransformToAncestor(within).TransformBounds(new Rect(element.RenderSize));

    // What the user does with the pointer: press, move, release.
    private static async Task DragAsync(EditorRig rig, GridSplitter splitter, double horizontal, double vertical)
    {
        splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
        splitter.RaiseEvent(new DragDeltaEventArgs(horizontal, vertical));
        splitter.RaiseEvent(new DragCompletedEventArgs(horizontal, vertical, false));
        await rig.SettleAsync();
    }

    // The part of the room for code and IL that the code has.
    private static double CodeShare(MethodCodePaneView pane)
    {
        var code = Part<Border>(pane, "CodeHalf");
        var il = Part<Border>(pane, "IlHalf");

        return pane.Stacked ? code.ActualHeight / (code.ActualHeight + il.ActualHeight) : code.ActualWidth / (code.ActualWidth + il.ActualWidth);
    }

    // The part of the room for the two rows of a narrow tab that the code has.
    private static double CodeRowShare(HookEditorTabView view)
    {
        var code = One<MethodCodePaneView>(view).ActualHeight;
        var configuration = Part<ContentPresenter>(view, "Config").ActualHeight;

        return code / (code + configuration);
    }

    // The labels and check box texts of the configuration that are not wholly there. What is inside a box (typed or picked) is a value, which the box scrolls, not a label.
    private static List<string> CutTexts(FrameworkElement editor)
    {
        var cut = new List<string>();
        foreach (var block in Labels(editor))
        {
            // Only across: what is below is scrolled to.
            var bounds = Bounds(block, editor);
            var left = Math.Max(0, bounds.Left);
            var right = Math.Min(editor.ActualWidth, bounds.Right);
            for (DependencyObject? node = block; node is FrameworkElement element && element != editor; node = VisualTreeHelper.GetParent(node))
            {
                if (LayoutInformation.GetLayoutClip(element) is { } clip)
                {
                    var within = element.TransformToAncestor(editor).TransformBounds(clip.Bounds);
                    left = Math.Max(left, within.Left);
                    right = Math.Min(right, within.Right);
                }
            }

            var there = Math.Max(0, right - left);
            var needed = block.TextWrapping == TextWrapping.NoWrap
                ? new FormattedText(block.Text, CultureInfo.InvariantCulture, block.FlowDirection, new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize, Brushes.Black, 1.0).Width
                : block.ActualWidth;
            if (there < needed - 0.5)
            {
                cut.Add($"'{block.Text}' needs {needed:F0} and has {there:F0}");
            }
        }

        return cut;
    }

    private static IEnumerable<TextBlock> Labels(DependencyObject editor)
    {
        static bool IsValue(DependencyObject element)
        {
            for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is ComboBox or TextBoxBase or DatePicker)
                {
                    return true;
                }
            }

            return false;
        }

        // Not the icons of the buttons.
        return WindowHelpers.Descendants<TextBlock>(editor).Where(static block => block.IsVisible && block.Text.Length > 1 && !IsValue(block));
    }

    private static Task<EditorRig> ShowAsync(ListingGameAssemblies assemblies) => EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));

    // ------------------------------------------------------------------------------------------------------------------------ wide

    [Fact]
    public void The_code_is_left_and_the_configuration_right_with_the_mockups_widths()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 1440, 960);
            _ = await OpenAsync(rig, _hurt);
            var view = One<HookEditorTabView>(rig.Window);
            var pane = One<MethodCodePaneView>(view);
            var editor = One<SimpleHookEditorView>(view);
            var splitter = rig.Find<GridSplitter>(_configSplitter);
            var codeColumn = Part<ColumnDefinition>(view, "CodeColumn");
            var configColumn = Part<ColumnDefinition>(view, "ConfigColumn");

            Assert.Equal(440, configColumn.ActualWidth, 0.5);
            Assert.Equal(440, editor.ActualWidth, 0.5);
            Assert.Equal(5, splitter.ActualWidth, 0.5);
            Assert.Equal(view.ActualWidth - 445, codeColumn.ActualWidth, 0.5);
            Assert.True(Bounds(pane, view).Right <= Bounds(splitter, view).Left + 0.5);
            Assert.True(Bounds(splitter, view).Right <= Bounds(editor, view).Left + 0.5);
            Assert.Equal(Bounds(pane, view).Top, Bounds(editor, view).Top, 0.5);

            // Dragging: between 380 and 760, and the code keeps 320.
            await DragAsync(rig, splitter, -3000, 0);
            Assert.True(configColumn.ActualWidth <= 760.5, $"The configuration is {configColumn.ActualWidth} wide.");
            Assert.True(codeColumn.ActualWidth >= 319.5, $"The code is {codeColumn.ActualWidth} wide.");
            Assert.True(configColumn.ActualWidth > 700);
            await DragAsync(rig, splitter, 3000, 0);
            Assert.Equal(380, configColumn.ActualWidth, 0.5);

            // In a narrower window a wide configuration gives way to the code, and comes back with the room.
            await DragAsync(rig, splitter, -220, 0);
            Assert.Equal(600, configColumn.ActualWidth, 0.5);
            await ResizeAsync(rig, 1200, 800);
            Assert.InRange(view.ActualWidth, 705, 925);
            Assert.Equal(320, codeColumn.ActualWidth, 0.5);
            Assert.Equal(view.ActualWidth - 325, configColumn.ActualWidth, 0.5);
            await DragAsync(rig, splitter, -3000, 0);
            Assert.Equal(320, codeColumn.ActualWidth, 0.5);
            await ResizeAsync(rig, 1440, 960);
            Assert.Equal(600, configColumn.ActualWidth, 0.5);
        });
    }

    [Fact]
    public void In_a_hook_tab_the_code_is_above_the_IL_and_in_a_method_tab_beside_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 1440, 960);
            var hook = await OpenAsync(rig, _hurt);
            var pane = One<MethodCodePaneView>(rig.Window);
            var splitter = rig.Find<GridSplitter>(_codeSplitter);
            Assert.True(pane.Stacked);
            Assert.Equal(5, splitter.ActualHeight, 0.5);
            Assert.True(Bounds(One<CodeView>(pane), pane).Bottom <= Bounds(splitter, pane).Top + 0.5);
            Assert.True(Bounds(splitter, pane).Bottom <= Bounds(One<MethodListingView>(pane), pane).Top + 0.5);
            Assert.InRange(CodeShare(pane), 0.53, 0.57);

            rig.ViewModel.OpenMethodCommand.Execute(hook.Key!.Value);
            var method = (MethodCodeViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => method is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready });
            await rig.SettleAsync();
            var whole = One<MethodCodePaneView>(rig.Window);
            var between = rig.Find<GridSplitter>(_codeSplitter);
            Assert.False(whole.Stacked);
            Assert.Equal(5, between.ActualWidth, 0.5);
            Assert.True(Bounds(One<CodeView>(whole), whole).Right <= Bounds(between, whole).Left + 0.5);
            Assert.True(Bounds(between, whole).Right <= Bounds(One<MethodListingView>(whole), whole).Left + 0.5);

            // One half alone has all the room, and no splitter.
            method.Mode = CodePaneMode.Code;
            await rig.SettleAsync();
            Assert.False(between.IsVisible);
            Assert.Equal(whole.ActualWidth, Part<Border>(whole, "CodeHalf").ActualWidth, 1.0);
            method.Mode = CodePaneMode.Il;
            await rig.SettleAsync();
            Assert.False(between.IsVisible);
            Assert.Equal(whole.ActualWidth, Part<Border>(whole, "IlHalf").ActualWidth, 1.0);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_split_between_code_and_IL_stays_between_15_and_85_percent(bool methodTab)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 1440, 960);
            var viewModel = await OpenAsync(rig, _hurt);
            if (methodTab)
            {
                rig.ViewModel.OpenMethodCommand.Execute(viewModel.Key!.Value);
                viewModel = (MethodCodeViewModel)rig.ViewModel.SelectedTab!.Content!;
                await StaRunner.WaitUntilAsync(() => viewModel is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready });
                await rig.SettleAsync();
            }

            var pane = One<MethodCodePaneView>(rig.Window);
            var splitter = rig.Find<GridSplitter>(_codeSplitter);
            await DragAsync(rig, splitter, -3000, -3000);
            Assert.InRange(CodeShare(pane), 0.148, 0.16);
            await DragAsync(rig, splitter, 3000, 3000);
            Assert.InRange(CodeShare(pane), 0.84, 0.852);

            // The share stays when a half is shown alone and then both again, and the limits hold in a smaller window.
            viewModel.Mode = CodePaneMode.Code;
            await rig.SettleAsync();
            viewModel.Mode = CodePaneMode.Both;
            await rig.SettleAsync();
            Assert.InRange(CodeShare(pane), 0.84, 0.852);
            await ResizeAsync(rig, 1100, 700);
            Assert.InRange(CodeShare(pane), 0.84, 0.852);
        });
    }

    [Fact]
    public void The_widths_the_user_chose_are_kept_when_another_hook_tab_comes_forward()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 1440, 960);
            _ = await OpenAsync(rig, _hurt);
            var view = One<HookEditorTabView>(rig.Window);
            await DragAsync(rig, rig.Find<GridSplitter>(_configSplitter), -100, 0);
            await DragAsync(rig, rig.Find<GridSplitter>(_codeSplitter), 0, -200);
            var width = Part<ColumnDefinition>(view, "ConfigColumn").ActualWidth;
            var share = CodeShare(One<MethodCodePaneView>(view));
            Assert.Equal(540, width, 0.5);
            Assert.InRange(share, 0.2, 0.4);

            // A tab of the same kind has the very same view; a tab of another kind, and the way back, gets a new one.
            foreach (var name in new[] { _spawned, _init, _hurt })
            {
                _ = await OpenAsync(rig, name);
                var shown = One<HookEditorTabView>(rig.Window);
                Assert.Equal(width, Part<ColumnDefinition>(shown, "ConfigColumn").ActualWidth, 0.5);
                Assert.Equal(share, CodeShare(One<MethodCodePaneView>(shown)), 0.005);
            }

            Assert.NotSame(view, One<HookEditorTabView>(rig.Window));
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ narrow

    [Fact]
    public void At_the_smallest_window_the_configuration_is_reachable_and_nothing_is_cut_off()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(400);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 640, 480);
            var viewModel = await OpenAsync(rig, _hurt);
            var view = One<HookEditorTabView>(rig.Window);
            var pane = One<MethodCodePaneView>(view);
            var editor = One<SimpleHookEditorView>(view);
            var splitter = rig.Find<GridSplitter>(_configSplitter);
            Assert.True(view.ActualWidth < 705, $"The tab is {view.ActualWidth} wide.");

            // Two rows over the whole width: the code, then the configuration.
            Assert.True(pane.ActualHeight >= 119.5, $"The code area is {pane.ActualHeight} high.");
            Assert.Equal(view.ActualWidth, pane.ActualWidth, 0.5);
            Assert.Equal(view.ActualWidth, editor.ActualWidth, 0.5);
            Assert.Equal(5, splitter.ActualHeight, 0.5);
            Assert.True(Bounds(pane, view).Bottom <= Bounds(splitter, view).Top + 0.5);
            Assert.True(Bounds(splitter, view).Bottom <= Bounds(editor, view).Top + 0.5);
            Assert.True(Bounds(editor, view).Bottom <= view.ActualHeight + 0.5);

            // Both can be scrolled.
            var scroll = WindowHelpers.Descendants<ScrollViewer>(editor).First();
            Assert.True(scroll.ViewportHeight >= 40, $"The configuration has {scroll.ViewportHeight} to show in.");
            Assert.True(scroll.ScrollableHeight > 0);
            viewModel.Mode = CodePaneMode.Code;
            await rig.SettleAsync();
            Assert.True(WindowHelpers.Descendants<ScrollViewer>(One<CodeView>(pane)).First().ScrollableHeight > 0);

            // The Save button and the status bar are inside the window.
            var body = (FrameworkElement)rig.Window.Content;
            var room = LayoutInformation.GetLayoutSlot(body);
            var save = Bounds(rig.Find<Button>("Save hook"), rig.Window);
            Assert.True(save.Right <= Bounds(body, rig.Window).Left + room.Width + 0.5, $"Save ends at {save.Right} in {room.Width}.");
            var status = Bounds(Part<TextBlock>(rig.Window, "StatusOxideCore"), body);
            Assert.True(status.Bottom <= room.Height + 0.5, $"The status bar ends at {status.Bottom} in {room.Height}.");
            Assert.True(Bounds(view, body).Bottom <= status.Top + 0.5);

            // Back in a wide window the two are side by side again.
            await ResizeAsync(rig, 1440, 960);
            Assert.True(Bounds(pane, view).Right <= Bounds(editor, view).Left + 0.5);
            Assert.Equal(440, Part<ColumnDefinition>(view, "ConfigColumn").ActualWidth, 0.5);
        });
    }

    [Theory]
    [InlineData("patch drawer", 640, 480)]
    [InlineData("delete bar", 640, 480)]
    [InlineData("patch drawer", 800, 600)]
    public void A_low_tab_keeps_the_configuration_and_the_splitter_in_view(string open, double width, double height)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, width, height);
            _ = await OpenAsync(rig, _hurt);
            if (open == "delete bar")
            {
                ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).AskToDeleteCommand.Execute(null);
            }
            else
            {
                One<PatchRunDrawer>(rig.Window).Show(PatchDrawerTab.Log);
            }

            await rig.SettleAsync();
            await rig.SettleAsync();
            var view = One<HookEditorTabView>(rig.Window);
            var editor = One<SimpleHookEditorView>(view);
            var splitter = rig.Find<GridSplitter>(_configSplitter);
            var scroll = WindowHelpers.Descendants<ScrollViewer>(editor).First();

            Assert.True(scroll.ViewportHeight >= 30, $"The configuration has {scroll.ViewportHeight} to show in.");
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.True(Bounds(editor, view).Bottom <= view.ActualHeight + 0.5, $"The configuration ends at {Bounds(editor, view).Bottom} of {view.ActualHeight}.");
            Assert.True(splitter.IsVisible);
            Assert.Equal(5, splitter.ActualHeight, 0.5);
            Assert.True(Bounds(splitter, view).Bottom <= view.ActualHeight - 30, $"The splitter ends at {Bounds(splitter, view).Bottom} of {view.ActualHeight}.");

            // A hook can still be added.
            var add = rig.Find<Button>("Add hook to this method");
            var bar = One<HookChainBar>(view);
            Assert.True(add.IsVisible && add.ActualHeight > 14 && Bounds(add, bar).Bottom <= bar.ActualHeight + 0.5, $"The add button ends at {Bounds(add, bar).Bottom} of a bar {bar.ActualHeight} high.");

            // What the code keeps does not come before the configuration.
            var code = One<MethodCodePaneView>(view).ActualHeight;
            var configuration = Part<ContentPresenter>(view, "Config").ActualHeight;
            Assert.True(code > 0);
            Assert.True(configuration >= Math.Min(80, code) - 0.5, $"The configuration has {configuration}, the code {code}.");
        });
    }

    [Fact]
    public void The_height_the_user_chose_in_the_two_row_layout_is_kept()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 900, 900);
            _ = await OpenAsync(rig, _hurt);
            var view = One<HookEditorTabView>(rig.Window);
            Assert.True(view.ActualWidth < 705, $"The tab is {view.ActualWidth} wide.");
            Assert.InRange(CodeRowShare(view), 0.48, 0.52);

            await DragAsync(rig, rig.Find<GridSplitter>(_configSplitter), 0, -150);
            var share = CodeRowShare(view);
            Assert.InRange(share, 0.2, 0.35);

            // Another width of the tab.
            await ResizeAsync(rig, 880, 900);
            Assert.Equal(share, CodeRowShare(view), 0.01);

            // A tab of another kind, and back: new views.
            _ = await OpenAsync(rig, _init);
            Assert.Equal(share, CodeRowShare(One<HookEditorTabView>(rig.Window)), 0.01);
            _ = await OpenAsync(rig, _hurt);
            view = One<HookEditorTabView>(rig.Window);
            Assert.Equal(share, CodeRowShare(view), 0.01);

            // Side by side and back.
            await ResizeAsync(rig, 1440, 900);
            await ResizeAsync(rig, 900, 900);
            Assert.Equal(share, CodeRowShare(view), 0.01);

            // A tab too low for the choice does not replace it, not even with a drag that cannot move.
            await ResizeAsync(rig, 640, 480);
            await DragAsync(rig, rig.Find<GridSplitter>(_configSplitter), 0, -500);
            await DragAsync(rig, rig.Find<GridSplitter>(_configSplitter), 0, -500);
            await ResizeAsync(rig, 900, 900);
            Assert.Equal(share, CodeRowShare(view), 0.01);
        });
    }

    [Theory]
    [InlineData(380)]
    [InlineData(440)]
    public void No_label_or_check_box_text_of_the_configuration_is_cut_off(double width)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await ShowAsync(assemblies);
            await ResizeAsync(rig, 1440, 960);
            _ = await OpenAsync(rig, _hurt);
            await DragAsync(rig, rig.Find<GridSplitter>(_configSplitter), 440 - width, 0);
            Assert.Equal(width, Part<ColumnDefinition>(One<HookEditorTabView>(rig.Window), "ConfigColumn").ActualWidth, 0.5);

            // Simple, with the deprecation notice on and a value that has an error under the fields.
            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            rig.Find<TextBox>("Argument string").Text = "banana";
            await rig.SettleAsync();
            var simple = One<SimpleHookEditorView>(rig.Window);
            Assert.Contains(Labels(simple), static label => label.Text.StartsWith("Deprecated:", StringComparison.Ordinal));
            Assert.Contains(Labels(simple), static label => label.Text.StartsWith("Argument string:", StringComparison.Ordinal));
            Assert.Empty(CutTexts(simple));

            // IL, with a row whose operand is an instruction, which has the check box "new".
            _ = await OpenAsync(rig, _init);
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Instruction;
            await rig.SettleAsync();
            var modify = One<ModifyHookEditorView>(rig.Window);
            Assert.Contains(Labels(modify), static label => label.Text == "new");
            Assert.Empty(CutTexts(modify));

            _ = await OpenAsync(rig, "InitOxide");
            var init = One<InitOxideHookView>(rig.Window);
            Assert.NotEmpty(Labels(init));
            Assert.Empty(CutTexts(init));
        });
    }
}
