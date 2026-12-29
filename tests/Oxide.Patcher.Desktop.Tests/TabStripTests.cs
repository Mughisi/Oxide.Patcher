using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Hooks;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The look of the editor's shell: the tabs of the open editors, the icon rail and the side panel beside it.
/// </summary>
public class TabStripTests
{
    private static async Task<EditorRig> ShowTwoTabsAsync()
    {
        var rig = await EditorRig.ShowAsync();
        rig.Window.Width = 1280;
        rig.Window.Height = 800;
        foreach (var name in new[] { "OnPlayerHurt", "OnPlayerInit" })
        {
            rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
        }

        await rig.SettleAsync();

        return rig;
    }

    private static ListBoxItem TabAt(EditorRig rig, int index) => (ListBoxItem)rig.Find<ListBox>("Open tabs").ItemContainerGenerator.ContainerFromIndex(index);

    private static T Part<T>(Control control, string name)
        where T : FrameworkElement => Assert.IsType<T>(control.Template.FindName(name, control));

    private static TextBlock TitleOf(ListBoxItem item) =>
        WindowHelpers.Descendants<TextBlock>(item).First(block => block.Text == AutomationName(item));

    private static string AutomationName(DependencyObject element) => System.Windows.Automation.AutomationProperties.GetName(element);

    private static object Theme(EditorRig rig, string key) => rig.Window.FindResource(key);

    private static Color ColourOf(Brush brush) => Assert.IsType<SolidColorBrush>(brush).Color;

    [Fact]
    public void The_tab_in_front_has_the_accent_line_at_its_top_and_the_background_of_its_pane()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            var strip = rig.Find<ListBox>("Open tabs");
            var front = TabAt(rig, 1);
            Assert.True(front.IsSelected);

            var line = Part<Rectangle>(front, "AccentLine");
            Assert.True(line.IsVisible);
            Assert.Equal(2, line.ActualHeight);
            Assert.Equal(VerticalAlignment.Top, line.VerticalAlignment);
            Assert.Same(Theme(rig, "Brush.Accent"), line.Fill);
            Assert.Equal(0, line.TranslatePoint(default, strip).Y);

