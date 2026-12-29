using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Projects;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The hook editors (Simple, Modify, Initialize Oxide) and the original-IL viewer, in the editor shell and on their own, over a real session and fakes.
/// </summary>
public class HookEditorViewTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _initOxide = "InitOxide";
    private const string _mono = "Consolas";
    private const string _branchWarning = "Branch operands refer to instruction indexes and were not renumbered";

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static async Task<T> OpenAsync<T>(EditorRig rig, string name)
        where T : HookEditorViewModel
    {
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
        await rig.SettleAsync();

        return Assert.IsType<T>(rig.ViewModel.SelectedTab!.Content);
    }

    private static T HookOf<T>(EditorRig rig, string name)
        where T : HookDefinition =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<T>().Single(hook => hook.Name == name);

    private static void SetSimpleIndex(EditorRig rig, string name, int index) =>
        Assert.True(rig.ViewModel.ApplyEdit("Set the index", project => HookEdits.UpdateSimple(project, IdOf(rig, name), hook => hook with { InjectionIndex = index, IndexBase = IndexBase.Original })));

    private static bool IsShown(DependencyObject element) => element is UIElement { IsVisible: true };

    private static IEnumerable<string> Texts(DependencyObject root) => WindowHelpers.VisibleTexts(root);

    private static async Task WaitForStateAsync(MethodListingViewModel viewer, MethodListingState state) =>
        await StaRunner.WaitUntilAsync(() => viewer.State == state);

    private static MethodListingViewModel ViewerOf(EditorRig rig, string hook) => ((HookEditorViewModel)rig.ViewModel.Tabs.Single(tab => tab.Title == hook).Content!).OriginalIl!;

    private static ListBox IlList(EditorRig rig) => rig.Find<ListBox>("Original IL instructions");

    private static string Opcodes(EditorRig rig, string hook) => string.Join(",", HookOf<ModifyHook>(rig, hook).Instructions.Select(static instruction => instruction.OpCode));

    // ------------------------------------------------------------------------------------------------------------------------ the Simple editor

    [Fact]
    public void Simple_editor_edits_flow_through_to_the_session()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Window));

            // The view shows what the hook has.
            Assert.Equal(_hurt, rig.Find<TextBox>("Hook name").Text);
            Assert.Equal("1", rig.Find<TextBox>("Injection index").Text);
            Assert.Equal(ReturnBehavior.ExitWhenValidType, rig.Find<ListBox>("Return behavior").SelectedValue);
            Assert.Equal(ArgumentBehavior.All, rig.Find<ListBox>("Argument behavior").SelectedValue);
            Assert.False(rig.Find<CheckBox>("Disabled").IsChecked);
            var texts = Texts(rig.Window).ToList();
            Assert.Contains("Simple", texts);
            Assert.Contains("BasePlayer.Hurt(Single, String) · Assembly-CSharp.dll", texts);

            // Typing changes the editor's pending value, not the project; leaving the field applies it as one edit.
            var before = rig.Session.Project;
            var description = rig.Find<TextBox>("Description");
            Assert.True(description.Focus());
            description.Text = "Called when a player is hurt.";
            Assert.Equal("Called when a player is hurt.", editor.Description);
            Assert.Same(before, rig.Session.Project);
            Assert.False(rig.Session.CanUndo);
            Assert.True(rig.Find<TextBox>("Category").Focus());
            await rig.SettleAsync();
            Assert.Equal("Called when a player is hurt.", HookOf<SimpleHook>(rig, _hurt).Description);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
            Assert.Same(before, rig.Session.Project);
            Assert.Null(editor.Description);

            // The argument string has its box once the arguments are custom.
            var argument = rig.Find<TextBox>("Argument string");
            Assert.False(argument.IsVisible);
            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
            await rig.SettleAsync();
            Assert.True(argument.IsVisible);
            before = rig.Session.Project;

            // An invalid value shows its error next to the controls and does not touch the session.
            argument.Text = "banana";
            var message = ArgumentStringParser.Parse("banana").Errors[0].Message;
            Assert.True(editor.HasErrors);
            await rig.SettleAsync();
            Assert.Contains("Argument string: " + message, Texts(rig.Window));
            Assert.True(IsShown(rig.Find<ItemsControl>("Validation errors")));
            Assert.True(KeyInput.Press(argument, Key.Enter, control: true));
            Assert.True(rig.Find<TextBox>("Hook name").Focus());
            await rig.SettleAsync();
            Assert.Same(before, rig.Session.Project);
            Assert.Contains("Argument string: " + message, Texts(rig.Window));

            // The valid text is applied, and the error goes.
            argument.Text = "this, p0 => ret";
            Assert.True(KeyInput.Press(argument, Key.Enter, control: true));
            await rig.SettleAsync();
            Assert.Equal("this, p0 => ret", HookOf<SimpleHook>(rig, _hurt).ArgumentString);
            Assert.False(IsShown(rig.Find<ItemsControl>("Validation errors")));

            // The string, and before it the choice of custom arguments.
            Assert.True(rig.Session.Undo());
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void Enter_commits_a_single_line_field_and_Ctrl_Enter_the_multi_line_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

            var category = rig.Find<TextBox>("Category");
            category.Text = "Players";
            Assert.Null(HookOf<SimpleHook>(rig, _hurt).Category);
            Assert.True(KeyInput.Press(category, Key.Enter));
            Assert.Equal("Players", HookOf<SimpleHook>(rig, _hurt).Category);

            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
            await rig.SettleAsync();

            // In the multi-line box Enter is a line break (not handled, nothing applied), Ctrl+Enter applies.
            var argument = rig.Find<TextBox>("Argument string");
            Assert.True(argument.AcceptsReturn);
            Assert.Equal(_mono, argument.FontFamily.Source.Split(',')[0].Trim(), ignoreCase: true);
            argument.Text = "this, p0 => ret";
            _ = KeyInput.Press(argument, Key.Enter);
            Assert.Null(HookOf<SimpleHook>(rig, _hurt).ArgumentString);
            Assert.True(KeyInput.Press(argument, Key.Enter, control: true));
            Assert.Equal("this, p0 => ret", HookOf<SimpleHook>(rig, _hurt).ArgumentString);

            // Three commits (the category, the choice of custom arguments and the string), three undo steps.
            Assert.True(rig.Session.Undo());
            Assert.True(rig.Session.Undo());
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void A_ComboBox_or_toggle_change_commits_at_once()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

            Assert.Equal(
                [ReturnBehavior.Continue, ReturnBehavior.ExitWhenNonNull, ReturnBehavior.ExitWhenValidType, ReturnBehavior.UseArgumentString],
                rig.Find<ListBox>("Return behavior").Items.Cast<ReturnChoice>().Select(static choice => choice.Value));
            Assert.Equal(Enum.GetValues<ArgumentBehavior>(), rig.Find<ListBox>("Argument behavior").Items.Cast<ArgumentChoice>().Select(static choice => choice.Value));

            // The change is applied once the bound property is set: the view asks right after, when the input that set it is done.
            rig.Find<ListBox>("Return behavior").SelectedValue = ReturnBehavior.ExitWhenNonNull;
            await rig.SettleAsync();
            Assert.Equal(ReturnBehavior.ExitWhenNonNull, HookOf<SimpleHook>(rig, _hurt).ReturnBehavior);
            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.JustThis;
            await rig.SettleAsync();
            Assert.Equal(ArgumentBehavior.JustThis, HookOf<SimpleHook>(rig, _hurt).ArgumentBehavior);
            rig.Find<CheckBox>("Disabled").IsChecked = true;
            await rig.SettleAsync();
            Assert.True(HookOf<SimpleHook>(rig, _hurt).Disabled);

            for (var step = 0; step < 3; step++)
            {
                Assert.True(rig.Session.Undo());
            }

            Assert.False(rig.Session.CanUndo);
            await rig.SettleAsync();

            // The undo reloaded the editor, and the controls show it.
            Assert.Equal(ReturnBehavior.ExitWhenValidType, rig.Find<ListBox>("Return behavior").SelectedValue);
            Assert.False(rig.Find<CheckBox>("Disabled").IsChecked);
        });
    }

    [Fact]
    public void Ctrl_S_in_an_editor_field_saves_the_text_that_is_still_pending_in_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var category = rig.Find<TextBox>("Category");

            category.Text = "Typed, not committed";
            Assert.True(KeyInput.Press(category, Key.S, control: true));
            await StaRunner.WaitUntilAsync(() => !rig.Session.IsDirty && !rig.ViewModel.IsBusy);

            var saved = await ProjectSession.OpenAsync(rig.Session.FilePath!, CancellationToken.None);
            Assert.Equal("Typed, not committed", saved.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Name == _hurt).Category);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the Modify editor

    [Fact]
    public void Modify_editor_shows_rows_and_adds_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.Single(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Window));

            Assert.Equal("2", rig.Find<TextBox>("Injection index").Text);
            Assert.Equal("0", rig.Find<TextBox>("Remove count").Text);
            var list = rig.Find<ItemsControl>("Instructions");
            _ = Assert.Single(list.Items);
            var opcode = rig.Find<ComboBox>("Opcode of instruction 0");
            Assert.Equal("nop", opcode.Text);
            Assert.True(opcode.IsEditable);
            Assert.Equal(HookEdits.KnownOpCodes.Count, opcode.Items.Count);
            Assert.Equal(OpType.None, rig.Find<ComboBox>("Operand type of instruction 0").SelectedItem);
            Assert.Equal(Enum.GetValues<OpType>().Cast<object>(), rig.Find<ComboBox>("Operand type of instruction 0").Items.Cast<object>());
            // An instruction without an operand has no box for one.
            Assert.Equal(string.Empty, rig.Find<TextBox>("Operand of instruction 0").Text);
            Assert.False(rig.Find<TextBox>("Operand of instruction 0").IsVisible);
            Assert.Equal(_mono, rig.Find<TextBox>("Operand of instruction 0").FontFamily.Source.Split(',')[0].Trim(), ignoreCase: true);

            // Add: one edit, one more row; one undo takes it back.
            var before = rig.Session.Project;
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            Assert.Equal(2, list.Items.Count);
            Assert.Equal(2, HookOf<ModifyHook>(rig, _init).Instructions.Length);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
            Assert.Same(before, rig.Session.Project);
            await rig.SettleAsync();
            _ = Assert.Single(list.Items);

            // Edit a new row: the opcode, the operand type and the operand, applied when Enter is pressed in the operand.
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            rig.Find<ComboBox>("Opcode of instruction 1").Text = "ldc_i4";
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Int32;
            var operand = rig.Find<TextBox>("Operand of instruction 1");
            operand.Text = "7";
            Assert.True(KeyInput.Press(operand, Key.Enter));
            await rig.SettleAsync();
            var instruction = HookOf<ModifyHook>(rig, _init).Instructions[1];
            Assert.Equal("ldc_i4", instruction.OpCode);
            Assert.Equal(OpType.Int32, instruction.OpType);
            Assert.Equal("7", Convert.ToString(instruction.Operand, System.Globalization.CultureInfo.InvariantCulture));
            Assert.False(editor.HasErrors);
        });
    }

    [Fact]
    public void An_unknown_opcode_shows_its_error_and_is_not_applied()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            var before = rig.Session.Project;

            var opcode = rig.Find<ComboBox>("Opcode of instruction 0");
            opcode.Text = "banana";
            Assert.True(KeyInput.Press(opcode, Key.Enter));
            await rig.SettleAsync();
            Assert.Same(before, rig.Session.Project);
            Assert.Contains("Instruction 0: 'banana' is not a known IL opcode.", Texts(rig.Window));
            Assert.True(IsShown(rig.Find<ItemsControl>("Validation errors")));

            // Add does nothing while a row is invalid (the view-model's rule), and the error stays.
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            Assert.Same(before, rig.Session.Project);
            _ = Assert.Single(rig.Find<ItemsControl>("Instructions").Items);
            Assert.Contains("Instruction 0: 'banana' is not a known IL opcode.", Texts(rig.Window));
        });
    }

    [Fact]
    public void The_row_buttons_move_duplicate_and_remove_instructions()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod);
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.Equal("nop,br,ldc_i4", Opcodes(rig, _init));

            WindowHelpers.Click(rig.Find<Button>("Move instruction 0 down"));
            await rig.SettleAsync();
            Assert.Equal("br,nop,ldc_i4", Opcodes(rig, _init));
            WindowHelpers.Click(rig.Find<Button>("Move instruction 2 up"));
            await rig.SettleAsync();
            Assert.Equal("br,ldc_i4,nop", Opcodes(rig, _init));
            WindowHelpers.Click(rig.Find<Button>("Duplicate instruction 1"));
            await rig.SettleAsync();
            Assert.Equal("br,ldc_i4,ldc_i4,nop", Opcodes(rig, _init));
            WindowHelpers.Click(rig.Find<Button>("Remove instruction 3"));
            await rig.SettleAsync();
            Assert.Equal("br,ldc_i4,ldc_i4", Opcodes(rig, _init));
            Assert.Equal(3, rig.Find<ItemsControl>("Instructions").Items.Count);

            // The first row cannot go up and the last cannot go down (the commands do nothing, and the session has no extra step).
            WindowHelpers.Click(rig.Find<Button>("Move instruction 0 up"));
            WindowHelpers.Click(rig.Find<Button>("Move instruction 2 down"));
            Assert.Equal("br,ldc_i4,ldc_i4", Opcodes(rig, _init));
            for (var step = 0; step < 4; step++)
            {
                Assert.True(rig.Session.Undo());
            }

            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void The_branch_warning_shows_for_a_method_with_two_hooks_after_a_structural_edit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod);
            var editor = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);

            // Two hooks are in the method, and one of them branches to an instruction of its own list.
            var hooks = rig.Session.Project.Layers[0].Manifests[0].Hooks;
            Assert.Equal(2, hooks.Length);
            _ = Assert.Single(hooks.Select(static hook => hook.Signature).Distinct());
            var banner = rig.Find<Border>("Branch warning");
            Assert.False(IsShown(banner));
            Assert.DoesNotContain(_branchWarning, Texts(rig.Window));

            // A structural edit does not renumber the branch operands, and the view says so.
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            Assert.Equal(_branchWarning, editor.BranchWarning);
            Assert.True(IsShown(banner));
            Assert.Contains(_branchWarning, Texts(rig.Window));
            Assert.Contains("Check the operands of the branch instructions: those marked \"new\" are positions in the list below, the others count instructions in the method.", Texts(rig.Window));

            // An undo reloads the rows from the project, and the warning goes.
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.Null(editor.BranchWarning);
            Assert.False(IsShown(banner));
        });
    }

    [Fact]
    public void Enter_in_an_open_opcode_list_picks_the_item_and_the_choice_commits_once()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.False(rig.Session.CanUndo);

            var opcode = rig.Find<ComboBox>("Opcode of instruction 0");
            Assert.Equal("nop", opcode.Text);
            _ = opcode.Focus();
            opcode.IsDropDownOpen = true;
            await rig.SettleAsync();
            Assert.True(opcode.IsDropDownOpen);

            // Down highlights another opcode in the list; Enter is the combo box's own key then: it picks the item and closes the list (it is not an Enter of the field that applies the typed text).
            _ = KeyInput.Press(opcode, Key.Down);
            Assert.True(KeyInput.Press(opcode, Key.Enter));
            await rig.SettleAsync();
            Assert.False(opcode.IsDropDownOpen);
            var picked = Assert.IsType<string>(opcode.SelectedItem);
            Assert.NotEqual("nop", picked);
            Assert.Equal(picked, opcode.Text);

            // The choice committed, once: one edit with the picked opcode, and one undo takes it back.
            Assert.Equal(picked, HookOf<ModifyHook>(rig, _init).Instructions[0].OpCode);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void A_value_that_is_not_a_number_shows_its_message_and_nothing_is_committed_until_it_is_fixed()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var before = rig.Session.Project;

            var category = rig.Find<TextBox>("Category");
            category.Text = "Players";
            var index = rig.Find<TextBox>("Injection index");
            Assert.Equal(string.Empty, AutomationProperties.GetHelpText(index));
            index.Text = "abc";
            await rig.SettleAsync();

            // The box has the error, the message is on the screen (under the box) and in the help text a screen reader gets.
            Assert.True(Validation.GetHasError(index));
            Assert.Equal("Enter a whole number", AutomationProperties.GetHelpText(index));
            Assert.Contains(WindowHelpers.Descendants<TextBlock>(rig.Window), static block => block.IsVisible && block.Text == "Enter a whole number");

            // Enter does not apply the other fields as if all was well, and nothing happened in the session.
            Assert.True(KeyInput.Press(index, Key.Enter));
            Assert.Same(before, rig.Session.Project);
            Assert.False(rig.Session.CanUndo);
            Assert.Null(HookOf<SimpleHook>(rig, _hurt).Category);

            // Losing the focus does not apply them either.
            category.Focus();
            _ = KeyInput.Press(category, Key.Enter);
            Assert.Same(before, rig.Session.Project);

            // Fixed: the message goes and Enter applies the fields in one edit.
            index.Text = "5";
            await rig.SettleAsync();
            Assert.False(Validation.GetHasError(index));
            Assert.Equal(string.Empty, AutomationProperties.GetHelpText(index));
            Assert.DoesNotContain(WindowHelpers.Descendants<TextBlock>(rig.Window), static block => block.IsVisible && block.Text == "Enter a whole number");
            Assert.True(KeyInput.Press(index, Key.Enter));
            Assert.Equal("Players", HookOf<SimpleHook>(rig, _hurt).Category);
            Assert.Equal(5, HookOf<SimpleHook>(rig, _hurt).InjectionIndex);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);

            // The same for the boxes of the Modify editor.
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            var count = rig.Find<TextBox>("Remove count");
            count.Text = "x";
            await rig.SettleAsync();
            Assert.True(Validation.GetHasError(count));
            Assert.Equal("Enter a whole number", AutomationProperties.GetHelpText(count));
            var modifyIndex = rig.Find<TextBox>("Injection index");
            modifyIndex.Text = "1.5";
            await rig.SettleAsync();
            Assert.True(Validation.GetHasError(modifyIndex));
            Assert.Equal("Enter a whole number", AutomationProperties.GetHelpText(modifyIndex));
        });
    }

    [Fact]
    public void The_Modify_editor_fits_the_default_window_without_a_horizontal_scroll_bar()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            await rig.SettleAsync();
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Instruction;
            await rig.SettleAsync();
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();

            var view = Assert.Single(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Window));
            var scroll = WindowHelpers.Descendants<ScrollViewer>(view).First(static viewer => viewer.Name == "Scroll");
            Assert.True(Assert.Single(WindowHelpers.Descendants<MethodCodePaneView>(rig.Window)).IsVisible);
            Assert.Equal(0, scroll.ScrollableWidth);
            Assert.NotEqual(Visibility.Visible, scroll.ComputedHorizontalScrollBarVisibility);

            // Every control of a row is inside the width of the view, and the operand, the data, gets a good share of it.
            foreach (var name in new[] { "Opcode of instruction 1", "Operand type of instruction 1", "Operand of instruction 1", "Instruction 1 refers to an inserted instruction", "Move instruction 1 up", "Remove instruction 1", "Remove count", "Hook name", "Add instruction" })
            {
                var control = WindowHelpers.Descendants<Control>(view).First(element => AutomationProperties.GetName(element) == name);
                var bounds = control.TransformToAncestor(scroll).TransformBounds(new Rect(0, 0, control.ActualWidth, control.ActualHeight));
                Assert.True(bounds.Left >= 0 && bounds.Right <= scroll.ViewportWidth + 1, $"{name} is at {bounds.Left}..{bounds.Right} in a view {scroll.ViewportWidth} wide.");
            }

            Assert.True(rig.Find<TextBox>("Operand of instruction 1").ActualWidth > 250);
            Assert.True(rig.Find<TextBox>("Hook name").ActualWidth > 150);

            // The button under the list is inside the view when it is scrolled to its end.
            scroll.ScrollToEnd();
            await rig.SettleAsync();
            var add = rig.Find<Button>("Add instruction");
            var addBounds = add.TransformToAncestor(scroll).TransformBounds(new Rect(0, 0, add.ActualWidth, add.ActualHeight));
            Assert.True(addBounds.Top >= 0 && addBounds.Bottom <= scroll.ViewportHeight + 1, $"Add is at {addBounds.Top}..{addBounds.Bottom} in a view {scroll.ViewportHeight} high.");
            Assert.True(addBounds.Left >= 0 && addBounds.Right <= scroll.ViewportWidth + 1);
        });
    }

    [Fact]
    public void The_new_checkbox_of_a_branch_row_keeps_the_theme_checkbox_and_not_the_light_default()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Instruction;
            await rig.SettleAsync();

            // The checkbox shows for a branch operand only and must have no style of its own, which would replace the theme's:
            // it has the very style and template of a plain checkbox of the same window.
            var branch = rig.Find<CheckBox>("Instruction 1 refers to an inserted instruction");
            Assert.True(branch.IsVisible);
            Assert.Equal(DependencyProperty.UnsetValue, branch.ReadLocalValue(FrameworkElement.StyleProperty));
            var plain = rig.Find<CheckBox>("Disabled");
            Assert.NotNull(plain.Template);
            Assert.Same(plain.Style, branch.Style);
            Assert.Same(plain.Template, branch.Template);

            // It goes again when the operand is no instruction any more.
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.None;
            await rig.SettleAsync();
            Assert.False(branch.IsVisible);
        });
    }

    [Fact]
    public void A_read_only_hook_shows_a_banner_and_its_controls_do_not_edit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.ReadOnlyCorpus);
            var simple = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            Assert.True(simple.IsReadOnly);
            Assert.True(IsShown(rig.Find<Border>("Read-only notice")));
            Assert.Contains("This hook is read-only: its layer cannot be changed.", Texts(rig.Window));
            Assert.False(IsShown(rig.Find<Border>("Detached notice")));
            Assert.True(rig.Find<TextBox>("Description").IsReadOnly);
            Assert.True(rig.Find<TextBox>("Argument string").IsReadOnly);
            Assert.True(rig.Find<TextBox>("Injection index").IsReadOnly);
            Assert.False(rig.Find<CheckBox>("Disabled").IsEnabled);
            Assert.False(rig.Find<RadioButton>("IL (advanced)").IsEnabled);

            // Typing is ignored by the editor, and nothing reaches the session.
            rig.Find<TextBox>("Category").Text = "typed";
            Assert.True(KeyInput.Press(rig.Find<TextBox>("Category"), Key.Enter));
            Assert.False(rig.Session.CanUndo);
            Assert.False(simple.HasPendingEdits);

            var modify = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.True(modify.IsReadOnly);
            Assert.False(rig.Find<Button>("Add instruction").IsEnabled);
            Assert.False(rig.Find<Button>("Remove instruction 0").IsEnabled);
            Assert.False(rig.Find<ComboBox>("Opcode of instruction 0").IsEnabled);
        });
    }

    [Fact]
    public void A_detached_editor_shows_its_banner_and_a_view_of_its_own_follows_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var id = IdOf(rig, _hurt);
            using var editor = new SimpleHookEditorViewModel(id, rig.Session, rig.ViewModel.ApplyEdit, rig.Dialogs);
            using var host = await ViewHost<HookEditorTabView>.ShowAsync(new HookEditorTabView { Editor = new SimpleHookEditorView() }, editor);
            Assert.False(IsShown(host.Find<Border>("Detached notice")));
            Assert.False(IsShown(host.Find<Border>("Read-only notice")));

            // The hook becomes another kind: the editor is detached and its view says so.
            Assert.True(rig.ViewModel.ApplyEdit("Convert", project => HookEdits.ConvertToModify(project, id, [], 0)));
            await host.SettleAsync();
            Assert.True(editor.IsDetached);
            Assert.True(IsShown(host.Find<Border>("Detached notice")));
            Assert.Contains("This hook is no longer in the project, or it has become another kind of hook. Close this tab.", Texts(host.Window));
            Assert.False(IsShown(host.Find<Border>("Read-only notice")));
            Assert.False(host.Find<TextBox>("Injection index").IsEnabled);
            Assert.False(host.Find<TextBox>("Hook name").IsEnabled);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the Initialize Oxide hook

    [Fact]
    public void An_InitOxide_tab_renders_its_cards_beside_the_code_and_edits_the_index()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<InitOxideHookViewModel>(rig, _initOxide);

            var view = Assert.Single(WindowHelpers.Descendants<InitOxideHookView>(rig.Window));
            _ = Assert.Single(WindowHelpers.Descendants<WhereCardView>(view));
            _ = Assert.Single(WindowHelpers.Descendants<ScopeCardView>(view));
            _ = Assert.Single(WindowHelpers.Descendants<HookCardView>(view));
            Assert.Same(editor.OriginalCode, Assert.Single(WindowHelpers.Descendants<MethodCodePaneView>(rig.Window)).DataContext);
            var texts = Texts(rig.Window).ToList();
            Assert.Contains("IO", texts);
            Assert.Contains("ServerMgr.Init() · Assembly-CSharp.dll", texts);
            Assert.False(IsShown(rig.Find<Border>("Read-only notice")));
            Assert.Equal(_initOxide, rig.Find<TextBox>("Hook name").Text);
            Assert.False(rig.Find<TextBox>("Hook name").IsReadOnly);
            Assert.True(rig.Find<CheckBox>("Disabled").IsEnabled);
            var index = rig.Find<TextBox>("Injection index");
            Assert.Equal("3", index.Text);
            Assert.False(index.IsReadOnly);

            index.Text = "5";
            Assert.True(editor.HasPendingEdits);
            Assert.False(rig.Session.CanUndo);
            Assert.True(KeyInput.Press(index, Key.Enter));
            Assert.Equal(5, HookOf<InitOxideHook>(rig, _initOxide).InjectionIndex);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
            await rig.SettleAsync();
            Assert.Equal("3", rig.Find<TextBox>("Injection index").Text);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ tabs

    [Fact]
    public void The_tab_header_shows_a_marker_while_edits_are_pending_and_switching_tabs_keeps_the_pending_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var simple = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var modify = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            var tabs = rig.ViewModel.Tabs.ToList();
            int Markers() => WindowHelpers.Descendants<TextBlock>(rig.Window).Count(block => AutomationProperties.GetName(block) == "Pending edits" && block.IsVisible);
            Assert.Equal(0, Markers());

            // Pending text in the Simple editor: an invalid argument string (it stays pending), and a valid description set on the view-model without leaving a field.
            rig.ViewModel.SelectedTab = tabs[0];
            await rig.SettleAsync();
            rig.Find<TextBox>("Argument string").Text = "banana";
            simple.Description = "kept";
            await rig.SettleAsync();
            Assert.True(simple.HasPendingEdits);
            Assert.Equal(1, Markers());

            // To the Modify tab and back: another view, the same editor, the same pending text; nothing was applied.
            var before = rig.Session.Project;
            rig.ViewModel.SelectedTab = tabs[1];
            await rig.SettleAsync();
            Assert.Empty(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Window));
            rig.Find<TextBox>("Remove count").Text = "1";
            Assert.True(modify.HasPendingEdits);
            await rig.SettleAsync();
            Assert.Equal(2, Markers());
            rig.ViewModel.SelectedTab = tabs[0];
            await rig.SettleAsync();
            Assert.Equal("banana", rig.Find<TextBox>("Argument string").Text);
            Assert.Equal("kept", rig.Find<TextBox>("Description").Text);
            Assert.True(IsShown(rig.Find<ItemsControl>("Validation errors")));
            Assert.Same(before, rig.Session.Project);
            rig.ViewModel.SelectedTab = tabs[1];
            await rig.SettleAsync();
            Assert.Equal("1", rig.Find<TextBox>("Remove count").Text);
            Assert.Same(before, rig.Session.Project);
            Assert.Equal(2, Markers());

            // Applying clears the marker of that tab.
            Assert.True(modify.Commit());
            await rig.SettleAsync();
            Assert.Equal(1, Markers());
            Assert.Equal(1, HookOf<ModifyHook>(rig, _init).RemoveCount);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the original-IL viewer

    [Fact]
    public void The_IL_viewer_shows_loading_rows_and_the_states_without_rows()
    {
        StaRunner.RunAsync(async () =>
        {
            var gate = new TaskCompletionSource();
            using var assemblies = new ListingGameAssemblies(40) { Gate = gate };
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
            using var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer, 480, 520);
            var list = host.Find<ListBox>("Original IL instructions");

            // Loading: the progress text, no rows.
            viewer.LoadCommand.Execute(null);
            await host.SettleAsync();
            Assert.Equal(MethodListingState.Loading, viewer.State);
            Assert.Contains("Loading the original IL…", Texts(host.Window));
            Assert.True(IsShown(host.Find<ProgressBar>("Loading the original IL")));
            Assert.False(IsShown(list));

            // Ready: the rows, one per instruction, in a virtualized list. The locals and parameters are not listed over them: "In scope here" of a hook editor has them.
            gate.SetResult();
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await host.SettleAsync();
            Assert.False(IsShown(host.Find<ProgressBar>("Loading the original IL")));
            Assert.True(IsShown(list));
            Assert.Equal(40, list.Items.Count);
            var first = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.Equal(["0", "IL_0000"], Texts(first).Take(2));
            Assert.DoesNotContain("Locals and parameters", Texts(host.Window));
            Assert.Contains(viewer.LocalsAndParameters, static line => line.StartsWith("this:", StringComparison.Ordinal));
            Assert.Equal(4, viewer.LocalsAndParameters.Count);

            // The method is not found: the message, no rows, a way to read again.
            assemblies.Missing = true;
            viewer.ReloadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.MethodNotFound);
            await host.SettleAsync();
            Assert.False(IsShown(list));
            Assert.Contains(viewer.Message!, Texts(host.Window));
            Assert.True(viewer.ReloadCommand.CanExecute(null));

            // Reading went wrong.
            assemblies.Missing = false;
            assemblies.Failure = new ObjectDisposedException("the assembly");
            viewer.ReloadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.Failed);
            await host.SettleAsync();
            Assert.False(IsShown(list));
            Assert.Contains(viewer.Message!, Texts(host.Window));

            // No game folder.
            assemblies.Failure = null;
            Assert.True(rig.ViewModel.ApplyEdit("No game folder", project => project with { TargetDirectory = string.Empty }));
            await WaitForStateAsync(viewer, MethodListingState.GameFolderNotSet);
            await host.SettleAsync();
            Assert.Contains(viewer.Message!, Texts(host.Window));
            Assert.False(IsShown(list));

            // And back to rows.
            Assert.True(rig.Session.Undo());
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await host.SettleAsync();
            Assert.True(IsShown(list));
            Assert.Equal(40, list.Items.Count);
        });
    }

    [Fact]
    public void The_IL_viewer_highlights_the_injection_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(400);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            SetSimpleIndex(rig, _hurt, 300);
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var viewer = ViewerOf(rig, _hurt);
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await rig.SettleAsync();

            // The view shows the original method next to the editor, the injection row marked...
            Assert.Equal(300, viewer.InjectionIndex);
            var list = IlList(rig);
            Assert.Equal(400, list.Items.Count);
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(300);
            Assert.NotNull(container);
            Assert.True(IsShown(container));
            var color = ((SolidColorBrush)rig.Window.FindResource("Brush.InjectionRow")).Color;
            Assert.Equal(color, ((SolidColorBrush)Background(container)).Color);
            Assert.True(IsShown(Marker(container)));

            // ...and scrolled into view, with a method this long: the row is inside the viewport and the list is virtualized.
            var top = container.TransformToAncestor(list).Transform(new Point(0, 0)).Y;
            Assert.InRange(top, 0, list.ActualHeight - container.ActualHeight + 1);
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 120);
            // Row 300 is realised (the dispatcher may still hold a few containers it has not yet cleaned up, so the count has a margin).
            Assert.Contains(WindowHelpers.Descendants<ListBoxItem>(list), item => ReferenceEquals(item.DataContext, viewer.Rows[300]));

            // The other rows are not marked.
            var neighbour = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(299);
            Assert.NotEqual(color, ((SolidColorBrush)Background(neighbour)).Color);
            Assert.False(IsShown(Marker(neighbour)));

            // The hook's index moves (an edit of the editor, here): the marker follows and the row it moves to is scrolled into view.
            SetSimpleIndex(rig, _hurt, 40);
            await rig.SettleAsync();
            Assert.Equal(40, viewer.InjectionIndex);
            var moved = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(40);
            Assert.NotNull(moved);
            Assert.Equal(color, ((SolidColorBrush)Background(moved)).Color);
            Assert.True(IsShown(Marker(moved)));
            Assert.InRange(moved.TransformToAncestor(list).Transform(new Point(0, 0)).Y, 0, list.ActualHeight - moved.ActualHeight + 1);
            var old = list.ItemContainerGenerator.ContainerFromIndex(300);
            Assert.True(old is null || !IsShown(Marker((ListBoxItem)old)));
        });
    }

    private static Brush Background(ListBoxItem container) => WindowHelpers.Descendants<Border>(container).First(static border => border.Name == "Root").Background;

    private static TextBlock Marker(ListBoxItem container) => WindowHelpers.Descendants<TextBlock>(container).Single(static block => AutomationProperties.GetName(block) == "Injection point");

    [Fact]
    public void The_IL_viewer_scrolls_to_the_injection_row_when_the_rows_were_there_before_the_view_was()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(400);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            SetSimpleIndex(rig, _hurt, 250);

            // The viewer loads, and raises ScrollToIndex, before anything shows it.
            using var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
            var scrolls = new List<int>();
            viewer.ScrollToIndex += (_, index) => scrolls.Add(index);
            viewer.LoadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            Assert.Equal([250], scrolls);

            using var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer, 480, 520);
            var list = host.Find<ListBox>("Original IL instructions");
            var container = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(250);
            Assert.NotNull(container);
            Assert.InRange(container.TransformToAncestor(list).Transform(new Point(0, 0)).Y, 0, list.ActualHeight - container.ActualHeight + 1);
            Assert.True(IsShown(Marker(container)));
        });
    }

    [Fact]
    public void An_injection_index_of_the_modified_base_is_not_marked_and_the_viewer_says_why()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            // This hook sits behind OnPlayerHurt on the same method, which changes the body its index counts.
            using var viewer = new MethodListingViewModel(IdOf(rig, "OnPlayerKilled"), rig.Session, assemblies);
            using var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer, 480, 520);
            viewer.LoadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await host.SettleAsync();

            Assert.Null(viewer.InjectionIndex);
            Assert.NotNull(viewer.Message);
            Assert.Contains(viewer.Message, Texts(host.Window));
            Assert.DoesNotContain(WindowHelpers.Descendants<TextBlock>(host.Window), static block => AutomationProperties.GetName(block) == "Injection point" && block.IsVisible);
        });
    }

    [Fact]
    public void An_injection_index_of_the_modified_base_is_marked_for_the_first_hook_on_the_method()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
            using var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer, 480, 520);
            viewer.LoadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await host.SettleAsync();

            Assert.Equal(1, viewer.InjectionIndex);
            Assert.Null(viewer.Message);
            Assert.Single(WindowHelpers.Descendants<TextBlock>(host.Window), static block => AutomationProperties.GetName(block) == "Injection point" && block.IsVisible);
        });
    }

    [Fact]
    public void Long_operand_text_is_trimmed_with_a_tooltip_and_Ctrl_C_copies_the_selected_rows()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(40);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
            var view = new MethodListingView();
            string? copied = null;
            view.SetClipboardText = text => copied = text;
            using var host = await ViewHost<MethodListingView>.ShowAsync(view, viewer, 420, 520);
            viewer.LoadCommand.Execute(null);
            await WaitForStateAsync(viewer, MethodListingState.Ready);
            await host.SettleAsync();
            var list = host.Find<ListBox>("Original IL instructions");

            // A string operand is longer than the panel: it is trimmed, and the whole text is in the tooltip.
            var stringRow = viewer.Rows.First(static row => row.Operand.Length > 60);
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(stringRow.Index);
            var operand = WindowHelpers.Descendants<TextBlock>(container).Single(block => block.Text == stringRow.Operand);
            Assert.Equal(TextTrimming.CharacterEllipsis, operand.TextTrimming);
            Assert.Equal(stringRow.Operand, operand.ToolTip);
            Assert.True(operand.ActualWidth < new FormattedTextWidth(operand).Width);

            // Rows are selectable, and Ctrl+C copies them as text: index, offset, opcode and operand, one row a line.
            Assert.False(ApplicationCommands.Copy.CanExecute(null, list));
            list.SelectedItems.Add(viewer.Rows[3]);
            list.SelectedItems.Add(viewer.Rows[1]);
            Assert.True(ApplicationCommands.Copy.CanExecute(null, list));
            ApplicationCommands.Copy.Execute(null, list);
            Assert.Equal(string.Join(Environment.NewLine, new[] { viewer.Rows[1], viewer.Rows[3] }.Select(static row => $"{row.Index}\t{row.OffsetText}\t{row.OpCode}\t{row.Operand}".TrimEnd('\t'))), copied);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ names and bindings

    // The parts inside the template of a Fluent control (the scroll bar's buttons, the clear button and the drop-down of a combo box) are the framework's.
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

    [Fact]
    public void Every_interactive_element_of_the_editor_views_has_an_automation_name()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod, assemblies: assemblies);
            foreach (var name in new[] { _init, "OnPlayerInitDone" })
            {
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
                await rig.SettleAsync();
                await WaitForStateAsync(ViewerOf(rig, name), MethodListingState.Ready);
                await rig.SettleAsync();
            }

            var expected = new Dictionary<string, string[]>
            {
                ["OnPlayerInit"] =
                [
                    "Hook name", "Description", "Category", "Disabled", "Previous instruction", "Next instruction", "Injection index", "Remove count", "Instructions", "Add instruction",
                    "Flag for review: a patch run skips it", "Delete hook…", "Save hook", "Keep", "Delete hook", "Simple", "IL (advanced)",
                    "Opcode of instruction 0", "Operand type of instruction 0", "Operand of instruction 0", "Instruction 1 refers to an inserted instruction",
                    "Move instruction 1 up", "Move instruction 1 down", "Duplicate instruction 1", "Remove instruction 1",
                    "Reload original code", "Show code", "Show IL", "Show code and IL", "Original IL instructions",
                ],
                ["OnPlayerInitDone"] =
                [
                    "Hook name", "Description", "Category", "Disabled", "Previous instruction", "Next instruction", "Injection index", "In scope here", "Return behavior", "Argument behavior", "Argument string", "Deprecated", "Replacement hook", "Removal date",
                    "Flag for review: a patch run skips it", "Delete hook…", "Save hook", "Simple", "IL (advanced)", "Reload original code", "Show code", "Show IL", "Show code and IL", "Original IL instructions",
                ],
            };

            foreach (var tab in rig.ViewModel.Tabs)
            {
                rig.ViewModel.SelectedTab = tab;
                await rig.SettleAsync();
                var interactive = WindowHelpers.Descendants<Control>(rig.Window)
                    .Where(static control => control is Button or TextBox or ToggleButton or ComboBox or ListBox or ListBoxItem or ProgressBar or DatePicker && !IsPartOfFluentTemplate(control))
                    .Where(control => !IsInsideHookList(control))
                    .ToList();
                var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
                foreach (var name in expected[tab.Title])
                {
                    Assert.Contains(name, names.Concat(WindowHelpers.Descendants<ItemsControl>(rig.Window).Select(static items => AutomationProperties.GetName(items))));
                }

                Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} of {tab.Title} has no automation name."));
            }

            // The InitOxide tab.
            using var plain = await EditorRig.ShowAsync();
            _ = await OpenAsync<InitOxideHookViewModel>(plain, _initOxide);
            var initControls = WindowHelpers.Descendants<Control>(plain.Window).Where(control => control is Button or TextBox or ToggleButton or ComboBox && !IsPartOfFluentTemplate(control) && !IsInsideHookList(control)).ToList();
            Assert.All(initControls, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} of InitOxide has no automation name."));
            Assert.Contains("Injection index", initControls.Select(static control => AutomationProperties.GetName(control)));
        });
    }

    private static bool IsInsideHookList(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is HookListView or ProjectSettingsView)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Opens every kind of hook with every state of the IL viewer and exercises the editors' controls: the traced binding errors are checked by the caller, which attached its listener before this runs.
    /// Not vacuous: it asserts that what it exercised was drawn.
    /// </summary>
    internal static async Task ExerciseEditorViewsAsync()
    {
        // The Simple and Initialize Oxide hooks of the corpus, with a long method and every state of the viewer.
        var gate = new TaskCompletionSource();
        using var assemblies = new ListingGameAssemblies(120) { Gate = gate };
        using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
        SetSimpleIndex(rig, _hurt, 90);
        var simple = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
        Assert.Equal(MethodListingState.Loading, ViewerOf(rig, _hurt).State);
        Assert.Contains("Loading the original IL…", Texts(rig.Window));
        gate.SetResult();
        await WaitForStateAsync(ViewerOf(rig, _hurt), MethodListingState.Ready);
        await rig.SettleAsync();
        Assert.Equal(120, IlList(rig).Items.Count);

        // Fields, choices, an invalid value and its fix, the toggle, the marker of the tab.
        rig.Find<TextBox>("Hook name").Text = string.Empty;
        await rig.SettleAsync();
        Assert.Contains("The hook name must not be empty.", Texts(rig.Window));
        rig.Find<TextBox>("Hook name").Text = _hurt;
        rig.Find<TextBox>("Description").Text = "d";
        rig.Find<TextBox>("Category").Text = "c";
        rig.Find<TextBox>("Injection index").Text = "-3";
        rig.Find<ListBox>("Return behavior").SelectedValue = ReturnBehavior.Continue;
        rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
        rig.Find<TextBox>("Argument string").Text = "banana";
        rig.Find<CheckBox>("Disabled").IsChecked = true;
        rig.Find<CheckBox>("Deprecated").IsChecked = true;
        rig.Find<TextBox>("Replacement hook").Text = "OnPlayerHurtV2";
        rig.Find<DatePicker>("Removal date").Text = "not a date";
        await rig.SettleAsync();
        Assert.True(simple.HasErrors);
        Assert.Contains(Texts(rig.Window), static text => text.StartsWith("Removal date:", StringComparison.Ordinal));
        rig.Find<DatePicker>("Removal date").SelectedDate = new DateTime(2031, 1, 31);
        await rig.SettleAsync();
        Assert.Contains("The injection index must not be negative.", Texts(rig.Window));
        Assert.Contains(Texts(rig.Window), static text => text.StartsWith("Argument string:", StringComparison.Ordinal));
        rig.Find<TextBox>("Injection index").Text = "90";
        rig.Find<TextBox>("Argument string").Text = "this, p0 => ret";
        Assert.True(simple.Commit());
        await rig.SettleAsync();

        // The hook's index moves, the viewer follows; a read of the game again.
        SetSimpleIndex(rig, _hurt, 20);
        await rig.SettleAsync();
        WindowHelpers.Click(rig.Find<Button>("Reload original code"));
        await WaitForStateAsync(ViewerOf(rig, _hurt), MethodListingState.Ready);
        await rig.SettleAsync();

        // Unavailable states.
        assemblies.Missing = true;
        ViewerOf(rig, _hurt).ReloadCommand.Execute(null);
        await WaitForStateAsync(ViewerOf(rig, _hurt), MethodListingState.MethodNotFound);
        await rig.SettleAsync();
        Assert.Contains(ViewerOf(rig, _hurt).Message!, Texts(rig.Window));
        assemblies.Missing = false;
        assemblies.Failure = new ObjectDisposedException("the assembly");
        ViewerOf(rig, _hurt).ReloadCommand.Execute(null);
        await WaitForStateAsync(ViewerOf(rig, _hurt), MethodListingState.Failed);
        await rig.SettleAsync();
        assemblies.Failure = null;
        ViewerOf(rig, _hurt).ReloadCommand.Execute(null);
        await WaitForStateAsync(ViewerOf(rig, _hurt), MethodListingState.Ready);

        // The Initialize Oxide hook, then back.
        _ = await OpenAsync<InitOxideHookViewModel>(rig, _initOxide);
        Assert.Equal("3", rig.Find<TextBox>("Injection index").Text);
        rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
        await rig.SettleAsync();

        // The Modify hook: rows, every row command, the branch warning, a bad opcode, the unsaved marker.
        _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
        WindowHelpers.Click(rig.Find<Button>("Add instruction"));
        await rig.SettleAsync();
        rig.Find<ComboBox>("Opcode of instruction 1").Text = "banana";
        rig.Find<TextBox>("Operand of instruction 0").Text = "x";
        rig.Find<TextBox>("Remove count").Text = "1";
        rig.Find<ComboBox>("Operand type of instruction 0").SelectedItem = OpType.Instruction;
        await rig.SettleAsync();
        Assert.Contains("Instruction 1: 'banana' is not a known IL opcode.", Texts(rig.Window));
        rig.Find<ComboBox>("Opcode of instruction 1").Text = "nop";
        await rig.SettleAsync();
        WindowHelpers.Click(rig.Find<Button>("Duplicate instruction 1"));
        await rig.SettleAsync();
        WindowHelpers.Click(rig.Find<Button>("Move instruction 1 up"));
        await rig.SettleAsync();
        WindowHelpers.Click(rig.Find<Button>("Move instruction 0 down"));
        await rig.SettleAsync();
        WindowHelpers.Click(rig.Find<Button>("Remove instruction 2"));
        await rig.SettleAsync();
        rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
        await rig.SettleAsync();
        rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[2];
        await rig.SettleAsync();
        Assert.NotEmpty(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Window));
        Assert.True(rig.Find<ItemsControl>("Instructions").Items.Count > 0);

        // A hook of a method with two hooks and a branch: the warning banner, then gone.
        using var branching = await EditorRig.ShowAsync(EditorProjects.BranchingMethod, assemblies: assemblies);
        _ = await OpenAsync<ModifyHookEditorViewModel>(branching, _init);
        WindowHelpers.Click(branching.Find<Button>("Add instruction"));
        await branching.SettleAsync();
        Assert.Contains(_branchWarning, Texts(branching.Window));
        Assert.True(branching.Session.Undo());
        await branching.SettleAsync();
        Assert.DoesNotContain(_branchWarning, Texts(branching.Window));

        // A read-only layer (banner, disabled controls) and a detached editor.
        using var readOnly = await EditorRig.ShowAsync(EditorProjects.ReadOnlyCorpus, assemblies: assemblies);
        _ = await OpenAsync<SimpleHookEditorViewModel>(readOnly, _hurt);
        Assert.Contains("This hook is read-only: its layer cannot be changed.", Texts(readOnly.Window));
        _ = await OpenAsync<ModifyHookEditorViewModel>(readOnly, _init);
        _ = await OpenAsync<InitOxideHookViewModel>(readOnly, _initOxide);
        using var standalone = new SimpleHookEditorViewModel(IdOf(rig, "OnPlayerKilled"), rig.Session, rig.ViewModel.ApplyEdit, rig.Dialogs);
        using var host = await ViewHost<HookEditorTabView>.ShowAsync(new HookEditorTabView { Editor = new SimpleHookEditorView() }, standalone);
        Assert.True(rig.ViewModel.ApplyEdit("Convert", project => HookEdits.ConvertToModify(project, IdOf(rig, "OnPlayerKilled"), [], 0)));
        await host.SettleAsync();
        Assert.Contains("This hook is no longer in the project, or it has become another kind of hook. Close this tab.", Texts(host.Window));
    }

    [Fact]
    public void No_binding_errors_are_reported_in_the_editor_views()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            await ExerciseEditorViewsAsync();
            Assert.Empty(listener.Errors);
        });
    }

    private sealed class FormattedTextWidth
    {
        public FormattedTextWidth(TextBlock block)
        {
            var text = new FormattedText(block.Text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize, Brushes.Black, 1.0);
            Width = text.WidthIncludingTrailingWhitespace;
        }

        public double Width { get; }
    }
}
