using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// What the user typed in a hook editor survives going to another tab and back. A tab of another kind takes the view of this one down; a tab of the same kind keeps the view and gives it
/// another editor. The tests type with the keyboard and leave by a click on the tab (the focus leaves the box first) or without one (the focus is still in the box).
/// </summary>
public class TabSwitchTests
{
    private const string _modify = "ModifyOne";
    private const string _otherModify = "ModifyTwo";
    private const string _simple = "OnPlayerHurt";
    private const string _otherSimple = "OnEntitySpawned";
    private const string _initOxide = "InitOxide";

    /// <summary>
    /// The tab the user goes to, and whether a click takes them there.
    /// </summary>
    public static TheoryData<string, bool> FromModify => new() { { _otherModify, true }, { _otherModify, false }, { _simple, true }, { _simple, false }, { _initOxide, true }, { _initOxide, false } };

    /// <summary>
    /// The tab the user goes to, and whether a click takes them there.
    /// </summary>
    public static TheoryData<string, bool> FromSimple => new() { { _otherSimple, true }, { _otherSimple, false }, { _modify, true }, { _modify, false }, { _initOxide, true }, { _initOxide, false } };

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static Project TwoOfEachKind(string gameFolder)
    {
        var project = EditorProjects.Corpus(gameFolder);
        var layer = project.Layers[0];
        var hooks = layer.Manifests[0].Hooks
            .Add(EditorProjects.Modify(_modify, EditorProjects.Main, "BasePlayer") with
            {
                Instructions = [HookEdits.NewInstruction("nop", OpType.None, null), HookEdits.NewInstruction("ldc_i4", OpType.Int32, "5")],
            })
            .Add(EditorProjects.Modify(_otherModify, EditorProjects.Main, "BasePlayer") with
            {
                InjectionIndex = 4,
                Instructions = [HookEdits.NewInstruction("ldarg_0", OpType.None, null), HookEdits.NewInstruction("ldstr", OpType.String, "two"), HookEdits.NewInstruction("pop", OpType.None, null)],
            });

        return project with { Layers = [layer with { Manifests = layer.Manifests.SetItem(0, layer.Manifests[0] with { Hooks = hooks }) }] };
    }

    /// <summary>
    /// Opens the tab the user goes to and then the tab the user works in, which is in front.
    /// </summary>
    private static async Task<(T Editor, HookEditorViewModel Other)> OpenAsync<T>(EditorRig rig, string name, string other)
        where T : HookEditorViewModel
    {
        foreach (var hook in new[] { other, name })
        {
            rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(row => row.Name == hook).Id);
            await rig.SettleAsync();
        }

