using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Grouping;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Desktop.Views.Projects;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The editor window's shell, the hook list and the project settings view, over a real session and fakes (no <see cref="Application"/> is created).
/// </summary>
public class EditorWindowTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _killed = "OnPlayerKilled";

    private static ListBox HookList(EditorRig rig) => rig.Find<ListBox>("Hook list");

    private static ListBoxItem RowOf(EditorRig rig, string hookName)
    {
        var item = rig.ViewModel.HookList.Items.Single(row => row.Name == hookName);

        return (ListBoxItem)HookList(rig).ItemContainerGenerator.ContainerFromItem(item);
    }

    private static void Select(RadioButton button) =>
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(button).GetPattern(PatternInterface.SelectionItem)).Select();

    private static async Task WaitForSaved(EditorRig rig) => await StaRunner.WaitUntilAsync(() => !rig.Session.IsDirty && !rig.ViewModel.IsBusy);

    [Fact]
    public void The_window_shows_the_hook_list_and_opens_a_tab_on_selection()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var list = HookList(rig);

            // Every hook of the project is listed, the disabled one too, by its unique name and without its type and method.
            Assert.Equal(5, list.Items.Count);
            var texts = WindowHelpers.VisibleTexts(rig.Window).ToList();
            foreach (var name in new[] { _hurt, _init, "InitOxide", _killed, "OnEntitySpawned" })
            {
                Assert.Contains(name, texts);
            }

            Assert.DoesNotContain(WindowHelpers.VisibleTexts(list), static text => text.Contains("::", StringComparison.Ordinal));
            Assert.Contains("5 of 5 hooks", texts);
            Assert.Empty(rig.ViewModel.Tabs);
            Assert.Contains("Select a hook to open its editor.", texts);

            // Selecting a row opens its tab: the shell does that when the list's selection changes.
            RowOf(rig, _hurt).IsSelected = true;
            await rig.SettleAsync();
            Assert.Same(rig.ViewModel.HookList.Items.Single(row => row.Name == _hurt), rig.ViewModel.HookList.SelectedItem);
            var tab = Assert.Single(rig.ViewModel.Tabs);
            Assert.Equal(_hurt, tab.Title);
            Assert.Same(tab, rig.ViewModel.SelectedTab);

            // The tab strip shows it, selected, and the content is the Simple editor, which has the hook's name in its field.
            var strip = rig.Find<ListBox>("Open tabs");
            Assert.Single(strip.Items);
            Assert.Same(tab, strip.SelectedItem);
            texts = WindowHelpers.VisibleTexts(rig.Window).ToList();
            Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Window));
            Assert.Equal(_hurt, rig.Find<TextBox>("Hook name").Text);
            Assert.DoesNotContain("Select a hook to open its editor.", texts);

            // A second hook of another kind gets its own tab, in front.
            RowOf(rig, _init).IsSelected = true;
            await rig.SettleAsync();
            Assert.Equal([_hurt, _init], rig.ViewModel.Tabs.Select(static t => t.Title));
            Assert.Equal(_init, rig.ViewModel.SelectedTab!.Title);
            Assert.Single(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Window));
            Assert.Empty(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Window));
            Assert.Equal(_init, rig.Find<TextBox>("Hook name").Text);
        });
    }

    [Fact]
    public void Without_a_tab_the_pane_says_Pick_something_to_work_on()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var texts = WindowHelpers.VisibleTexts(rig.Window).ToList();
            Assert.Contains("Pick something to work on", texts);
            Assert.Contains("Select a hook to open its editor.", texts);

            RowOf(rig, _hurt).IsSelected = true;
            await rig.SettleAsync();
            texts = WindowHelpers.VisibleTexts(rig.Window).ToList();
            Assert.DoesNotContain("Pick something to work on", texts);
            Assert.DoesNotContain("Select a hook to open its editor.", texts);

            await rig.ViewModel.CloseTabCommand.ExecuteAsync(rig.ViewModel.SelectedTab);
            await rig.SettleAsync();
            Assert.Contains("Pick something to work on", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void Enter_and_double_click_on_a_row_bring_its_tab_to_the_front()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            RowOf(rig, _hurt).IsSelected = true;
            RowOf(rig, _init).IsSelected = true;
            await rig.SettleAsync();
            Assert.Equal(_init, rig.ViewModel.SelectedTab!.Title);

            // The user goes to the other tab; the list still has the Modify hook selected, so selecting it again does nothing: Enter and double click do the job.
            rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
            Assert.Equal(_hurt, rig.ViewModel.SelectedTab.Title);
            Assert.True(KeyInput.Press(RowOf(rig, _init), Key.Enter));
            Assert.Equal(_init, rig.ViewModel.SelectedTab!.Title);

            rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
            var row = RowOf(rig, _init);
            row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent, Source = row });
            Assert.Equal(_init, rig.ViewModel.SelectedTab!.Title);
            Assert.Equal(2, rig.ViewModel.Tabs.Count);
        });
    }

    [Fact]
    public void A_tab_closes_with_its_close_button_and_an_unknown_editor_gets_the_fallback_template()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            RowOf(rig, _hurt).IsSelected = true;
            RowOf(rig, "InitOxide").IsSelected = true;
            await rig.SettleAsync();
            Assert.Single(WindowHelpers.Descendants<InitOxideHookView>(rig.Window));
            Assert.Equal("InitOxide", rig.Find<TextBox>("Hook name").Text);

            // A tab whose content is not one of the editors the templates know.
            var unknown = rig.ViewModel.Tabs[0] with { Content = new object() };
            rig.ViewModel.Tabs[0] = unknown;
            rig.ViewModel.SelectedTab = unknown;
            await rig.SettleAsync();
            Assert.Contains("This tab has no editor view.", WindowHelpers.VisibleTexts(rig.Window));

            WindowHelpers.Click(rig.Find<Button>("Close " + _hurt));
            await rig.SettleAsync();
            Assert.Equal(["InitOxide"], rig.ViewModel.Tabs.Select(static t => t.Title));
            Assert.Equal("InitOxide", rig.ViewModel.SelectedTab!.Title);
            Assert.DoesNotContain("This tab has no editor view.", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void The_hook_list_filters_by_search_kind_and_failed_and_counts_the_disabled_hooks()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var search = rig.Find<TextBox>("Search hooks");

            search.Text = "player";
            await rig.SettleAsync();
            Assert.Equal("player", rig.ViewModel.HookList.SearchText);
            Assert.Equal(3, HookList(rig).Items.Count);
            Assert.Contains("3 of 5 hooks", WindowHelpers.VisibleTexts(rig.Window));
            search.Text = string.Empty;

            // The kind filter offers the real HookKindFilter values.
            var kind = rig.Find<ComboBox>("Filter by kind");
            Assert.Equal([HookKindFilter.All, HookKindFilter.Simple, HookKindFilter.Modify, HookKindFilter.InitializeOxide, HookKindFilter.CSharp], kind.Items.Cast<HookKindFilter>());
            kind.SelectedItem = HookKindFilter.Simple;
            await rig.SettleAsync();
            Assert.Equal(HookKindFilter.Simple, rig.ViewModel.HookList.KindFilter);
            Assert.Equal(3, HookList(rig).Items.Count);
            Assert.Contains("3 of 5 hooks", WindowHelpers.VisibleTexts(rig.Window));
            kind.SelectedItem = HookKindFilter.All;

            var failed = rig.Find<CheckBox>("Show only failed hooks");
            rig.ViewModel.HookList.SetFailedHooks(new HashSet<HookId> { rig.ViewModel.HookList.Items.Single(row => row.Name == _init).Id });
            failed.IsChecked = true;
            await rig.SettleAsync();
            Assert.True(rig.ViewModel.HookList.FailedOnly);
            Assert.Equal([_init], HookList(rig).Items.Cast<HookListItemViewModel>().Select(static row => row.Name));
            Assert.Contains("1 of 5 hooks", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void A_disabled_hook_is_listed_dimmed_with_a_disabled_marker()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();

            static UIElement RowRoot(ListBoxItem row) => (UIElement)VisualTreeHelper.GetChild(WindowHelpers.Descendants<ContentPresenter>(row).First(), 0);
            static bool HasVisibleText(DependencyObject row, string text) => WindowHelpers.Descendants<TextBlock>(row).Any(block => block.IsVisible && block.Text == text);

            var disabled = RowOf(rig, _killed);
            Assert.True(RowRoot(disabled).Opacity < 0.8);
            Assert.True(HasVisibleText(disabled, "disabled"));

            var enabled = RowOf(rig, _hurt);
            Assert.Equal(1.0, RowRoot(enabled).Opacity);
            Assert.False(HasVisibleText(enabled, "disabled"));

            // Enabling the hook through the session undims the row in place.
            rig.ViewModel.ApplyEdit("Enable", project => HookEdits.UpdateSimple(project, rig.ViewModel.HookList.Items.Single(row => row.Name == _killed).Id, hook => hook with { Disabled = false }));
            await rig.SettleAsync();
            Assert.Equal(1.0, RowRoot(RowOf(rig, _killed)).Opacity);
            Assert.False(HasVisibleText(RowOf(rig, _killed), "disabled"));
        });
    }

    [Fact]
    public void Rows_show_their_tags()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.Layered);
            var list = rig.ViewModel.HookList;
            list.SetFailedHooks(new HashSet<HookId> { list.Items.Single(row => row.Name == "OnFlagged").Id });
            await rig.SettleAsync();
            List<string> Texts(string name) => [.. WindowHelpers.VisibleTexts(RowOf(rig, name))];
            TextBlock Label(string name) => WindowHelpers.Descendants<TextBlock>(RowOf(rig, name)).Single(block => block.Name == "Label");
            string[] marks = ["not saved", "disabled", "override", "rust.opj", "custom.opj", "!", "×"];
            string[] Marks(string name) => [.. Texts(name).Where(marks.Contains)];

            // The file is named only on a row from a later layer file.
            Assert.Equal(["!", "×"], Marks("OnFlagged"));
            Assert.Equal(["custom.opj", "override"], Marks("OnShared"));
            Assert.Equal(["custom.opj"], Marks("OnOwn"));
            Assert.Equal(["disabled"], Marks("OnOff"));
            Assert.Empty(Marks("OnModified"));

            Assert.Contains(TextDecorations.Strikethrough[0], Label("OnOff").TextDecorations);
            Assert.Empty(Label("OnOwn").TextDecorations);

            Assert.Contains("S", Texts("OnOwn"));
            Assert.Contains("IL", Texts("OnModified"));
            Assert.Contains("IO", Texts("InitOxide"));

            Assert.True(rig.ViewModel.ApplyEdit("Edit", project => HookEdits.UpdateSimple(project, list.Items.Single(row => row.Name == "OnOwn").Id, hook => hook with { InjectionIndex = 2 })));
            await rig.SettleAsync();
            Assert.Equal(["not saved", "custom.opj"], Marks("OnOwn"));
            Assert.Empty(Marks("OnModified"));

            _ = KeyInput.Press(HookList(rig), Key.S, control: true);
            await WaitForSaved(rig);
            await rig.SettleAsync();
            Assert.Equal(["custom.opj"], Marks("OnOwn"));

            // The header of the tab names the layer file, and the one it overrides.
            rig.ViewModel.OpenHookCommand.Execute(list.Items.Single(row => row.Name == "OnShared").Id);
            await rig.SettleAsync();
            var header = WindowHelpers.VisibleTexts(Assert.Single(WindowHelpers.Descendants<HookHeaderView>(rig.Window))).ToList();
            Assert.Contains("custom.opj", header);
            Assert.Contains("Overrides rust.opj", header);

            rig.ViewModel.OpenHookCommand.Execute(list.Items.Single(row => row.Name == "OnFlagged").Id);
            await rig.SettleAsync();
            header = [.. WindowHelpers.VisibleTexts(Assert.Single(WindowHelpers.Descendants<HookHeaderView>(rig.Window)))];
            Assert.Contains("rust.opj", header);
            Assert.DoesNotContain(header, static text => text.StartsWith("Overrides", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void The_layer_file_filter_is_shown_for_several_files_and_filters_the_list()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.Layered);
            var filter = rig.Find<ComboBox>("Show hooks from layer file");
            Assert.True(filter.IsVisible);
            Assert.Equal(["All layer files", "rust.opj", "custom.opj"], filter.Items.Cast<LayerChoice>().Select(static choice => choice.Text));
            Assert.Contains("All layer files", WindowHelpers.VisibleTexts(filter));

            // A screen reader takes the name of an entry from the entry itself, not from what is drawn.
            filter.IsDropDownOpen = true;
            await rig.SettleAsync();
            Assert.Equal(
                ["All layer files", "rust.opj", "custom.opj"],
                new ComboBoxAutomationPeer(filter).GetChildren().OfType<ItemAutomationPeer>().Select(static item => item.GetName()));
            filter.IsDropDownOpen = false;
            await rig.SettleAsync();

            filter.SelectedIndex = 2;
            await rig.SettleAsync();
            Assert.Equal(["OnOwn", "OnShared"], HookList(rig).Items.Cast<HookListItemViewModel>().Select(static row => row.Name));
            Assert.Contains("2 of 6 hooks", WindowHelpers.VisibleTexts(rig.Window));

            // Opening a hook the filter hides takes it back to every file, and the box says so.
            rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Find(EditorProjects.Layered("x").Layers[0].Manifests[0].Hooks[0].Id)!.Id);
            await rig.SettleAsync();
            Assert.Equal(0, filter.SelectedIndex);
            Assert.Equal(6, HookList(rig).Items.Count);

            using var one = await EditorRig.ShowAsync();
            Assert.DoesNotContain(WindowHelpers.Descendants<ComboBox>(one.Window), static box => AutomationProperties.GetName(box) == "Show hooks from layer file" && box.IsVisible);
        });
    }

    [Fact]
    public void File_rows_are_bold_on_the_strip_colour_and_category_rows_are_muted_with_counts_at_the_right()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.Categorised);
            var list = HookList(rig);
            var dark = rig.Window.Resources.MergedDictionaries.Last();
            static Color Colour(Brush brush) => ((SolidColorBrush)brush).Color;
            ToggleButton Header(string key)
            {
                var group = WindowHelpers.Descendants<Expander>(list).Single(expander => expander.DataContext is CollectionViewGroup { Name: HookGroupName name } && name.Path == key);

                return (ToggleButton)group.Template.FindName("HeaderToggle", group);
            }

            TextBlock Block(ToggleButton header, string text) => WindowHelpers.Descendants<TextBlock>(header).Single(block => block.Text == text);

            var file = Header(EditorProjects.Main);
            var category = Header(HookGroupState.CategoryKey(EditorProjects.Main, "Player"));
            var band = (Border)file.Template.FindName("Band", file);
            Assert.Equal(Colour((Brush)dark["Brush.Strip"]), Colour(band.Background));
            Assert.Equal(FontWeights.SemiBold, Block(file, EditorProjects.Main).FontWeight);
            Assert.Equal(Colour((Brush)dark["Brush.Text"]), Colour(Block(file, EditorProjects.Main).Foreground));
            Assert.Equal(FontWeights.Normal, Block(category, "Player").FontWeight);
            Assert.Equal(Colour((Brush)dark["Brush.TextMuted"]), Colour(Block(category, "Player").Foreground));

            foreach (var (header, count) in new[] { (file, "5"), (category, "3") })
            {
                var number = Block(header, count);
                var right = number.TranslatePoint(new Point(number.ActualWidth, 0), header).X;
                Assert.InRange(header.ActualWidth - right, 0, 16);
            }
        });
    }

    [Fact]
    public void Ctrl_S_Ctrl_Z_and_F5_invoke_the_commands()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var list = HookList(rig);
            Assert.True(rig.ViewModel.PatchRun.RunCommand.CanExecute(null));

            // Ctrl+Z undoes an edit made through the session; Ctrl+Y does it again.
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            Assert.True(rig.Session.IsDirty);
            Assert.True(KeyInput.Press(list, Key.Z, control: true));
            Assert.False(rig.Session.IsDirty);
            Assert.Equal("Rust (Oxide)", rig.Session.Project.Name);
            Assert.True(KeyInput.Press(list, Key.Y, control: true));
            Assert.Equal("Edited", rig.Session.Project.Name);

            // Ctrl+S saves it: the file has the new name.
            Assert.True(KeyInput.Press(list, Key.S, control: true));
            await WaitForSaved(rig);
            var saved = await ProjectSession.OpenAsync(rig.Session.FilePath!, CancellationToken.None);
            Assert.Equal("Edited", saved.Project.Name);

            // F5 runs the patch through the runner, with ILVerify on.
            Assert.Empty(rig.Runner.Requests);
            Assert.True(KeyInput.Press(list, Key.F5));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1);
            Assert.True(rig.Runner.Requests[0].Verify);

            // Z without Ctrl is not a shortcut.
            Assert.False(KeyInput.Press(list, Key.Z));
            Assert.Equal("Edited", rig.Session.Project.Name);
        });
    }

    [Fact]
    public void F5_does_nothing_while_the_patch_run_is_disabled_and_the_button_says_why()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(withOxideCore: false);
            var patch = rig.Find<Button>("Patch");
            Assert.NotNull(rig.ViewModel.PatchRun.DisabledReason);
            Assert.False(patch.IsEnabled);
            Assert.Equal(rig.ViewModel.PatchRun.DisabledReason, patch.ToolTip);

            _ = KeyInput.Press(HookList(rig), Key.F5);
            await rig.SettleAsync();
            Assert.Empty(rig.Runner.Requests);

            // The reason goes away when the file appears and the window is activated (the button follows the view-model).
            await File.WriteAllBytesAsync(Path.Combine(rig.GameFolder, "Oxide.Core.dll"), [1]);
            rig.ViewModel.Refresh();
            await rig.SettleAsync();
            Assert.True(patch.IsEnabled);
        });
    }

    [Fact]
    public void The_top_bar_has_a_Verify_button_that_runs_and_is_no_toggle()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var verify = rig.Find<Button>("Verify");
            Assert.True(verify.IsVisible && verify.IsEnabled);
            Assert.Same(rig.ViewModel.PatchRun.VerifyCommand, verify.Command);
            Assert.Equal("Runs everything, checks the result and writes nothing (F7)", verify.ToolTip);
            Assert.Contains("Verify", WindowHelpers.Descendants<TextBlock>(verify).Select(static text => text.Text));
            Assert.DoesNotContain(WindowHelpers.Descendants<ToggleButton>(rig.Window), static toggle => AutomationProperties.GetName(toggle).StartsWith("Verify", StringComparison.Ordinal));

            // It verifies and writes nothing, also when a patch is not to verify.
            Assert.True(rig.ViewModel.ApplyEdit("Do not verify", static project => project with { VerifyWhenPatching = false }));
            WindowHelpers.Click(verify);
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1);
            await rig.SettleAsync();
            Assert.Equal(PatchWriteMode.DryRun, rig.Runner.Requests[0].WriteMode);
            Assert.True(rig.Runner.Requests[0].Verify);

            WindowHelpers.Click(rig.Find<Button>("Patch"));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 2);
            Assert.Equal(PatchWriteMode.InPlace, rig.Runner.Requests[1].WriteMode);
            Assert.False(rig.Runner.Requests[1].Verify);
        });
    }

    [Fact]
    public void The_setting_is_a_check_box_in_the_project_settings()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await rig.OpenSettingsAsync();

            var box = rig.Find<CheckBox>("Verify when patching");
            Assert.True(box.IsVisible);
            Assert.True(box.IsChecked);
            Assert.Equal("Verify when patching", box.Content);
            Assert.Contains(
                "Runs ILVerify on the result. A method that a hook breaks keeps its original code instead of being written. The Verify button always checks, whatever is chosen here.",
                WindowHelpers.VisibleTexts(rig.Window));

            ((IToggleProvider)new CheckBoxAutomationPeer(box).GetPattern(PatternInterface.Toggle)).Toggle();
            await rig.SettleAsync();
            Assert.False(rig.Session.Project.VerifyWhenPatching);
            Assert.False(box.IsChecked);

            rig.ViewModel.UndoCommand.Execute(null);
            await rig.SettleAsync();
            Assert.True(rig.Session.Project.VerifyWhenPatching);
            Assert.True(box.IsChecked);
        });
    }

    [Fact]
    public void Ctrl_Z_inside_a_focused_text_box_does_not_undo_the_session()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));

            // The search box has the text the user typed; Ctrl+Z (and Ctrl+Y) are the text box's own business there.
            var search = rig.Find<TextBox>("Search hooks");
            search.Focus();
            search.Text = "abc";
            KeyInput.Press(search, Key.Z, control: true);
            KeyInput.Press(search, Key.Y, control: true);
            await rig.SettleAsync();
            Assert.Equal("Edited", rig.Session.Project.Name);
            Assert.True(rig.Session.CanUndo);
            Assert.False(rig.Session.CanRedo);

            // The same in a text box of the settings view.
            await rig.OpenSettingsAsync();
            var name = rig.Find<TextBox>("Project name");
            KeyInput.Press(name, Key.Z, control: true);
            Assert.Equal("Edited", rig.Session.Project.Name);
            Assert.True(rig.Session.CanUndo);

            // Anywhere else in the window it is the shell's undo.
            Assert.True(KeyInput.Press(HookList(rig), Key.Z, control: true));
            Assert.Equal("Rust (Oxide)", rig.Session.Project.Name);
        });
    }

    [Fact]
    public void Ctrl_F_focuses_the_search_box_and_Escape_clears_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var search = rig.Find<TextBox>("Search hooks");
            Assert.NotSame(search, Keyboard.FocusedElement);

            Assert.True(KeyInput.Press(HookList(rig), Key.F, control: true));
            await rig.SettleAsync();
            Assert.Same(search, FocusManager.GetFocusedElement(rig.Window));

            search.Text = "kill";
            await rig.SettleAsync();
            Assert.Single(HookList(rig).Items.Cast<HookListItemViewModel>(), static row => !row.IsFilteredOut);

            Assert.True(KeyInput.Press(search, Key.Escape));
            await rig.SettleAsync();
            Assert.Equal(string.Empty, search.Text);
            Assert.Equal(string.Empty, rig.ViewModel.HookList.SearchText);
            Assert.Equal(5, HookList(rig).Items.Count);

            // Escape elsewhere does nothing while the patch drawer is closed (see PatchRunDrawerTests for the drawer).
            Assert.False(KeyInput.Press(HookList(rig), Key.Escape));
        });
    }

    [Fact]
    public void The_menu_has_the_commands_of_the_mockup_and_keeps_Save_and_Undo()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var menu = rig.Find<MenuItem>("Main menu");
            Assert.Equal(
                ["Verify", "Patch", "Show patch log", "Check for game update", "-", "Save", "Save as", "Generate docs", "Export legacy .opj", "-", "Undo", "Redo", "-", "Project settings", "Close project"],
                menu.Items.Cast<object>().Select(static entry => entry is MenuItem item ? AutomationProperties.GetName(item) : "-"));

            var items = menu.Items.OfType<MenuItem>().ToDictionary(static item => AutomationProperties.GetName(item));
            Assert.Equal(
                ["_Verify (writes nothing)", "_Patch", "Show patch log", "Check for game update", "Save", "Save as…", "_Generate docs…", "Export legacy .opj…", "Undo", "Redo", "Project settings", "Close project"],
                menu.Items.OfType<MenuItem>().Select(static item => (string)item.Header));
            Assert.Same(rig.ViewModel.PatchRun.VerifyCommand, items["Verify"].Command);
            Assert.Same(rig.ViewModel.PatchRun.RunCommand, items["Patch"].Command);
            Assert.Same(rig.ViewModel.CheckForGameUpdateCommand, items["Check for game update"].Command);
            Assert.Same(rig.ViewModel.SaveCommand, items["Save"].Command);
            Assert.Same(rig.ViewModel.SaveAsCommand, items["Save as"].Command);
            Assert.Same(rig.ViewModel.GenerateDocsCommand, items["Generate docs"].Command);
            Assert.Same(rig.ViewModel.ExportLegacyCommand, items["Export legacy .opj"].Command);
            Assert.Same(rig.ViewModel.UndoCommand, items["Undo"].Command);
            Assert.Same(rig.ViewModel.RedoCommand, items["Redo"].Command);
            Assert.Same(rig.ViewModel.OpenSettingsCommand, items["Project settings"].Command);
            Assert.Same(rig.ViewModel.CloseCommand, items["Close project"].Command);
            foreach (var (name, gesture) in new[] { ("Verify", "F7"), ("Patch", "F5"), ("Save", "Ctrl+S"), ("Undo", "Ctrl+Z"), ("Redo", "Ctrl+Y"), ("Project settings", "Ctrl+,"), ("Close project", "Ctrl+W") })
            {
                Assert.Equal(gesture, items[name].InputGestureText);
            }

            // The menu is not the window's main menu: Alt and F10 stay free.
            Assert.False(WindowHelpers.Descendants<Menu>(rig.Window).Single().IsMainMenu);

            static void Invoke(MenuItem item) => ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();

            // Undo is disabled until there is something to undo (the items follow their commands once the menu is open), and a click runs the command.
            menu.IsSubmenuOpen = true;
            await rig.SettleAsync();
            Assert.False(items["Undo"].IsEnabled);
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            await rig.SettleAsync();
            Assert.True(items["Undo"].IsEnabled);
            Invoke(items["Undo"]);
            await StaRunner.WaitUntilAsync(() => rig.Session.Project.Name == "Rust (Oxide)");

            // The patch log is reached before there is a run too.
            var drawer = (PatchRunDrawer)rig.Window.FindName("PatchDrawer");
            menu.IsSubmenuOpen = true;
            await rig.SettleAsync();
            Assert.True(items["Show patch log"].IsEnabled);
            Invoke(items["Show patch log"]);
            await StaRunner.WaitUntilAsync(() => drawer.IsOpen);
            Assert.Equal(PatchDrawerTab.Log, drawer.SelectedTab);

            menu.IsSubmenuOpen = true;
            await rig.SettleAsync();
            Invoke(items["Project settings"]);
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.SelectedTab?.Id == TabId.Settings);

            // The keys the menu names: Ctrl+, opens the settings and Ctrl+W closes the project.
            await rig.ViewModel.CloseTabCommand.ExecuteAsync(rig.ViewModel.SelectedTab);
            await rig.SettleAsync();
            Assert.True(KeyInput.Press(HookList(rig), Key.OemComma, control: true));
            await rig.SettleAsync();
            Assert.Equal(TabId.Settings, rig.ViewModel.SelectedTab!.Id);

            Assert.False(rig.Session.IsDirty);
            Assert.True(KeyInput.Press(HookList(rig), Key.W, control: true));
            await StaRunner.WaitUntilAsync(() => rig.Windows.Closed.Count == 1);
        });
    }

    [Fact]
    public void Clicking_the_project_chip_closes_the_project_through_the_same_questions()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var chip = rig.Find<Button>("Close project");
            Assert.Equal("Close project", chip.ToolTip);
            Assert.Same(rig.ViewModel.CloseCommand, chip.Command);
            Assert.Contains("Rust (Oxide)", WindowHelpers.VisibleTexts(chip));

            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            rig.Dialogs.SaveAnswer = SaveChoice.Cancel;
            WindowHelpers.Click(chip);
            await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 1 && !rig.ViewModel.IsBusy);
            Assert.Empty(rig.Windows.Closed);

            rig.Dialogs.SaveAnswer = SaveChoice.Discard;
            WindowHelpers.Click(chip);
            await StaRunner.WaitUntilAsync(() => rig.Windows.Closed.Count == 1);
            Assert.Equal(2, rig.Dialogs.SaveQuestions.Count);
        });
    }

    [Fact]
    public void The_chip_is_hidden_until_there_is_news_and_then_opens_Problems_or_starts_Verify()
    {
        StaRunner.RunAsync(async () =>
        {
            static async Task FlagAsync(EditorRig rig)
            {
                var id = rig.ViewModel.HookList.Items.Single(row => row.Name == _hurt).Id;
                Assert.True(rig.ViewModel.ApplyEdit("Flag", project => HookEdits.UpdateSimple(project, id, hook => hook with { Flagged = true })));
                await rig.SettleAsync();
            }

            using var rig = await EditorRig.ShowAsync();
            var drawer = (PatchRunDrawer)rig.Window.FindName("PatchDrawer");
            var chip = (Button)rig.Window.FindName("StatusChip");

            // Nothing ran and nothing is flagged: there is nothing to say.
            Assert.False(chip.IsVisible);

            // A flagged hook is news.
            await FlagAsync(rig);
            Assert.True(chip.IsVisible);
            Assert.Contains("1 hook needs review", WindowHelpers.VisibleTexts(chip));
            Assert.Equal("1 hook needs review. Open the update review", chip.ToolTip);
            Assert.Equal(chip.ToolTip, AutomationProperties.GetHelpText(chip));

            // It is about review only: a click opens the review and runs nothing, before a run and after one.
            WindowHelpers.Click(chip);
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.SelectedTab?.Id == TabId.UpdateReview);
            Assert.Empty(rig.Runner.Requests);
            Assert.False(drawer.IsOpen);

            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            drawer.Close();
            await rig.SettleAsync();
            Assert.Equal("1 hook needs review", AutomationProperties.GetName(chip));
            WindowHelpers.Click(chip);
            await rig.SettleAsync();
            Assert.False(drawer.IsOpen);

            // Without Oxide.Core the review can still be opened.
            using var without = await EditorRig.ShowAsync(withOxideCore: false);
            await FlagAsync(without);
            var other = (Button)without.Window.FindName("StatusChip");
            Assert.True(other.IsEnabled);
            WindowHelpers.Click(other);
            await StaRunner.WaitUntilAsync(() => without.ViewModel.SelectedTab?.Id == TabId.UpdateReview);
        });
    }

    [Fact]
    public void The_status_bar_counts_on_the_left_and_says_the_message_and_Oxide_Core_on_the_right()
    {
        StaRunner.RunAsync(async () =>
        {
            static Project FourHooks(string game) => new("Corpus", game, null,
            [
                new Layer("main", LayerRole.Custom, false, "build-1",
                [
                    new Manifest(
                        EditorProjects.Main,
                        [
                            EditorProjects.Simple("OnPlayerHurt", EditorProjects.Main, "BasePlayer"),
                            EditorProjects.Modify("OnPlayerInit", EditorProjects.Main, "BasePlayer"),
                            EditorProjects.InitOxide("InitOxide", EditorProjects.Main, "ServerMgr"),
                            EditorProjects.Simple("OnPlayerKilled", EditorProjects.Main, "BasePlayer", disabled: true),
                        ],
                        [],
                        []),
                ]),
            ]);

            using var rig = await EditorRig.ShowAsync(FourHooks);
            var body = (FrameworkElement)rig.Window.FindName("EditorBody");
            var counts = (TextBlock)rig.Window.FindName("StatusCounts");
            var core = (TextBlock)rig.Window.FindName("StatusOxideCore");
            double Left(FrameworkElement element) => element.TranslatePoint(default, body).X;
            double Right(FrameworkElement element) => Left(element) + element.ActualWidth;

            Assert.Equal("Corpus · 4 hooks · 0 modifiers · 0 fields", counts.Text);
            Assert.Equal("Oxide.Core found", core.Text);
            Assert.Equal(12, Left(counts), 0.5);
            Assert.Equal(body.ActualWidth - 12, Right(core), 0.5);

            // What the last command said sits at the right, before Oxide.Core.
            Assert.False(rig.ViewModel.ApplyEdit("Refuse", static _ => throw new InvalidOperationException("The layer is read-only.")));
            await rig.SettleAsync();
            var error = (TextBlock)rig.Window.FindName("StatusError");
            Assert.True(Left(error) >= Right(counts));
            Assert.Equal(12, Left(core) - Right(error), 0.5);

            using var without = await EditorRig.ShowAsync(FourHooks, withOxideCore: false);
            Assert.Equal("Oxide.Core not found", ((TextBlock)without.Window.FindName("StatusOxideCore")).Text);
        });
    }

    [Fact]
    public void The_top_bar_has_the_project_the_breadcrumb_and_the_actions_and_the_status_bar_has_the_status_also_in_a_small_window()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var body = (FrameworkElement)rig.Window.FindName("EditorBody");
            var breadcrumb = (TextBlock)rig.Window.FindName("Breadcrumb");
            var status = (Button)rig.Window.FindName("StatusChip");
            double Left(FrameworkElement element) => element.TranslatePoint(default, body).X;
            Assert.Equal(string.Empty, breadcrumb.Text);

            RowOf(rig, _hurt).IsSelected = true;
            await rig.SettleAsync();
            Assert.Equal("Assembly-CSharp › BasePlayer › Hurt(Single, String)", breadcrumb.Text);
            Assert.Equal(11, breadcrumb.FontSize);
            Assert.Same(rig.Window.FindResource("Font.Mono"), breadcrumb.FontFamily);
            Assert.Equal(TextTrimming.CharacterEllipsis, breadcrumb.TextTrimming);

            FrameworkElement[] bar = [rig.Find<MenuItem>("Main menu"), rig.Find<Button>("Close project"), breadcrumb, rig.Find<Button>("Verify"), rig.Find<Button>("Patch")];
            Assert.Equal(bar.Select(Left).Order(), bar.Select(Left));

            // The longest status, a long name, the narrowest window: the actions stay whole, the texts are cut.
            var hurt = rig.ViewModel.HookList.Items.Single(row => row.Name == _hurt).Id;
            var init = rig.ViewModel.HookList.Items.Single(row => row.Name == _init).Id;
            rig.Runner.Result = new PatchRunResult(new PatchReport([new HookResult(hurt, _hurt, HookOutcome.Failed, "boom", EditorProjects.Main), new HookResult(init, _init, HookOutcome.Failed, "bang", EditorProjects.Main)], []), TimeSpan.FromMilliseconds(3));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            Assert.True(rig.ViewModel.ApplyEdit("Flag", project => HookEdits.UpdateSimple(project, hurt, hook => hook with { Flagged = true })));
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "A project with a name that is much too long for the bar" }));
            rig.Window.Width = rig.Window.MinWidth;
            await rig.SettleAsync();

            Assert.True(status.IsVisible);
            Assert.Equal("2 failed · 1 hook needs review (before your last edit)", AutomationProperties.GetName(status));
            var patch = rig.Find<Button>("Patch");
            var verify = rig.Find<Button>("Verify");
            Assert.Equal(body.ActualWidth - 10, Left(patch) + patch.ActualWidth, 0.5);
            Assert.True(Left(verify) + verify.ActualWidth <= Left(patch));
            var project = rig.Find<Button>("Close project");
            Assert.True(Left(project) + project.ActualWidth <= Left(verify));

            // The status is in the status bar, before the counts.
            var counts = (TextBlock)rig.Window.FindName("StatusCounts");
            Assert.True(status.TranslatePoint(default, body).Y > patch.TranslatePoint(default, body).Y + patch.ActualHeight);
            Assert.True(Left(status) + status.ActualWidth <= Left(counts) + 0.5);
            Assert.True(status.ActualWidth > 100, $"The status is {status.ActualWidth} wide.");
        });
    }

    [Fact]
    public void The_project_chip_shows_the_dirty_marker_after_an_edit_and_not_after_save()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var marker = rig.Find<TextBlock>("Unsaved changes");
            Assert.False(marker.IsVisible);
            Assert.Contains("Rust (Oxide)", WindowHelpers.VisibleTexts(rig.Window));
            Assert.Equal("Rust (Oxide)", rig.Window.Title);

            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            await rig.SettleAsync();
            Assert.True(marker.IsVisible);
            Assert.Equal("●", marker.Text);
            Assert.Contains("Edited", WindowHelpers.VisibleTexts(rig.Window));
            Assert.Equal("Edited*", rig.Window.Title);

            await rig.ViewModel.SaveCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.False(marker.IsVisible);
            Assert.Equal("Edited", rig.Window.Title);
        });
    }

    [Fact]
    public void The_status_bar_shows_the_error_the_notice_and_the_busy_indication()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var busy = rig.Find<ProgressBar>("Working");
            Assert.False(busy.IsVisible);
            Assert.DoesNotContain("The layer is read-only.", WindowHelpers.VisibleTexts(rig.Window));

            Assert.False(rig.ViewModel.ApplyEdit("Refuse", static _ => throw new InvalidOperationException("The layer is read-only.")));
            await rig.SettleAsync();
            Assert.Contains("The layer is read-only.", WindowHelpers.VisibleTexts(rig.Window));

            // A command that waits for the user (the question about unsaved changes) keeps the shell busy.
            var gate = new TaskCompletionSource();
            rig.Dialogs.SaveAnswer = SaveChoice.Cancel;
            rig.Dialogs.SaveGate = gate.Task;
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            var closing = rig.ViewModel.CloseCommand.ExecuteAsync(null);
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.IsBusy);
            await rig.SettleAsync();
            Assert.True(busy.IsVisible);
            Assert.True(busy.IsIndeterminate);

            gate.SetResult();
            await closing;
            await rig.SettleAsync();
            Assert.False(busy.IsVisible);
        });
    }

    [Fact]
    public void The_settings_rail_button_opens_the_settings_tab_and_committing_a_name_is_one_undoable_edit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var hooks = rig.Find<RadioButton>("Hooks");
            var button = rig.Find<Button>("Project settings");
            Assert.Equal("Project settings", button.ToolTip);
            Assert.Same(rig.ViewModel.OpenSettingsCommand, button.Command);
            Assert.Empty(WindowHelpers.Descendants<ProjectSettingsView>(rig.Window));

            // A tab like any other: the hook list stays beside it.
            await rig.OpenSettingsAsync();
            var view = WindowHelpers.Descendants<ProjectSettingsView>(rig.Window).Single();
            Assert.True(view.IsVisible);
            Assert.True(hooks.IsChecked);
            Assert.True(HookList(rig).IsVisible);
            Assert.Equal(TabId.Settings, rig.ViewModel.SelectedTab!.Id);
            Assert.Contains("Project settings", WindowHelpers.VisibleTexts(rig.Find<ListBox>("Open tabs")));
            Assert.Same(rig.ViewModel.Settings, view.DataContext);

            var name = rig.Find<TextBox>("Project name");
            Assert.Equal("Rust (Oxide)", name.Text);

            // Typing changes the pending value only.
            name.Text = "Renamed";
            Assert.Equal("Renamed", rig.ViewModel.Settings.Name);
            Assert.Equal("Rust (Oxide)", rig.Session.Project.Name);
            Assert.False(rig.Session.IsDirty);

            // Losing the focus commits it: one edit.
            name.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, name));
            Assert.Equal("Renamed", rig.Session.Project.Name);
            Assert.True(rig.Session.IsDirty);

            // Enter commits too.
            name.Text = "Again";
            _ = KeyInput.Press(name, Key.Enter);
            Assert.Equal("Again", rig.Session.Project.Name);

            // Two commits, two undo steps, and nothing else on the stack.
            Assert.True(rig.Session.Undo());
            Assert.Equal("Renamed", rig.Session.Project.Name);
            Assert.True(rig.Session.Undo());
            Assert.Equal("Rust (Oxide)", rig.Session.Project.Name);
            Assert.False(rig.Session.CanUndo);

            // The view follows the project again (an undo reloads the fields).
            await rig.SettleAsync();
            Assert.Equal("Rust (Oxide)", name.Text);

            WindowHelpers.Click(rig.Find<Button>("Close Project settings"));
            await rig.SettleAsync();
            Assert.Empty(rig.ViewModel.Tabs);
            Assert.Empty(WindowHelpers.Descendants<ProjectSettingsView>(rig.Window));
        });
    }

    [Fact]
    public void Ctrl_S_in_a_settings_field_saves_the_text_that_is_still_pending_in_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await rig.OpenSettingsAsync();
            var name = rig.Find<TextBox>("Project name");

            // The user types and, without leaving the field, presses Ctrl+S: the name is committed (one edit) and then saved.
            name.Text = "Typed, not committed";
            Assert.Equal("Rust (Oxide)", rig.Session.Project.Name);
            Assert.True(KeyInput.Press(name, Key.S, control: true));
            await WaitForSaved(rig);

            var saved = await ProjectSession.OpenAsync(rig.Session.FilePath!, CancellationToken.None);
            Assert.Equal("Typed, not committed", saved.Project.Name);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void The_settings_view_shows_the_errors_next_to_the_fields_and_the_Oxide_Core_placeholder()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            await rig.OpenSettingsAsync();
            var view = WindowHelpers.Descendants<ProjectSettingsView>(rig.Window).Single();
            var core = rig.Find<TextBox>("Oxide.Core path");
            Assert.Equal(string.Empty, core.Text);
            Assert.Contains(rig.ViewModel.Settings.OxideCorePlaceholder, WindowHelpers.VisibleTexts(view));
            Assert.Equal(rig.GameFolder, rig.Find<TextBox>("Game folder").Text);

            // A game folder that does not exist: found on commit, shown next to the field; nothing is applied.
            var folder = rig.Find<TextBox>("Game folder");
            folder.Text = Path.Combine(rig.Temp.Path, "no-such-folder");
            folder.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, folder));
            await rig.SettleAsync();
            Assert.Equal("Folder does not exist.", rig.ViewModel.Settings.GameFolderError);
            Assert.Contains("Folder does not exist.", WindowHelpers.VisibleTexts(view));
            Assert.Equal(rig.GameFolder, rig.Session.Project.TargetDirectory);

            // The placeholder goes when there is text; the Oxide.Core error shows when the file is not there.
            folder.Text = rig.GameFolder;
            core.Text = "missing.dll";
            core.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, core));
            await rig.SettleAsync();
            Assert.DoesNotContain(rig.ViewModel.Settings.OxideCorePlaceholder, WindowHelpers.VisibleTexts(view));
            Assert.Equal("Oxide.Core.dll was not found there.", rig.ViewModel.Settings.OxideCorePathError);
            Assert.Contains("Oxide.Core.dll was not found there.", WindowHelpers.VisibleTexts(view));

            // Both Browse buttons run the view-model's commands (the picker is cancelled: nothing changes).
            Assert.Same(rig.ViewModel.Settings.BrowseGameFolderCommand, rig.Find<Button>("Browse for the game folder").Command);
            Assert.Same(rig.ViewModel.Settings.BrowseOxideCoreCommand, rig.Find<Button>("Browse for Oxide.Core.dll").Command);
        });
    }

    [Fact]
    public void The_hook_list_is_virtualized()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(game => EditorProjects.Many(game, 2000));
            var list = HookList(rig);
            Assert.Equal(2000, rig.ViewModel.HookList.Items.Count);
            Assert.Equal(2000, list.Items.Count);
            Assert.Contains("2000 of 2000 hooks", WindowHelpers.VisibleTexts(rig.Window));

            // Only the rows that are near the viewport have a container (the list is grouped, and the grouping keeps the virtualization).
            var containers = WindowHelpers.Descendants<ListBoxItem>(list).Count();
            Assert.InRange(containers, 1, 150);

            // Searching to a few rows, then back, keeps it that way.
            rig.ViewModel.HookList.SearchText = "Hook0007";
            await rig.SettleAsync();
            Assert.Single(list.Items.Cast<HookListItemViewModel>(), static row => !row.IsFilteredOut);
            rig.ViewModel.HookList.SearchText = string.Empty;
            await rig.SettleAsync();
            Assert.Equal(2000, list.Items.Count);
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 150);

            // A row far down the list can be brought into view (the selection scrolls to its row).
            var last = rig.ViewModel.HookList.Items[^1];
            rig.ViewModel.HookList.SelectedItem = last;
            await rig.SettleAsync();
            Assert.Contains(WindowHelpers.Descendants<ListBoxItem>(list), row => ReferenceEquals(row.DataContext, last));
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 150);
        });
    }

    [Fact]
    public void No_binding_errors_are_reported_in_any_view()
    {
        StaRunner.RunAsync(async () =>
        {
            // Attached before the window exists: its bindings are evaluated while it loads.
            using var listener = new BindingErrorListener();
            using var rig = await EditorRig.ShowAsync();

            // Non-vacuous: the views drew their data.
            Assert.Equal(5, HookList(rig).Items.Count);
            Assert.Contains("5 of 5 hooks", WindowHelpers.VisibleTexts(rig.Window));
            Assert.Contains("Rust (Oxide)", WindowHelpers.VisibleTexts(rig.Window));

            // The list: filters, every kind of row, a failed row, a tab of each kind, the fallback and a closed tab.
            rig.ViewModel.HookList.SearchText = "x";
            await rig.SettleAsync();
            rig.ViewModel.HookList.SearchText = string.Empty;
            rig.ViewModel.HookList.KindFilter = HookKindFilter.Modify;
            await rig.SettleAsync();
            rig.ViewModel.HookList.KindFilter = HookKindFilter.All;
            rig.ViewModel.HookList.FailedOnly = true;
            await rig.SettleAsync();
            rig.ViewModel.HookList.FailedOnly = false;
            rig.ViewModel.HookList.SetFailedHooks(new HashSet<HookId> { rig.ViewModel.HookList.Items[0].Id });
            foreach (var row in rig.ViewModel.HookList.Items.ToList())
            {
                rig.ViewModel.OpenHookCommand.Execute(row.Id);
                await rig.SettleAsync();
            }

            Assert.Equal(5, rig.ViewModel.Tabs.Count);
            rig.ViewModel.Tabs[0] = rig.ViewModel.Tabs[0] with { Content = new object() };
            rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
            await rig.SettleAsync();
            rig.ViewModel.CloseTabCommand.Execute(rig.ViewModel.Tabs[1]);
            rig.ViewModel.CloseTabCommand.Execute(rig.ViewModel.Tabs[0]);
            rig.ViewModel.SelectedTab = null;
            await rig.SettleAsync();

            // The shell: dirty and clean, an error, a busy command, a patch run with a failure, the menu opened.
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Edited" }));
            Assert.False(rig.ViewModel.ApplyEdit("Refuse", static _ => throw new InvalidOperationException("Refused.")));
            await rig.SettleAsync();
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = true;
            await rig.SettleAsync();
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = false;
            var hurt = rig.ViewModel.HookList.Items[0].Id;
            rig.Runner.Result = new PatchRunResult(new PatchReport([new HookResult(hurt, _hurt, HookOutcome.Failed, "boom", EditorProjects.Main)], []), TimeSpan.FromMilliseconds(3));
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            rig.ViewModel.UndoCommand.Execute(null);
            await rig.SettleAsync();

            // The patch drawer and the status chip in every state: empty, running, done with failures and diagnostics, stale, an error, cancelled, clean.
            await PatchRunDrawerTests.ExerciseDrawerAsync(rig);

            // The settings view: shown, with an error and with a change that reloads the fields.
            await rig.OpenSettingsAsync();
            rig.ViewModel.Settings.GameFolder = Path.Combine(rig.Temp.Path, "none");
            rig.ViewModel.Settings.Commit();
            await rig.SettleAsync();
            rig.ViewModel.Settings.GameFolder = rig.GameFolder;
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Other name" }));
            await rig.SettleAsync();
            Assert.Equal("Other name", rig.Find<TextBox>("Project name").Text);
            await rig.ViewModel.CloseTabCommand.ExecuteAsync(rig.ViewModel.SelectedTab);
            await rig.SettleAsync();

            // The hook editors and the original-IL viewer in every state, the read-only and detached banners included.
            await HookEditorViewTests.ExerciseEditorViewsAsync();

            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void Every_interactive_element_has_an_automation_name()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            RowOf(rig, _hurt).IsSelected = true;
            await rig.SettleAsync();

            // The settings view is built when its tab is shown.
            await rig.OpenSettingsAsync();

            var interactive = WindowHelpers.Descendants<Control>(rig.Window)
                .Where(static control => control is Button or TextBox or ToggleButton or ComboBox or ListBox or ListBoxItem or MenuItem or ProgressBar && !IsPartOfFluentTemplate(control))
                .ToList();

            // The names this step's controls are expected to have: the menu, the top bar, the rail, the list, the tab strip, the settings fields.
            var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
            foreach (var expected in new[]
            {
                "Main menu", "Close project", "Verify", "Patch", "Hooks", "Project settings", "Search hooks", "Filter by kind", "Show only failed hooks", "Hook list", "Open tabs",
                "Close " + _hurt, "Close Project settings", "Project name", "Add layer file", "New layer file", "Apply main.opj earlier", "Apply main.opj later", "Remove main.opj from the project", "Game folder", "Oxide.Core path", "Browse for the game folder", "Browse for Oxide.Core.dll", "Working",
            })
            {
                Assert.Contains(expected, names);
            }

            Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} has no automation name."));
        });
    }

    // The parts inside the template of a Fluent control (the scroll bar's buttons, the clear button of a text box, the toggle of a combo box) are the framework's, not ours.
    private static bool IsPartOfFluentTemplate(DependencyObject element)
    {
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
