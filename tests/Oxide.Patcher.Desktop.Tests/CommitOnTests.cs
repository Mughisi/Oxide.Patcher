using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Behaviors;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The <see cref="CommitOn"/> attached behavior: which event of which control asks the editor to apply what is pending.
/// </summary>
public class CommitOnTests
{
    /// <summary>
    /// A shown window with a stack panel (that has the editor), over a real session and a Simple editor.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private Rig(EditorRig editorRig, SimpleHookEditorViewModel editor, ViewHost<StackPanel> host)
        {
            EditorRig = editorRig;
            Editor = editor;
            Host = host;
        }

        public EditorRig EditorRig { get; }

        public SimpleHookEditorViewModel Editor { get; }

        public ViewHost<StackPanel> Host { get; }

        public StackPanel Panel => Host.View;

        public static async Task<Rig> CreateAsync(Action<StackPanel, SimpleHookEditorViewModel> build, bool setEditor = true)
        {
            var editorRig = await EditorRig.ShowAsync(show: false);
            var id = editorRig.ViewModel.HookList.Items.Single(static row => row.Name == "OnPlayerHurt").Id;
            var editor = new SimpleHookEditorViewModel(id, editorRig.Session, editorRig.ViewModel.ApplyEdit, editorRig.Dialogs);
            var panel = new StackPanel();
            if (setEditor)
            {
                CommitOn.SetEditor(panel, editor);
            }

            build(panel, editor);
            var host = await ViewHost<StackPanel>.ShowAsync(panel, null, 400, 300);

            return new Rig(editorRig, editor, host);
        }

        public int UndoSteps()
        {
            var steps = 0;
            while (EditorRig.Session.Undo())
            {
                steps++;
            }

            return steps;
        }

