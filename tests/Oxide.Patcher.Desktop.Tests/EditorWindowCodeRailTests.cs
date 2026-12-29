using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Projects;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The Code entry of the editor's rail: its page, its keys, and what it adds to the tabs and to the hook list.
/// </summary>
public class EditorWindowCodeRailTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";

    private static IEnumerable<string> Texts(DependencyObject root) => WindowHelpers.VisibleTexts(root);

    private static void OpenHook(CodePageRig rig, string name) =>
        rig.Editor.ViewModel.OpenHookCommand.Execute(rig.Editor.ViewModel.HookList.Items.Single(row => row.Name == name).Id);

    [Fact]
    public void The_rail_has_Code_Hooks_and_Settings_and_Code_shows_the_browser()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var hooks = rig.Editor.Find<RadioButton>("Hooks");
            var code = rig.Editor.Find<RadioButton>("Code");
            var settings = rig.Editor.Find<Button>("Project settings");
            double Top(FrameworkElement element) => element.TransformToAncestor(rig.Editor.Window).Transform(default).Y;
            Assert.True(Top(code) < Top(hooks));
            Assert.True(Top(hooks) < Top(settings));
            Assert.Equal(hooks.GroupName, code.GroupName);

            var list = WindowHelpers.Descendants<HookListView>(rig.Editor.Window).Single();
            var browser = WindowHelpers.Descendants<CodeBrowserView>(rig.Editor.Window).Single();
            Assert.True(list.IsVisible);
            Assert.False(browser.IsVisible);

            await rig.ShowCodeAsync();
            Assert.True(browser.IsVisible);
            Assert.False(list.IsVisible);
            Assert.Contains("Open a method or a type to see its code.", Texts(rig.Editor.Window));

            // The tabs are the same on both pages.
            OpenHook(rig, _hurt);
            await rig.Editor.SettleAsync();
            Assert.True(rig.Editor.Find<ListBox>("Open tabs").IsVisible);
            Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Editor.Window));

            // The settings are a tab too: the page beside it stays.
            WindowHelpers.Click(settings);
            await rig.Editor.SettleAsync();
            Assert.True(browser.IsVisible);
            Assert.True(rig.Editor.Find<ListBox>("Open tabs").IsVisible);
            Assert.Single(WindowHelpers.Descendants<ProjectSettingsView>(rig.Editor.Window));

            hooks.IsChecked = true;
            OpenHook(rig, _hurt);
            await rig.Editor.SettleAsync();
            Assert.True(list.IsVisible);
            Assert.False(browser.IsVisible);
            Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Editor.Window));
        });
    }

    [Fact]
    public void Ctrl_K_focuses_the_search_box_from_anywhere_in_the_window()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();

            // From the search box of the hook list, before the Code page was ever shown.
            var hookSearch = rig.Editor.Find<TextBox>("Search hooks");
            Assert.True(hookSearch.Focus());
            Assert.True(KeyInput.Press(hookSearch, Key.K, control: true));
            await rig.Editor.SettleAsync();
            Assert.True(rig.Editor.Find<RadioButton>("Code").IsChecked);
            Assert.Same(rig.SearchBox, Keyboard.FocusedElement);

            // From a text box of a hook editor, and from the settings.
            OpenHook(rig, _hurt);
            await rig.Editor.SettleAsync();
            var name = rig.Editor.Find<TextBox>("Hook name");
            Assert.True(name.Focus());
            rig.SearchBox.Text = "abc";
            Assert.True(KeyInput.Press(name, Key.K, control: true));
            await rig.Editor.SettleAsync();
            Assert.Same(rig.SearchBox, Keyboard.FocusedElement);
            Assert.Equal("abc", rig.SearchBox.SelectedText);

            await rig.Editor.OpenSettingsAsync();
            var project = rig.Editor.Find<TextBox>("Project name");
            Assert.True(project.Focus());
            Assert.True(KeyInput.Press(project, Key.K, control: true));
            await rig.Editor.SettleAsync();
            Assert.Same(rig.SearchBox, Keyboard.FocusedElement);
        });
    }

    [Fact]
    public void Ctrl_K_focuses_the_search_box_from_the_code_view()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(40);
            using var editor = await EditorRig.ShowAsync(assemblies: assemblies, code: FakeGameCode.For(assemblies));
            editor.ViewModel.OpenHookCommand.Execute(editor.ViewModel.HookList.Items.Single(row => row.Name == _hurt).Id);
            var pane = ((HookEditorViewModel)editor.ViewModel.SelectedTab!.Content!).OriginalCode!;
            await StaRunner.WaitUntilAsync(() => pane.State == CodeViewState.Ready);
            await editor.SettleAsync();
            var area = WindowHelpers.Descendants<TextArea>(editor.Window).Single();
            Assert.True(area.Focus());

            Assert.True(KeyInput.Press(area, Key.K, control: true));
            await editor.SettleAsync();
            Assert.Same(editor.Find<TextBox>("Search the game's code"), Keyboard.FocusedElement);
        });
    }

    [Fact]
    public void The_hook_context_menu_shows_the_code_of_its_method()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var list = rig.Editor.Find<ListBox>("Hook list");
            var menu = list.ContextMenu!;
            menu.PlacementTarget = list;
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            var item = menu.Items.OfType<MenuItem>().Single(static entry => AutomationProperties.GetName(entry) == "Show the method's code");
            Assert.False(item.IsEnabled);
            menu.IsOpen = false;

            rig.Editor.ViewModel.HookList.SelectedItem = rig.Editor.ViewModel.HookList.Items.Single(row => row.Name == _hurt);
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            Assert.True(item.IsEnabled);
            item.Command.Execute(item.CommandParameter);
            menu.IsOpen = false;
            await rig.Editor.SettleAsync();

            Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            Assert.Equal("BasePlayer.Hurt", rig.Editor.ViewModel.SelectedTab.Title);
            Assert.Single(WindowHelpers.Descendants<MethodTabView>(rig.Editor.Window));
        });
    }

    [Fact]
    public void A_method_tab_and_a_type_tab_have_no_pending_edits_mark()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            rig.Editor.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, CodePageRig.Player));
            rig.Editor.ViewModel.OpenMethodCommand.Execute(new MethodKey(EditorProjects.Main, CodePageRig.Player, FakeCodeBrowser.Heal));
            await rig.Editor.SettleAsync();

            var strip = rig.Editor.Find<ListBox>("Open tabs");
            Assert.Equal(2, strip.Items.Count);
            Assert.DoesNotContain("●", Texts(strip));
        });
    }

    [Fact]
    public void CloseOthers_is_on_the_tab_context_menu()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            OpenHook(rig, _hurt);
            OpenHook(rig, _init);
            await rig.ShowCodeAsync();
            rig.Editor.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, CodePageRig.Player));
            await rig.Editor.SettleAsync();

            var strip = rig.Editor.Find<ListBox>("Open tabs");
            var kept = rig.Editor.ViewModel.Tabs[1];
            var item = (ListBoxItem)strip.ItemContainerGenerator.ContainerFromItem(kept);
            var menu = item.ContextMenu!;
            menu.PlacementTarget = item;
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            var entries = menu.Items.OfType<MenuItem>().ToDictionary(static entry => AutomationProperties.GetName(entry));
            Assert.Equal(["Close other tabs", "Close tab"], entries.Keys.Order(StringComparer.Ordinal));
            entries["Close other tabs"].Command.Execute(entries["Close other tabs"].CommandParameter);
            menu.IsOpen = false;
            await rig.Editor.SettleAsync();
            Assert.Equal(kept.Id, Assert.Single(rig.Editor.ViewModel.Tabs).Id);

            item = (ListBoxItem)strip.ItemContainerGenerator.ContainerFromIndex(0);
            menu = item.ContextMenu!;
            menu.PlacementTarget = item;
            menu.IsOpen = true;
            await rig.Editor.SettleAsync();
            var close = menu.Items.OfType<MenuItem>().Single(static entry => AutomationProperties.GetName(entry) == "Close tab");
            close.Command.Execute(close.CommandParameter);
            menu.IsOpen = false;
            Assert.Empty(rig.Editor.ViewModel.Tabs);
        });
    }

    [Fact]
    public void Automation_names_exist_for_the_tree_the_search_box_the_toggle_and_the_toolbar_buttons()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();
            rig.Editor.ViewModel.OpenMethodCommand.Execute(((CodeNodeViewModel)heal.DataContext).Method!.Value);
            await rig.Editor.SettleAsync();

            var interactive = WindowHelpers.Descendants<Control>(rig.Editor.Window)
                .Where(static control => control is Button or TextBox or ToggleButton or ComboBox or ListBox or ListBoxItem or TreeView or TreeViewItem or ProgressBar && !IsPartOfTemplate(control))
                .ToList();
            var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
            foreach (var expected in new[]
            {
                "Code", "Game code", "Search the game's code", "Show compiler-generated", "Refresh the code", "Add hook at the start", "Add hook to this method",
                heal.DataContext is CodeNodeViewModel node ? node.Display : string.Empty,
            })
            {
                Assert.Contains(expected, names);
            }

            Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} has no automation name."));

            await rig.SearchAsync("hea", CodePageRig.HealResult);
            Assert.Equal("Code search results", AutomationProperties.GetName(rig.Results));
            Assert.Equal(CodePageRig.HealResult.Display, AutomationProperties.GetName((ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(0)));
        });
    }

    [Fact]
    public void The_tree_and_tabs_are_themed_not_Aero2()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser =>
            {
                for (var i = 0; i < 100; i++)
                {
                    browser.Add(EditorProjects.Main, "Many", "Type" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            });
            await rig.ShowCodeAsync();
            _ = await rig.ExpandAsync(EditorProjects.Main);
            var row = await rig.ExpandAsync("Many");

            // The rows and their toggles have templates of their own: the parts are ours.
            var parts = WindowHelpers.Descendants<FrameworkElement>(row).Select(static element => element.Name).ToList();
            Assert.Contains("PART_Header", parts);
            Assert.Contains("Row", parts);
            var toggle = WindowHelpers.Descendants<ToggleButton>(row).First();
            Assert.Contains(WindowHelpers.Descendants<TextBlock>(toggle), static block => block.Name == "Chevron");
            Assert.False(toggle.Focusable);

            // The scroll bar is the theme's.
            var plain = new ScrollBar();
            var bar = WindowHelpers.Descendants<ScrollBar>(rig.Tree).First(static scrollBar => scrollBar.Orientation == Orientation.Vertical);
            Assert.True(bar.IsVisible);
            Assert.Equal(DependencyProperty.UnsetValue, bar.ReadLocalValue(FrameworkElement.StyleProperty));
            Assert.Same(rig.Editor.Window.FindResource(typeof(ScrollBar)), bar.Style);

            // So are the box and the check box, which have no style of their own.
            foreach (var control in new Control[] { rig.SearchBox, rig.Editor.Find<CheckBox>("Show compiler-generated") })
            {
                Assert.Equal(DependencyProperty.UnsetValue, control.ReadLocalValue(FrameworkElement.StyleProperty));
                Assert.Same(rig.Editor.Window.FindResource(control.GetType()), control.Style);
            }

            Assert.Same(rig.Editor.Window.FindResource("Style.Button.Icon"), rig.Editor.Find<Button>("Refresh the code").Style);

            rig.Editor.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, CodePageRig.Player));
            await rig.Editor.SettleAsync();
            var members = WindowHelpers.Descendants<TypeTabView>(rig.Editor.Window).Single();
            var member = WindowHelpers.Descendants<ListViewItem>(members).First();
            Assert.Same(rig.Editor.Window.FindResource("Style.ListBoxItem.Row"), member.Style);
            await rig.SearchAsync("hea", CodePageRig.HealResult);
            Assert.Same(rig.Editor.Window.FindResource("Style.ListBoxItem.Row"), ((ListBoxItem)rig.Results.ItemContainerGenerator.ContainerFromIndex(0)).Style);
        });
    }

    [Fact]
    public void No_binding_errors_are_reported_on_the_code_page_and_its_tabs()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await CodePageRig.CreateAsync();
            await rig.ShowCodeAsync();
            var heal = await rig.ExpandToHealAsync();
            var method = ((CodeNodeViewModel)heal.DataContext).Method!.Value;
            rig.Editor.ViewModel.OpenMethodCommand.Execute(method);
            await rig.Editor.SettleAsync();
            rig.Editor.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, CodePageRig.Player));
            await rig.Editor.SettleAsync();
            OpenHook(rig, _hurt);
            await rig.Editor.SettleAsync();
            rig.Editor.ViewModel.SelectedTab = rig.Editor.ViewModel.Tabs[0];
            await rig.Editor.SettleAsync();
            await rig.SearchAsync("hea", CodePageRig.HealResult, CodePageRig.TypeResult);
            rig.SearchBox.Text = string.Empty;
            await rig.Editor.SettleAsync();
            rig.ViewModel.ShowCompilerGenerated = true;
            await rig.ViewModel.RootsTask;
            await rig.Editor.SettleAsync();
            while (rig.Editor.ViewModel.Tabs.Count > 0)
            {
                await rig.Editor.ViewModel.CloseTabCommand.ExecuteAsync(rig.Editor.ViewModel.Tabs[0]);
                await rig.Editor.SettleAsync();
            }

            Assert.Empty(listener.Errors);
        });
    }

    // The parts inside the template of another control (scroll bar buttons, the clear button of a text box, the toggle of a tree row) are not controls of their own.
    private static bool IsPartOfTemplate(DependencyObject element)
    {
        if (element is ToggleButton { TemplatedParent: TreeViewItem })
        {
            return true;
        }

        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollBar or TextBoxBase or ComboBox or DatePicker)
            {
                return true;
            }
        }

        return false;
    }
}