        return (Assert.IsAssignableFrom<T>(rig.ViewModel.SelectedTab!.Content), Editor(rig, other));
    }

    private static HookEditorViewModel Editor(EditorRig rig, string name) => rig.ViewModel.Tabs.Select(static tab => tab.Content).OfType<HookEditorViewModel>().Single(editor => editor.Name == name);

    private static HookDefinition HookOf(EditorRig rig, string name) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Name == name);

    /// <summary>
    /// Replaces the text of a box the way a user does: focus, select all, type.
    /// </summary>
    private static async Task TypeAsync(EditorRig rig, UIElement box, string text)
    {
        // An editable choice box hands the focus to its own text box (and answers false).
        _ = box.Focus();
        Assert.True(box.IsKeyboardFocusWithin);
        await rig.SettleAsync();
        var target = Assert.IsAssignableFrom<TextBox>(Keyboard.FocusedElement);
        target.SelectAll();
        TextInput.Type(target, text);
        await rig.SettleAsync();
    }

    private static async Task GoToAsync(EditorRig rig, string name, bool click)
    {
        var tab = rig.ViewModel.Tabs.Single(tab => tab.Content is HookEditorViewModel editor && editor.Name == name);
        if (click)
        {
            var item = (ListBoxItem)rig.Find<ListBox>("Open tabs").ItemContainerGenerator.ContainerFromItem(tab);
            KeyInput.WithNothingHeld(() => item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent }));
            _ = Mouse.Capture(null);
        }
        else
        {
            rig.ViewModel.SelectedTab = tab;
        }

        await rig.SettleAsync();
        Assert.Same(tab.Content, rig.ViewModel.SelectedTab!.Content);
    }

    private static async Task GoAndComeBackAsync(EditorRig rig, string name, string other, bool click)
    {
        await GoToAsync(rig, other, click);
        await GoToAsync(rig, name, click);
    }

    private static int UndoSteps(EditorRig rig)
    {
        var steps = 0;
        while (rig.Session.Undo())
        {
            steps++;
        }

        return steps;
    }

    // ------------------------------------------------------------------------------------------------------------------------ the Modify editor

    [Theory]
    [MemberData(nameof(FromModify))]
    public void What_was_typed_in_the_rows_and_fields_of_a_Modify_hook_is_there_after_other_tabs(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, otherEditor) = await OpenAsync<ModifyHookEditorViewModel>(rig, _modify, other);
            var otherHook = HookOf(rig, other);

            await TypeAsync(rig, rig.Find<ComboBox>("Opcode of instruction 0"), "ret");
            await GoAndComeBackAsync(rig, _modify, other, click);
            Assert.Equal("ret", rig.Find<ComboBox>("Opcode of instruction 0").Text);
            Assert.Empty(editor.ValidationErrors);

            await TypeAsync(rig, rig.Find<TextBox>("Operand of instruction 1"), "99");
            await GoAndComeBackAsync(rig, _modify, other, click);
            Assert.Equal("99", rig.Find<TextBox>("Operand of instruction 1").Text);

            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Byte;
            await rig.SettleAsync();
            await TypeAsync(rig, rig.Find<TextBox>("Remove count"), "3");
            await GoAndComeBackAsync(rig, _modify, other, click);
            await GoAndComeBackAsync(rig, _modify, other, click);
            Assert.Equal("ret", rig.Find<ComboBox>("Opcode of instruction 0").Text);
            Assert.Equal("ldc_i4", rig.Find<ComboBox>("Opcode of instruction 1").Text);
            Assert.Equal("99", rig.Find<TextBox>("Operand of instruction 1").Text);
            Assert.Equal(OpType.Byte, rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem);
            Assert.Equal("3", rig.Find<TextBox>("Remove count").Text);
            Assert.Empty(editor.ValidationErrors);

            // A click commits each field as the focus leaves it; without one the last field waits, as pending, for the next commit.
            _ = editor.Commit();
            var hook = Assert.IsType<ModifyHook>(HookOf(rig, _modify));
            Assert.Equal(["ret", "ldc_i4"], hook.Instructions.Select(static instruction => instruction.OpCode));
            Assert.Equal("99", Convert.ToString(hook.Instructions[1].Operand, System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(3, hook.RemoveCount);
            Assert.Same(otherHook, HookOf(rig, other));
            Assert.False(otherEditor.HasPendingEdits);
            Assert.InRange(UndoSteps(rig), 1, 4);
        });
    }

    [Theory]
    [MemberData(nameof(FromModify))]
    public void An_unknown_opcode_stays_in_its_box_with_its_error_and_holds_the_operand_typed_after_it(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, _) = await OpenAsync<ModifyHookEditorViewModel>(rig, _modify, other);
            var before = rig.Session.Project;

            await TypeAsync(rig, rig.Find<ComboBox>("Opcode of instruction 0"), "banana");
            await TypeAsync(rig, rig.Find<TextBox>("Operand of instruction 1"), "99");
            await GoAndComeBackAsync(rig, _modify, other, click);

            Assert.Equal("banana", rig.Find<ComboBox>("Opcode of instruction 0").Text);
            Assert.Equal("99", rig.Find<TextBox>("Operand of instruction 1").Text);
            Assert.Contains("Instruction 0: 'banana' is not a known IL opcode.", WindowHelpers.VisibleTexts(rig.Window));
            Assert.Same(before, rig.Session.Project);

            // Fixed, both are applied in one edit.
            await TypeAsync(rig, rig.Find<ComboBox>("Opcode of instruction 0"), "ret");
            await GoAndComeBackAsync(rig, _modify, other, click);
            _ = editor.Commit();
            Assert.Equal("ret", Assert.IsType<ModifyHook>(HookOf(rig, _modify)).Instructions[0].OpCode);
            Assert.Equal(1, UndoSteps(rig));
        });
    }

    [Theory]
    [MemberData(nameof(FromModify))]
    public void An_opcode_typed_in_a_row_that_was_just_added_is_there_after_other_tabs(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, _) = await OpenAsync<ModifyHookEditorViewModel>(rig, _modify, other);

            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            await TypeAsync(rig, rig.Find<ComboBox>("Opcode of instruction 2"), "pop");
            WindowHelpers.Click(rig.Find<Button>("Move instruction 2 up"));
            await rig.SettleAsync();
            await TypeAsync(rig, rig.Find<ComboBox>("Opcode of instruction 0"), "dup");
            await GoAndComeBackAsync(rig, _modify, other, click);

            Assert.Equal(["dup", "pop", "ldc_i4"], editor.Instructions.Select(static row => row.OpCode));
            Assert.Equal(["dup", "pop", "ldc_i4"], Enumerable.Range(0, 3).Select(index => rig.Find<ComboBox>($"Opcode of instruction {index}").Text));
            Assert.Empty(editor.ValidationErrors);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ both editors

    [Theory]
    [InlineData(_modify, _otherModify)]
    [InlineData(_modify, _simple)]
    [InlineData(_simple, _otherSimple)]
    [InlineData(_simple, _modify)]
    public void Going_through_the_tabs_of_unchanged_hooks_makes_no_edit(string name, string other)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, otherEditor) = await OpenAsync<HookEditorViewModel>(rig, name, other);
            var before = rig.Session.Project;

            foreach (var click in new[] { true, false, true })
            {
                Assert.True(rig.Find<TextBox>("Injection index").Focus());
                await GoAndComeBackAsync(rig, name, other, click);
            }

            Assert.Same(before, rig.Session.Project);
            Assert.False(rig.Session.CanUndo);
            Assert.False(editor.HasPendingEdits);
            Assert.False(otherEditor.HasPendingEdits);
        });
    }

    [Theory]
    [InlineData(_modify, _otherModify, "Injection index", true)]
    [InlineData(_modify, _otherModify, "Injection index", false)]
    [InlineData(_modify, _simple, "Injection index", true)]
    [InlineData(_modify, _simple, "Remove count", false)]
    [InlineData(_modify, _otherModify, "Remove count", true)]
    [InlineData(_simple, _otherSimple, "Injection index", true)]
    [InlineData(_simple, _otherSimple, "Injection index", false)]
    [InlineData(_simple, _modify, "Injection index", true)]
    public void Text_that_is_no_number_stays_in_its_own_box_with_its_error(string name, string other, string field, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (_, otherEditor) = await OpenAsync<HookEditorViewModel>(rig, name, other);
            var before = rig.Session.Project;

            await TypeAsync(rig, rig.Find<TextBox>(field), "abc");
            Assert.True(Validation.GetHasError(rig.Find<TextBox>(field)));
            await GoToAsync(rig, other, click);

            // The other hook shows its own number, without an error.
            var index = rig.Find<TextBox>("Injection index");
            Assert.False(Validation.GetHasError(index));
            Assert.NotEqual("abc", index.Text);
            Assert.False(otherEditor.HasPendingEdits);

            await GoToAsync(rig, name, click);
            var box = rig.Find<TextBox>(field);
            Assert.Equal("abc", box.Text);
            Assert.True(Validation.GetHasError(box));
            Assert.Contains("Enter a whole number", WindowHelpers.VisibleTexts(rig.Window));
            Assert.Same(before, rig.Session.Project);

            // A number applies, and the error goes.
            await TypeAsync(rig, box, "6");
            Assert.False(Validation.GetHasError(box));
            Assert.True(KeyInput.Press(box, Key.Enter));
            Assert.Equal(1, UndoSteps(rig));
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the Simple editor

    [Theory]
    [MemberData(nameof(FromSimple))]
    public void What_was_typed_in_the_fields_of_a_Simple_hook_is_there_after_other_tabs(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind, clock: new FixedClock(LauncherRig.Now));
            var (editor, otherEditor) = await OpenAsync<SimpleHookEditorViewModel>(rig, _simple, other);
            var otherHook = HookOf(rig, other);

            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
            await rig.SettleAsync();
            foreach (var (field, text) in new[] { ("Injection index", "7"), ("Category", "Players"), ("Description", "Text"), ("Replacement hook", "Newer"), ("Argument string", "this, p0 => ret") })
            {
                await TypeAsync(rig, rig.Find<TextBox>(field), text);
                await GoAndComeBackAsync(rig, _simple, other, click);
                Assert.Equal(text, rig.Find<TextBox>(field).Text);
            }

            rig.Find<ListBox>("Return behavior").SelectedValue = ReturnBehavior.ExitWhenNonNull;
            await rig.SettleAsync();
            await GoAndComeBackAsync(rig, _simple, other, click);
            Assert.Equal(ReturnBehavior.ExitWhenNonNull, rig.Find<ListBox>("Return behavior").SelectedValue);
            Assert.Equal(new DateTime(2027, 2, 19), rig.Find<DatePicker>("Removal date").SelectedDate);

            // An argument string that does not parse stays, with its error.
            await TypeAsync(rig, rig.Find<TextBox>("Argument string"), "banana");
            await GoAndComeBackAsync(rig, _simple, other, click);
            Assert.Equal("banana", rig.Find<TextBox>("Argument string").Text);
            Assert.True(editor.HasErrors);
            Assert.Same(otherHook, HookOf(rig, other));
            Assert.False(otherEditor.HasPendingEdits);
        });
    }

    [Theory]
    [MemberData(nameof(FromSimple))]
    public void A_removal_date_that_is_typed_stays_with_its_own_hook(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind, clock: new FixedClock(LauncherRig.Now));
            var (editor, otherEditor) = await OpenAsync<SimpleHookEditorViewModel>(rig, _simple, other);
            if (otherEditor is SimpleHookEditorViewModel otherSimple)
            {
                otherSimple.IsDeprecated = true;
                Assert.True(otherSimple.Commit());
            }

            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            await rig.SettleAsync();
            var otherHook = HookOf(rig, other);
            var before = HookOf(rig, _simple);

            // Text that is no date stays in the box with its error.
            await TypeAsync(rig, BoxOf(rig), "not a date");
            await GoToAsync(rig, other, click);
            if (otherEditor is SimpleHookEditorViewModel)
            {
                Assert.DoesNotContain("not a date", BoxOf(rig).Text, StringComparison.Ordinal);
            }

            await GoToAsync(rig, _simple, click);
            Assert.Equal("not a date", BoxOf(rig).Text);
            Assert.True(editor.HasRemovalDateError);
            Assert.Same(before, HookOf(rig, _simple));

            // A date is applied, and the box shows it.
            await TypeAsync(rig, BoxOf(rig), new DateTime(2031, 12, 24).ToString("d", System.Globalization.CultureInfo.CurrentCulture));
            await GoToAsync(rig, other, click);
            Assert.Equal("2031-12-24", editor.RemovalDateText);
            if (click)
            {
                // The focus left the box: the date is applied to its own hook at once, and coming back applies nothing more.
                Assert.Equal(new DateTime(2031, 12, 24), Assert.IsType<SimpleHook>(HookOf(rig, _simple)).Deprecation!.RemovalDate.Date);
                Assert.False(editor.HasPendingEdits);
            }

            var left = rig.Session.Project;
            await GoToAsync(rig, _simple, click);
            if (click)
            {
                Assert.Same(left, rig.Session.Project);
            }
            else
            {
                // The focus never left the box: the date waits, as pending, until the user applies it.
                Assert.True(KeyInput.Press(BoxOf(rig), Key.S, control: true));
                await StaRunner.WaitUntilAsync(() => !rig.ViewModel.IsBusy);
                await rig.SettleAsync();
            }

            Assert.Equal(new DateTime(2031, 12, 24), rig.Find<DatePicker>("Removal date").SelectedDate);
            Assert.Equal(new DateTime(2031, 12, 24), Assert.IsType<SimpleHook>(HookOf(rig, _simple)).Deprecation!.RemovalDate.Date);

            Assert.Same(otherHook, HookOf(rig, other));
            Assert.False(otherEditor.HasPendingEdits);
        });
    }

    [Theory]
    [MemberData(nameof(FromModify))]
    public void A_choice_made_right_before_going_to_another_tab_is_applied_to_its_own_hook(string other, bool click)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, otherEditor) = await OpenAsync<ModifyHookEditorViewModel>(rig, _modify, other);
            var otherHook = HookOf(rig, other);

            // No pause between the change and the tab: the commit of the change is still waiting when the view gets the other editor.
            rig.Find<ComboBox>("Operand type of instruction 1").SelectedItem = OpType.Byte;
            await GoToAsync(rig, other, click);
            Assert.Equal(OpType.Byte, Assert.IsType<ModifyHook>(HookOf(rig, _modify)).Instructions[1].OpType);
            await GoToAsync(rig, _modify, click);

            rig.Find<CheckBox>("Disabled").IsChecked = true;
            await GoToAsync(rig, other, click);
            Assert.True(HookOf(rig, _modify).Disabled);

            await GoToAsync(rig, _modify, click);
            Assert.False(editor.HasPendingEdits);
            Assert.False(otherEditor.HasPendingEdits);
            Assert.Same(otherHook, HookOf(rig, other));
            Assert.Equal(2, UndoSteps(rig));
        });
    }

    [Theory]
    [InlineData(_otherSimple)]
    [InlineData(_modify)]
    public void A_choice_is_held_back_by_a_wrong_number_of_its_own_hook_and_not_by_one_of_the_other(string other)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(TwoOfEachKind);
            var (editor, _) = await OpenAsync<SimpleHookEditorViewModel>(rig, _simple, other);

            await GoToAsync(rig, other, click: true);
            await TypeAsync(rig, rig.Find<TextBox>("Injection index"), "abc");
            await GoToAsync(rig, _simple, click: true);
            rig.Find<ListBox>("Return behavior").SelectedValue = ReturnBehavior.ExitWhenNonNull;
            await GoToAsync(rig, other, click: true);
            Assert.Equal(ReturnBehavior.ExitWhenNonNull, Assert.IsType<SimpleHook>(HookOf(rig, _simple)).ReturnBehavior);

            await GoToAsync(rig, _simple, click: true);
            await TypeAsync(rig, rig.Find<TextBox>("Injection index"), "abc");
            var before = rig.Session.Project;
            rig.Find<ListBox>("Return behavior").SelectedValue = ReturnBehavior.Continue;
            await GoToAsync(rig, other, click: true);
            Assert.Same(before, rig.Session.Project);
            Assert.True(editor.HasPendingEdits);
        });
    }

    private static TextBox BoxOf(EditorRig rig) => WindowHelpers.Descendants<TextBox>(rig.Find<DatePicker>("Removal date")).Single();
}
