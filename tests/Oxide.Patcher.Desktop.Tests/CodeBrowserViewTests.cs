using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The Code page: the tree of the game's code and the search over it.
/// </summary>
public class CodeBrowserViewTests
{
    private static IEnumerable<string> Texts(DependencyObject root) => WindowHelpers.VisibleTexts(root);

    private static async Task<Dictionary<string, MenuItem>> OpenMenuAsync(CodePageRig rig, FrameworkElement owner, TreeViewItem row)
    {
        row.IsSelected = true;
        var menu = owner.ContextMenu!;
        menu.IsOpen = false;
        menu.PlacementTarget = owner;
        menu.IsOpen = true;
        await rig.Editor.SettleAsync();
        var items = menu.Items.OfType<MenuItem>().ToDictionary(static item => AutomationProperties.GetName(item));
        menu.IsOpen = false;

        return items;
    }

    // The text of a row: what is clicked.
    private static TextBlock Words(TreeViewItem row) =>
        WindowHelpers.Descendants<TextBlock>(row).First(block => block.Text == ((CodeNodeViewModel)row.DataContext).Display);

    // ------------------------------------------------------------------------------------------------------------------------ the tree

    [Fact]
    public void Nothing_is_read_until_the_Code_page_is_first_shown()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            Assert.Equal(0, rig.Browser.Listings);

            await rig.ShowCodeAsync();
            Assert.Equal(1, rig.Browser.Listings);
            Assert.Equal([EditorProjects.Main, "AAA.Other.dll"], rig.ViewModel.Roots.Select(static root => root.Name));