            var root = Part<Border>(front, "Root");
            Assert.Same(Theme(rig, "Brush.Panel"), root.Background);
            Assert.Same(Theme(rig, "Brush.Panel"), Assert.IsType<Grid>(rig.Window.FindName("TabPane")).Background);
            Assert.Same(Theme(rig, "Brush.Text"), TitleOf(front).Foreground);
        });
    }

    [Fact]
    public void A_tab_behind_is_muted_on_the_strip_and_has_no_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            var strip = rig.Find<ListBox>("Open tabs");
            var behind = TabAt(rig, 0);
            Assert.False(behind.IsSelected);

            Assert.Equal(Visibility.Hidden, Part<Rectangle>(behind, "AccentLine").Visibility);
            var root = Part<Border>(behind, "Root");
            Assert.Equal(Colors.Transparent, ColourOf(root.Background));
            Assert.Same(Theme(rig, "Brush.Strip"), strip.Background);
            Assert.Same(Theme(rig, "Brush.TextMuted"), TitleOf(behind).Foreground);

            // The box of a tab: the padding, the line at its right, the small close button, and no gap above or below in the strip.
            Assert.Equal(new Thickness(14, 7, 8, 7), root.Padding);
            Assert.Equal(new Thickness(0, 0, 1, 0), root.BorderThickness);
            Assert.Equal(0, behind.TranslatePoint(default, strip).Y);
            Assert.Equal(strip.ActualHeight - 1, behind.ActualHeight);
            var close = rig.Find<Button>("Close OnPlayerHurt");
            Assert.Equal(18, close.ActualWidth);
            Assert.Equal(18, close.ActualHeight);
        });
    }

    [Fact]
    public void A_tab_that_is_clicked_keeps_the_accent_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            var tab = TabAt(rig, 0);
            MouseInput.Click(tab);
            await rig.SettleAsync();
            Assert.True(tab.IsSelected);
            Assert.True(tab.IsKeyboardFocused);

            var line = Part<Rectangle>(tab, "AccentLine");
            Assert.True(line.IsVisible);
            Assert.Same(Theme(rig, "Brush.Accent"), line.Fill);
        });
    }

    [Fact]
    public void A_tab_reached_with_the_keyboard_shows_the_focus_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            MouseInput.Click(TabAt(rig, 1));
            await rig.SettleAsync();

            var tab = TabAt(rig, 0);
            KeyInput.PostLeftArrow(rig.Window);
            await StaRunner.WaitUntilAsync(() => tab.IsKeyboardFocused);
            await rig.SettleAsync();

            var cue = Assert.Single(AdornerLayer.GetAdornerLayer(tab)!.GetAdorners(tab) ?? []);
            var line = Assert.Single(WindowHelpers.Descendants<Rectangle>(cue));
            Assert.Same(Theme(rig, "Brush.Info"), line.Fill);
            Assert.Equal(2, line.ActualHeight);
            Assert.Equal(0, line.TranslatePoint(default, tab).Y);
        });
    }

    [Fact]
    public void The_selected_rail_entry_has_a_bar_at_its_left_and_the_rail_is_48_wide()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var editor = rig.Editor;
            var rail = Assert.IsType<Border>(editor.Window.FindName("Rail"));
            var code = editor.Find<RadioButton>("Code");
            var hooks = editor.Find<RadioButton>("Hooks");
            var settings = editor.Find<Button>("Project settings");
            double Top(FrameworkElement element) => element.TranslatePoint(default, editor.Window).Y;

            Assert.Equal(48, rail.ActualWidth);
            Assert.True(Top(code) < Top(hooks));
            Assert.True(Top(hooks) < Top(settings));
            Assert.All(new ButtonBase[] { code, hooks, settings }, button =>
            {
                Assert.Equal(44, button.ActualWidth);
                Assert.Equal(40, button.ActualHeight);
            });

            void AssertBars(ButtonBase[] on, params ButtonBase[] off)
            {
                Assert.All(on, button =>
                {
                    var bar = Part<Border>(button, "Root");
                    Assert.Equal(new Thickness(2, 0, 0, 0), bar.BorderThickness);
                    Assert.Same(editor.Window.FindResource("Brush.Accent"), bar.BorderBrush);
                });
                Assert.All(off, button => Assert.Equal(Colors.Transparent, ColourOf(Part<Border>(button, "Root").BorderBrush)));
            }

            Assert.True(hooks.IsChecked);
            AssertBars([hooks], code, settings);

            code.IsChecked = true;
            await editor.SettleAsync();
            AssertBars([code], hooks, settings);

            // The settings have their bar while their tab is in front; the page beside it keeps its own.
            WindowHelpers.Click(settings);
            await editor.SettleAsync();
            AssertBars([code, settings], hooks);

            await editor.ViewModel.CloseTabCommand.ExecuteAsync(editor.ViewModel.SelectedTab);
            await editor.SettleAsync();
            AssertBars([code], hooks, settings);
        });
    }

    [Fact]
    public void The_side_panel_is_300_wide_and_resizes_down_to_240()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var editor = rig.Editor;
            var list = WindowHelpers.Descendants<HookListView>(editor.Window).Single();
            var page = Assert.IsType<Grid>(editor.Window.FindName("WorkPage"));
            Assert.Equal(300, page.ColumnDefinitions[0].ActualWidth);
            Assert.Equal(300, list.ActualWidth);

            // Between the panel and the tabs there is one line, no more.
            Assert.Equal(301, Assert.IsType<Grid>(editor.Window.FindName("TabPane")).TranslatePoint(default, page).X);

            // The title of the panel, in capitals, says which page it is.
            Assert.Contains("HOOKS", WindowHelpers.VisibleTexts(page));
            var title = WindowHelpers.Descendants<TextBlock>(page).Single(static block => block.Text == "HOOKS");
            Assert.Equal(11, title.FontSize);
            Assert.Same(editor.Window.FindResource("Brush.TextMuted"), title.Foreground);

            // The splitter, from the keyboard: narrower than 240 it does not go.
            var splitter = editor.Find<GridSplitter>("Resize the side panel");
            Assert.True(splitter.Focus());
            for (var i = 0; i < 20; i++)
            {
                Assert.True(KeyInput.Press(splitter, Key.Left));

                // The splitter moves from the width that is on the screen.
                editor.Window.UpdateLayout();
            }

            await editor.SettleAsync();
            Assert.Equal(240, page.ColumnDefinitions[0].ActualWidth);
            Assert.Equal(240, list.ActualWidth);

            await rig.ShowCodeAsync();
            Assert.Contains("CODE", WindowHelpers.VisibleTexts(page));
            Assert.DoesNotContain("HOOKS", WindowHelpers.VisibleTexts(page));
        });
    }
}