        public void Dispose()
        {
            Host.Dispose();
            Editor.Dispose();
            EditorRig.Dispose();
        }
    }

    private static TextBox DescriptionBox(SimpleHookEditorViewModel editor, CommitTriggers triggers)
    {
        var box = new TextBox();
        _ = box.SetBinding(TextBox.TextProperty, new Binding(nameof(SimpleHookEditorViewModel.Description)) { Source = editor, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        CommitOn.SetTriggers(box, triggers);

        return box;
    }

    private static void LoseFocus(UIElement element) => element.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent, element));

    [Fact]
    public void LostFocus_applies_the_pending_text_as_one_edit()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox box = null!;
            using var rig = await Rig.CreateAsync((panel, editor) => panel.Children.Add(box = DescriptionBox(editor, CommitTriggers.LostFocus)));

            box.Text = "typed";
            Assert.Equal("typed", rig.Editor.Description);
            Assert.False(rig.EditorRig.Session.CanUndo);
            LoseFocus(box);
            Assert.True(rig.EditorRig.Session.CanUndo);
            Assert.Equal(1, rig.UndoSteps());

            // Nothing pending: losing the focus again changes nothing.
            LoseFocus(box);
            Assert.False(rig.EditorRig.Session.CanUndo);
        });
    }

    [Fact]
    public void Only_the_keys_of_the_triggers_commit_and_the_key_is_handled_only_when_it_did()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox enter = null!;
            TextBox ctrlEnter = null!;
            TextBox lostFocusOnly = null!;
            using var rig = await Rig.CreateAsync((panel, editor) =>
            {
                panel.Children.Add(enter = DescriptionBox(editor, CommitTriggers.Enter));
                panel.Children.Add(ctrlEnter = DescriptionBox(editor, CommitTriggers.CtrlEnter));
                panel.Children.Add(lostFocusOnly = DescriptionBox(editor, CommitTriggers.LostFocus));
            });

            // A control that has no key trigger leaves the key alone.
            lostFocusOnly.Text = "a";
            Assert.False(KeyInput.Press(lostFocusOnly, Key.Enter));
            Assert.False(KeyInput.Press(lostFocusOnly, Key.Enter, control: true));
            Assert.False(rig.EditorRig.Session.CanUndo);

            // Enter commits where Enter is the trigger, and Ctrl+Enter does not; the other way round for the multi-line box.
            Assert.False(KeyInput.Press(enter, Key.Enter, control: true));
            Assert.False(KeyInput.Press(ctrlEnter, Key.Enter));
            Assert.False(KeyInput.Press(enter, Key.A));
            Assert.False(rig.EditorRig.Session.CanUndo);
            Assert.True(KeyInput.Press(enter, Key.Enter));
            Assert.Equal(1, rig.UndoSteps());
            Assert.Null(rig.Editor.Description);

            ctrlEnter.Text = "b";
            Assert.True(KeyInput.Press(ctrlEnter, Key.Enter, control: true));
            Assert.Equal(1, rig.UndoSteps());
        });
    }

    [Fact]
    public void BeforeSave_applies_the_pending_text_on_Ctrl_S_and_leaves_the_key_to_the_window()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox box = null!;
            TextBox plain = null!;
            using var rig = await Rig.CreateAsync((panel, editor) =>
            {
                panel.Children.Add(box = DescriptionBox(editor, CommitTriggers.BeforeSave));
                panel.Children.Add(plain = DescriptionBox(editor, CommitTriggers.Enter));
            });

            plain.Text = "x";
            Assert.False(KeyInput.Press(plain, Key.S, control: true));
            Assert.False(rig.EditorRig.Session.CanUndo);

            box.Text = "typed";
            Assert.False(KeyInput.Press(box, Key.S, control: true));
            Assert.True(rig.EditorRig.Session.CanUndo);
            Assert.Equal(1, rig.UndoSteps());
        });
    }

    [Fact]
    public void BeforeSave_applies_the_other_pending_text_even_while_a_whole_number_box_holds_text_that_is_not_a_number()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox box = null!;
            TextBox index = null!;
            using var rig = await Rig.CreateAsync((panel, editor) =>
            {
                panel.Children.Add(box = DescriptionBox(editor, CommitTriggers.BeforeSave | CommitTriggers.Enter));
                index = new TextBox();
                _ = index.SetBinding(TextBox.TextProperty, new Binding(nameof(SimpleHookEditorViewModel.InjectionIndex)) { Source = editor, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, ValidatesOnExceptions = true });
                panel.Children.Add(index);
            });
            var before = rig.Editor.InjectionIndex;

            box.Text = "typed";
            index.Text = "abc";
            Assert.True(Validation.GetHasError(index));

            // Enter holds back: a number box that is wrong would make "applied" look like everything was.
            Assert.True(KeyInput.Press(box, Key.Enter));
            Assert.False(rig.EditorRig.Session.CanUndo);

            // Ctrl+S saves what can be saved: the text is applied, the number box keeps its error and its text, and the editor still has the last good number.
            Assert.False(KeyInput.Press(box, Key.S, control: true));
            Assert.True(rig.EditorRig.Session.CanUndo);
            Assert.Equal("typed", rig.Editor.Description);
            Assert.True(Validation.GetHasError(index));
            Assert.Equal("abc", index.Text);
            Assert.Equal(before, rig.Editor.InjectionIndex);
            Assert.Equal(1, rig.UndoSteps());
        });
    }

    [Fact]
    public void A_selection_or_toggle_change_commits_after_the_property_is_set_and_only_once_the_control_is_loaded()
    {
        StaRunner.RunAsync(async () =>
        {
            ComboBox combo = null!;
            CheckBox check = null!;
            using var rig = await Rig.CreateAsync((panel, editor) =>
            {
                combo = new ComboBox { ItemsSource = Enum.GetValues<ReturnBehavior>() };
                _ = combo.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(SimpleHookEditorViewModel.ReturnBehavior)) { Source = editor });
                CommitOn.SetTriggers(combo, CommitTriggers.Changed);
                check = new CheckBox();
                _ = check.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(SimpleHookEditorViewModel.Disabled)) { Source = editor });
                CommitOn.SetTriggers(check, CommitTriggers.Changed);
                panel.Children.Add(combo);
                panel.Children.Add(check);
            });
            await rig.Host.SettleAsync();

            // The first selection came from the view-model while the control was loading: no edit.
            Assert.False(rig.EditorRig.Session.CanUndo);

            combo.SelectedItem = ReturnBehavior.Continue;
            await rig.Host.SettleAsync();
            var hook = rig.EditorRig.Session.Project.Layers[0].Manifests[0].Hooks.OfType<SimpleHook>().Single(static h => h.Name == "OnPlayerHurt");
            Assert.Equal(ReturnBehavior.Continue, hook.ReturnBehavior);
            check.IsChecked = true;
            await rig.Host.SettleAsync();
            Assert.True(rig.EditorRig.Session.Project.Layers[0].Manifests[0].Hooks.OfType<SimpleHook>().Single(static h => h.Name == "OnPlayerHurt").Disabled);
            Assert.Equal(2, rig.UndoSteps());

            // An undo reloads the fields, which changes the controls: that is not the user's change, and nothing is applied on top of the undo.
            await rig.Host.SettleAsync();
            Assert.Equal(ReturnBehavior.ExitWhenValidType, combo.SelectedItem);
            Assert.False(rig.EditorRig.Session.CanUndo);
        });
    }

    [Fact]
    public void A_control_that_is_not_loaded_does_not_commit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var editorRig = await EditorRig.ShowAsync(show: false);
            var id = editorRig.ViewModel.HookList.Items.Single(static row => row.Name == "OnPlayerHurt").Id;
            using var editor = new SimpleHookEditorViewModel(id, editorRig.Session, editorRig.ViewModel.ApplyEdit, editorRig.Dialogs);
            var combo = new ComboBox { ItemsSource = Enum.GetValues<ReturnBehavior>() };
            _ = combo.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(SimpleHookEditorViewModel.ReturnBehavior)) { Source = editor });
            CommitOn.SetEditor(combo, editor);
            CommitOn.SetTriggers(combo, CommitTriggers.Changed);

            combo.SelectedItem = ReturnBehavior.Continue;
            await LauncherRig.SettleAsync(editorRig.Window);
            Assert.Equal(ReturnBehavior.Continue, editor.ReturnBehavior);
            Assert.False(editorRig.Session.CanUndo);
        });
    }

    [Fact]
    public void The_editor_is_inherited_and_a_control_without_one_does_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox inheriting = null!;
            using var rig = await Rig.CreateAsync((panel, editor) => panel.Children.Add(inheriting = DescriptionBox(editor, CommitTriggers.LostFocus | CommitTriggers.Enter)));
            Assert.Same(rig.Editor, CommitOn.GetEditor(inheriting));

            // Without an editor the triggers are harmless.
            using var none = await Rig.CreateAsync((panel, editor) => panel.Children.Add(DescriptionBox(editor, CommitTriggers.LostFocus | CommitTriggers.Enter)), setEditor: false);
            var box = Assert.IsType<TextBox>(none.Panel.Children[0]);
            Assert.Null(CommitOn.GetEditor(box));
            box.Text = "typed";
            LoseFocus(box);
            Assert.False(KeyInput.Press(box, Key.Enter));
            Assert.False(none.EditorRig.Session.CanUndo);
        });
    }

    [Fact]
    public void Changing_the_triggers_replaces_the_old_ones()
    {
        StaRunner.RunAsync(async () =>
        {
            TextBox box = null!;
            using var rig = await Rig.CreateAsync((panel, editor) => panel.Children.Add(box = DescriptionBox(editor, CommitTriggers.LostFocus)));

            CommitOn.SetTriggers(box, CommitTriggers.Enter);
            box.Text = "typed";
            LoseFocus(box);
            Assert.False(rig.EditorRig.Session.CanUndo);
            Assert.True(KeyInput.Press(box, Key.Enter));
            Assert.Equal(1, rig.UndoSteps());

            CommitOn.SetTriggers(box, CommitTriggers.None);
            box.Text = "again";
            LoseFocus(box);
            Assert.False(KeyInput.Press(box, Key.Enter));
            Assert.False(rig.EditorRig.Session.CanUndo);

            // Both at once.
            CommitOn.SetTriggers(box, CommitTriggers.LostFocus | CommitTriggers.Enter);
            LoseFocus(box);
            Assert.Equal(1, rig.UndoSteps());
        });
    }
}
