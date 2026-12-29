using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The header of a hook's tab: what it shows about the hook, and what it does with it (flag, delete, change its type, save).
/// </summary>
public class HookHeaderViewTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _initOxide = "InitOxide";
    private const string _flag = "Flag for review: a patch run skips it";
    private const string _clearFlag = "Clear the flag: the position is right";
    private const string _askDelete = "Delete hook…";

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static async Task<T> OpenAsync<T>(EditorRig rig, string name)
        where T : HookEditorViewModel
    {
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
        await rig.SettleAsync();

        return Assert.IsType<T>(rig.ViewModel.SelectedTab!.Content);
    }

    private static HookDefinition? HookOf(EditorRig rig, string name) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).SingleOrDefault(hook => hook.Name == name);

    private static HookHeaderView Header(EditorRig rig) => Assert.Single(WindowHelpers.Descendants<HookHeaderView>(rig.Window));

    private static List<string> HeaderTexts(EditorRig rig) => WindowHelpers.VisibleTexts(Header(rig)).ToList();

    private static List<string> VisibleButtons(DependencyObject root) =>
        WindowHelpers.Descendants<Button>(root).Where(static button => button.IsVisible).Select(static button => AutomationProperties.GetName(button)).ToList();

    private static Border DeleteBar(EditorRig rig) => rig.Find<Border>("Delete bar");

    // A click as the control sees it: it toggles, raises Click and runs its command. UI Automation's select of a radio button does none of the last two.
    private static void Click(RadioButton button) => _ = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    [Fact]
    public void The_header_shows_badge_name_method_and_the_layer()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

            var texts = HeaderTexts(rig);
            Assert.Contains("S", texts);
            Assert.Contains(_hurt, texts);
            Assert.Contains("BasePlayer.Hurt(Single, String) · Assembly-CSharp.dll", texts);
            Assert.Contains("main.opj", texts);

            // The header is above the code and the configuration, over the whole width of the tab, and not part of the editor.
            var tab = Assert.Single(WindowHelpers.Descendants<HookEditorTabView>(rig.Window));
            var header = Header(rig);
            Assert.Equal(tab.ActualWidth, header.ActualWidth, 1.0);
            var editor = Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Window));
            var pane = Assert.Single(WindowHelpers.Descendants<MethodCodePaneView>(rig.Window));
            var bottom = header.TranslatePoint(new Point(0, header.ActualHeight), tab).Y;
            Assert.True(editor.TranslatePoint(default, tab).Y >= bottom);
            Assert.True(pane.TranslatePoint(default, tab).Y >= bottom);

            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.Contains("IL", HeaderTexts(rig));
        });
    }

    [Fact]
    public void The_header_has_flag_and_delete_and_no_duplicate()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

            Assert.Equal([_flag, _askDelete, "Save hook"], VisibleButtons(Header(rig)));
        });
    }

    [Fact]
    public void The_delete_bar_marks_its_question_and_has_the_note_beside_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            rig.Window.Width = 1440;
            editor.AskToDeleteCommand.Execute(null);
            await rig.SettleAsync();

            var blocks = WindowHelpers.Descendants<TextBlock>(DeleteBar(rig)).Where(static block => block.IsVisible).ToList();
            var mark = Assert.Single(blocks, static block => block.Text == "!");
            var question = Assert.Single(blocks, static block => block.Text == "Delete OnPlayerHurt?");
            var note = Assert.Single(blocks, block => block.Text == editor.DeleteNote);
            Point At(TextBlock block) => block.TranslatePoint(default, DeleteBar(rig));

            Assert.Same(Application.Current?.TryFindResource("Brush.Danger") ?? rig.Window.FindResource("Brush.Danger"), mark.Foreground);
            Assert.True(At(mark).X < At(question).X);
            Assert.Equal(At(question).Y, At(note).Y, 1.0);
            Assert.True(At(note).X >= At(question).X + question.ActualWidth);
        });
    }

    [Fact]
    public void The_delete_bar_opens_in_the_header_and_Delete_hook_removes_the_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            Assert.False(DeleteBar(rig).IsVisible);

            var ask = rig.Find<Button>(_askDelete);
            WindowHelpers.Click(ask);
            await rig.SettleAsync();
            Assert.True(DeleteBar(rig).IsVisible);
            Assert.Contains(DeleteBar(rig), WindowHelpers.Descendants<Border>(Header(rig)));
            var texts = HeaderTexts(rig);
            Assert.Contains("Delete OnPlayerHurt?", texts);
            Assert.NotEmpty(editor.DeleteNote);
            Assert.Contains(editor.DeleteNote, texts);
            await StaRunner.WaitUntilAsync(() => rig.Find<Button>("Keep").IsKeyboardFocused);

            // Escape keeps the hook, and the keyboard goes back to the button that asked.
            Assert.True(KeyInput.Press(rig.Find<Button>("Keep"), Key.Escape));
            await rig.SettleAsync();
            Assert.False(DeleteBar(rig).IsVisible);
            Assert.NotNull(HookOf(rig, _hurt));
            Assert.False(rig.Session.CanUndo);
            await StaRunner.WaitUntilAsync(() => ask.IsKeyboardFocused);

            WindowHelpers.Click(ask);
            await rig.SettleAsync();
            WindowHelpers.Click(rig.Find<Button>("Keep"));
            await rig.SettleAsync();
            Assert.False(DeleteBar(rig).IsVisible);
            Assert.NotNull(HookOf(rig, _hurt));

            WindowHelpers.Click(ask);
            await rig.SettleAsync();
            WindowHelpers.Click(rig.Find<Button>("Delete hook"));
            await rig.SettleAsync();
            Assert.Null(HookOf(rig, _hurt));
            Assert.Empty(rig.ViewModel.Tabs);
            Assert.True(rig.Session.Undo());
            Assert.NotNull(HookOf(rig, _hurt));
        });
    }

    [Fact]
    public void The_delete_bar_takes_the_keyboard_when_the_question_comes_with_a_new_tab()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.ViewModel.AskToDeleteHookCommand.Execute(IdOf(rig, _hurt));
            await rig.SettleAsync();

            Assert.True(DeleteBar(rig).IsVisible);
            await StaRunner.WaitUntilAsync(() => rig.Find<Button>("Keep").IsKeyboardFocused);
        });
    }

    [Fact]
    public void The_flag_button_says_what_it_does_in_both_states()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

            var button = rig.Find<Button>(_flag);
            Assert.Equal(_flag, button.ToolTip);
            WindowHelpers.Click(button);
            await rig.SettleAsync();
            Assert.True(HookOf(rig, _hurt)!.Flagged);
            Assert.Equal(_clearFlag, AutomationProperties.GetName(button));
            Assert.Equal(_clearFlag, button.ToolTip);

            WindowHelpers.Click(button);
            await rig.SettleAsync();
            Assert.False(HookOf(rig, _hurt)!.Flagged);
            Assert.Equal(_flag, AutomationProperties.GetName(button));
            Assert.Equal(_flag, button.ToolTip);
        });
    }

    [Fact]
    public void Chips_show_flagged_failed_and_disabled()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var id = IdOf(rig, _hurt);
            List<string> Chips() => HeaderTexts(rig).Where(static text => text is "Disabled" or "Failed in the last run" || text.StartsWith("Flagged", StringComparison.Ordinal)).ToList();
            Assert.Empty(Chips());

            rig.Find<CheckBox>("Disabled").IsChecked = true;
            await rig.SettleAsync();
            Assert.Equal(["Disabled"], Chips());

            // A flag of the user's own, then one that says why.
            WindowHelpers.Click(rig.Find<Button>(_flag));
            await rig.SettleAsync();
            Assert.Equal(["Flagged for review", "Disabled"], Chips());
            Assert.True(rig.ViewModel.ApplyEdit("Flag", project => HookEdits.SetFlag(project, id, true, "The method body changed.")));
            await rig.SettleAsync();
            Assert.Equal(["Flagged: The method body changed.", "Disabled"], Chips());

            rig.Runner.Result = new PatchRunResult(new PatchReport([new HookResult(id, _hurt, HookOutcome.Failed, "boom", EditorProjects.Main)], []), TimeSpan.FromMilliseconds(5));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Equal(["Flagged: The method body changed.", "Failed in the last run", "Disabled"], Chips());
        });
    }

    [Fact]
    public void The_segment_converts_between_Simple_and_IL_after_its_question()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            RadioButton Simple() => rig.Find<RadioButton>("Simple");
            RadioButton Il() => rig.Find<RadioButton>("IL (advanced)");
            Assert.True(Simple().IsChecked);
            Assert.False(Il().IsChecked);

            // Cancelled: the hook is as it was and the segment stays on its kind.
            rig.Dialogs.ConfirmAnswer = false;
            Click(Il());
            await rig.SettleAsync();
            _ = Assert.IsType<SimpleHook>(HookOf(rig, _hurt));
            Assert.False(rig.Session.CanUndo);
            Assert.True(Simple().IsChecked);
            Assert.False(Il().IsChecked);

            // The part that is on does nothing.
            rig.Dialogs.ConfirmAnswer = true;
            Click(Simple());
            await rig.SettleAsync();
            Assert.False(rig.Session.CanUndo);
            Assert.True(Simple().IsChecked);

            Click(Il());
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.SelectedTab?.Content is ModifyHookEditorViewModel);
            await rig.SettleAsync();
            _ = Assert.IsType<ModifyHook>(HookOf(rig, _hurt));
            Assert.True(Il().IsChecked);
            Assert.False(Simple().IsChecked);

            Click(Simple());
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.SelectedTab?.Content is SimpleHookEditorViewModel);
            await rig.SettleAsync();
            _ = Assert.IsType<SimpleHook>(HookOf(rig, _hurt));
            Assert.True(Simple().IsChecked);
        });
    }

    [Fact]
    public void Initialize_Oxide_has_no_segment()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<InitOxideHookViewModel>(rig, _initOxide);

            Assert.DoesNotContain(WindowHelpers.Descendants<RadioButton>(Header(rig)), static button => button.IsVisible);
            Assert.Contains("Ox", HeaderTexts(rig));
        });
    }

    [Fact]
    public void Save_commits_the_open_fields_and_saves_the_project()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var save = rig.Find<Button>("Save hook");
            Assert.Equal("Save hook", save.Content);
            Assert.Equal("Saves the project, every changed layer file (Ctrl+S)", save.ToolTip);
            Assert.Same(rig.ViewModel.SaveCommand, save.Command);

            rig.Find<TextBox>("Category").Text = "Typed, not committed";
            WindowHelpers.Click(save);
            await rig.SettleAsync();
            Assert.Equal("Typed, not committed", HookOf(rig, _hurt)!.Category);
            await StaRunner.WaitUntilAsync(() => !rig.Session.IsDirty && !rig.ViewModel.IsBusy);

            var saved = await ProjectSession.OpenAsync(rig.Session.FilePath!, CancellationToken.None);
            Assert.Equal("Typed, not committed", saved.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Name == _hurt).Category);
        });
    }
}