            // Once: going away and coming back reads nothing again.
            rig.Editor.Find<RadioButton>("Hooks").IsChecked = true;
            await rig.Editor.SettleAsync();
            await rig.ShowCodeAsync();
            Assert.Equal(1, rig.Browser.Listings);
        });
    }

    [Fact]
    public void Expanding_a_tree_node_shows_its_children_and_the_tree_is_virtualised_with_2000_siblings()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser =>
            {
                for (var i = 0; i < 2000; i++)
                {
                    browser.Add(EditorProjects.Main, "Many", "Type" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                }
            });
            await rig.ShowCodeAsync();

            var assembly = await rig.ExpandAsync(EditorProjects.Main);
            var node = (CodeNodeViewModel)assembly.DataContext;
            Assert.True(node.IsExpanded);
            Assert.Contains("Game", Texts(rig.Tree));

            var space = (CodeNodeViewModel)(await rig.ExpandAsync("Many")).DataContext;
            Assert.Equal(2000, space.Children.Count);
            Assert.Contains("Type0000", Texts(rig.Tree));
            Assert.DoesNotContain("Type1999", Texts(rig.Tree));
            Assert.InRange(WindowHelpers.Descendants<TreeViewItem>(rig.Tree).Count(), 5, 200);

            // The rows further down are made when they are scrolled to, and the others let go.
            var scroller = WindowHelpers.Descendants<ScrollViewer>(rig.Tree).First();
            scroller.ScrollToEnd();
            await rig.Editor.SettleAsync();
            scroller.ScrollToEnd();
            await rig.Editor.SettleAsync();
            Assert.Contains("Type1999", Texts(rig.Tree));
            Assert.InRange(WindowHelpers.Descendants<TreeViewItem>(rig.Tree).Count(), 5, 200);

            // A row that is made again for another node takes over neither what was open nor what was selected.
            scroller.ScrollToHome();
            await rig.Editor.SettleAsync();
            var first = await rig.ExpandAsync("Type0000");
            first.IsSelected = true;
            for (var turn = 0; turn < 2; turn++)
            {
                scroller.ScrollToEnd();
                await rig.Editor.SettleAsync();
                Assert.DoesNotContain(WindowHelpers.Descendants<TreeViewItem>(rig.Tree), static item => item.DataContext is CodeNodeViewModel { Kind: CodeNodeKind.Type } && (item.IsSelected || item.IsExpanded));
                scroller.ScrollToHome();
                await rig.Editor.SettleAsync();
                Assert.True(rig.Row("Type0000").IsSelected);
                Assert.True(rig.Row("Type0000").IsExpanded);
                Assert.Same(rig.Row("Type0000").DataContext, rig.Tree.SelectedItem);
            }

            Assert.Equal("Type0000", Assert.Single(space.Children, static child => child.IsSelected).Name);
            Assert.Equal("Type0000", Assert.Single(space.Children, static child => child.IsExpanded).Name);

            // The view-model decides as well as the row.
            node.IsExpanded = false;
            await rig.Editor.SettleAsync();
            Assert.False(rig.Row(EditorProjects.Main).IsExpanded);
            Assert.DoesNotContain("Game", Texts(rig.Tree));
        });
    }

    [Fact]
    public void Project_assemblies_are_bold_with_a_dot_and_rows_count_their_hooks()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();

            var mine = rig.Row(EditorProjects.Main);
            var other = rig.Row("AAA.Other.dll");
            TextBlock Name(TreeViewItem row, string text) => WindowHelpers.Descendants<TextBlock>(row).First(block => block.Text == text);
            Assert.Equal(FontWeights.Bold, Name(mine, EditorProjects.Main).FontWeight);
            Assert.NotEqual(FontWeights.Bold, Name(other, "AAA.Other.dll").FontWeight);
            Assert.Contains("●", Texts(mine));
            Assert.DoesNotContain("●", Texts(other));

            // The hooks of the project in that assembly (the disabled one too).
            Assert.Contains("4", Texts(mine));
            Assert.DoesNotContain("0", Texts(other));
        });
    }

    [Fact]
    public void Enter_F12_and_a_double_click_open_the_selected_method_or_type()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();

            heal.IsSelected = true;
            Assert.True(heal.Focus());
            Assert.True(((CodeNodeViewModel)heal.DataContext).IsSelected);
            Assert.True(KeyInput.Press(heal, Key.F12));
            await rig.Editor.SettleAsync();
            Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            Assert.Equal("BasePlayer.Heal", rig.Editor.ViewModel.SelectedTab.Title);

            var type = rig.Row("BasePlayer");
            type.IsSelected = true;
            Assert.True(KeyInput.Press(type, Key.Enter));
            await rig.Editor.SettleAsync();
            Assert.Equal(TabKind.Type, rig.Editor.ViewModel.SelectedTab!.Id.Kind);

            Assert.Equal(TabKind.Type, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            heal = rig.Row("Heal");
            MouseInput.DoubleClick(Words(heal));
            Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            Assert.Equal(2, rig.Editor.ViewModel.Tabs.Count);

            // A double click on a type opens it and opens or closes its row.
            type = rig.Row("BasePlayer");
            MouseInput.DoubleClick(Words(type));
            Assert.Equal(TabKind.Type, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            Assert.False(type.IsExpanded);
        });
    }

    [Fact]
    public void The_context_menu_of_the_tree_opens_hooks_and_goes_to_hooks()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();

            // A right click selects the row the menu is about.
            MouseInput.RightClick(Words(heal));
            await rig.Editor.SettleAsync();
            Assert.True(heal.IsSelected);

            var menu = rig.Tree.ContextMenu!;
            menu.PlacementTarget = rig.Tree;
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            var items = menu.Items.OfType<MenuItem>().ToDictionary(static item => AutomationProperties.GetName(item));
            Assert.Equal(["Go to hook", "Hook this method", "Open code"], items.Keys.Order(StringComparer.Ordinal));
            Assert.True(items["Open code"].IsEnabled);
            Assert.True(items["Hook this method"].IsEnabled);
            Assert.False(items["Go to hook"].IsEnabled);
            items["Open code"].Command.Execute(items["Open code"].CommandParameter);
            menu.IsOpen = false;
            Assert.Equal("BasePlayer.Heal", rig.Editor.ViewModel.SelectedTab!.Title);
        });
    }

    [Fact]
    public void The_tree_has_no_context_menu_away_from_a_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();
            heal.IsSelected = true;

            // Empty space below the rows, and the chevron of a row: the menu would be about a node that was not pointed at.
            Assert.True(MouseInput.AsksForNoMenu(rig.Tree));
            Assert.True(MouseInput.AsksForNoMenu(WindowHelpers.Descendants<ToggleButton>(rig.Row("BasePlayer")).First()));
            Assert.False(MouseInput.AsksForNoMenu(Words(heal)));
            Assert.False(MouseInput.AsksForNoMenu(heal));
        });
    }

    [Fact]
    public void The_hook_commands_of_the_tree_menu_make_a_hook_and_go_to_it()
    {
        StaRunner.RunAsync(async () =>
        {
            // The hooks of the project are on BasePlayer.Hurt, outside any namespace.
            using var rig = await CodePageRig.CreateAsync(browser => browser.Add(EditorProjects.Main, string.Empty, "BasePlayer", FakeCodeBrowser.Method(FakeCodeBrowser.Hurt)));
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();

            // The game of the rig has no method to read, so the hook itself is not made; the command reaches the shell.
            var items = await OpenMenuAsync(rig, rig.Tree, heal);
            items["Hook this method"].Command.Execute(items["Hook this method"].CommandParameter);
            Assert.NotNull(rig.Editor.ViewModel.HookThisMethodCommand.ExecutionTask);
            await rig.Editor.ViewModel.HookThisMethodCommand.ExecutionTask!;

            // A method with a hook: the menu goes to it.
            var assembly = (CodeNodeViewModel)rig.Row(EditorProjects.Main).DataContext;
            var space = assembly.Children.Single(static node => node.Name.Length == 0);
            space.IsExpanded = true;
            await space.LoadTask;
            space.Children.Single().IsExpanded = true;
            await space.Children.Single().LoadTask;
            await rig.Editor.SettleAsync();
            var hurt = rig.Row("Hurt");
            items = await OpenMenuAsync(rig, rig.Tree, hurt);
            Assert.True(items["Go to hook"].IsEnabled);
            items["Go to hook"].Command.Execute(items["Go to hook"].CommandParameter);
            await rig.Editor.SettleAsync();
            Assert.Equal(TabKind.Hook, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
        });
    }

    [Fact]
    public void The_context_menu_of_the_results_is_about_the_selected_result()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            await rig.SearchAsync("hea", CodePageRig.HealResult, CodePageRig.TypeResult);
            var row = (ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.False(MouseInput.AsksForNoMenu(row));
            Assert.True(MouseInput.AsksForNoMenu(rig.Results));

            var menu = rig.Results.ContextMenu!;
            menu.PlacementTarget = rig.Results;
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            var items = menu.Items.OfType<MenuItem>().ToDictionary(static item => AutomationProperties.GetName(item));
            Assert.True(items["Open code"].IsEnabled);
            Assert.True(items["Hook this method"].IsEnabled);
            Assert.False(items["Go to hook"].IsEnabled);
            Assert.Same(CodePageRig.HealResult, items["Open code"].CommandParameter);
            items["Open code"].Command.Execute(items["Open code"].CommandParameter);
            menu.IsOpen = false;
            Assert.Equal("BasePlayer.Heal", rig.Editor.ViewModel.SelectedTab!.Title);
        });
    }

    [Fact]
    public void Escape_in_the_results_clears_the_search_and_goes_back_to_the_box()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            await rig.SearchAsync("hea", CodePageRig.HealResult);
            var row = (ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.True(row.Focus());

            Assert.True(KeyInput.Press(row, Key.Escape));
            await rig.Editor.SettleAsync();

            Assert.Equal(string.Empty, rig.ViewModel.SearchText);
            Assert.True(rig.Tree.IsVisible);
            Assert.Same(rig.SearchBox, Keyboard.FocusedElement);
        });
    }

    [Fact]
    public void The_compiler_generated_toggle_and_refresh_read_the_tree_again()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser =>
                browser.Types[(EditorProjects.Main, "Game")].Add(FakeCodeBrowser.Summary(EditorProjects.Main, "Game.<>c", "<>c", "Game", generated: true)));
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();
            heal.IsSelected = true;
            Assert.DoesNotContain("<>c", Texts(rig.Tree));

            var toggle = rig.Editor.Find<CheckBox>("Show compiler-generated");
            toggle.IsChecked = true;
            await rig.ViewModel.RootsTask;
            await rig.Editor.SettleAsync();
            Assert.True(rig.ViewModel.ShowCompilerGenerated);
            Assert.Contains("<>c", Texts(rig.Tree));

            // What was open and selected still is.
            Assert.True(rig.Row("Heal").IsSelected);
            Assert.Same(rig.Row("Heal").DataContext, rig.Tree.SelectedItem);

            var listings = rig.Browser.Listings;
            WindowHelpers.Click(rig.Editor.Find<Button>("Refresh the code"));

            // The click is posted and the tree is read in the background, so the test waits for the reading itself.
            await StaRunner.WaitUntilAsync(() => rig.Browser.Listings > listings);
        });
    }

    [Fact]
    public void A_message_is_shown_instead_of_the_tree()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser => browser.Names.Clear());
            await rig.ShowCodeAsync();

            Assert.Contains(rig.ViewModel.Message!, Texts(rig.Editor.Window));
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the search

    [Fact]
    public void Typing_in_search_shows_results_and_Enter_opens_the_first()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            Assert.False(rig.Results.IsVisible);

            await rig.SearchAsync("hea", CodePageRig.HealResult, CodePageRig.TypeResult);
            Assert.True(rig.Results.IsVisible);
            Assert.False(rig.Tree.IsVisible);
            Assert.Equal(2, rig.Results.Items.Count);
            Assert.Contains(CodePageRig.HealResult.Display, Texts(rig.Results));
            Assert.Equal(0, rig.Results.SelectedIndex);

            Assert.True(rig.SearchBox.Focus());
            Assert.True(KeyInput.Press(rig.SearchBox, Key.Enter));
            Assert.Equal("BasePlayer.Heal", rig.Editor.ViewModel.SelectedTab!.Title);

            // Down goes to the results; F12 and Enter open the one that is selected there.
            Assert.True(rig.SearchBox.Focus());
            Assert.True(KeyInput.Press(rig.SearchBox, Key.Down));
            var first = (ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.Same(first, Keyboard.FocusedElement);
            rig.Results.SelectedIndex = 1;
            var second = (ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(1);
            Assert.True(KeyInput.Press(second, Key.F12));
            Assert.Equal(TabKind.Type, rig.Editor.ViewModel.SelectedTab!.Id.Kind);

            MouseInput.DoubleClick(WindowHelpers.Descendants<TextBlock>(first).First(static block => block.Text == CodePageRig.HealResult.Display));
            Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);

            // Escape brings the tree back.
            Assert.True(rig.SearchBox.Focus());
            Assert.True(KeyInput.Press(rig.SearchBox, Key.Escape));
            await rig.Editor.SettleAsync();
            Assert.Equal(string.Empty, rig.ViewModel.SearchText);
            Assert.True(rig.Tree.IsVisible);
            Assert.False(rig.Results.IsVisible);
        });
    }

    [Fact]
    public void A_search_without_matches_says_so()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            await rig.SearchAsync("zzz");
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.SearchMessage == "Nothing matches.");

            // The results view was collapsed until the text was typed: its message is on the screen only after a layout pass of it.
            await StaRunner.WaitUntilAsync(() => Texts(rig.Editor.Window).Contains("Nothing matches."));
        });
    }
}
