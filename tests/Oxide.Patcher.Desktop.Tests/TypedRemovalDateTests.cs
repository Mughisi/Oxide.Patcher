using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// A removal date that is typed into the date box, and that the picker has not taken yet (the box still has the focus), is part of what the editor has: nothing that closes, runs or changes the tab loses it.
/// </summary>
public class TypedRemovalDateTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _typed = "12/24/2031";

    private static readonly DateTime _default = new(2027, 2, 19);
    private static readonly DateTime _day = new(2031, 12, 24);

    /// <summary>
    /// The ways to close the project that leave the focus where it is.
    /// </summary>
    public static TheoryData<string> Closers => new() { "Ctrl+W", "menu", "chip", "window" };

    [Theory]
    [MemberData(nameof(Closers))]
    public void A_typed_date_is_part_of_what_closing_the_project_asks_about(string closer)
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, box) = await DeprecatedAsync();
            using (rig)
            {
                // Saved, so that the typed date is the only change.
                await SaveAsync(rig, box);
                Type(box, _typed);
                rig.Dialogs.SaveAnswer = SaveChoice.Cancel;

                await CloseAsync(rig, box, closer);
                await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 1 && !rig.ViewModel.IsBusy);

                Assert.Empty(rig.Windows.Closed);
                Assert.Equal(_day, DateOf(rig.Session.Project));
            }
        });
    }

    [Theory]
    [MemberData(nameof(Closers))]
    public void A_typed_text_that_is_no_date_is_asked_about_and_is_not_saved_over(string closer)
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, box) = await DeprecatedAsync();
            using (rig)
            {
                await SaveAsync(rig, box);
                var before = rig.Session.Project;
                Type(box, "banana");
                rig.Dialogs.SaveAnswer = SaveChoice.Save;

                await CloseAsync(rig, box, closer);
                await StaRunner.WaitUntilAsync(() => rig.Dialogs.Errors.Count == 1 && !rig.ViewModel.IsBusy);

                Assert.Single(rig.Dialogs.SaveQuestions);
                Assert.Contains("can't be applied", rig.Dialogs.Errors[0].Message, StringComparison.Ordinal);
                Assert.Empty(rig.Windows.Closed);
                Assert.Same(before, rig.Session.Project);
                Assert.True(editor.HasRemovalDateError);
                Assert.Equal("banana", editor.RemovalDateText);
            }
        });
    }

    [Theory]
    [InlineData(Key.F7, PatchWriteMode.DryRun)]
    [InlineData(Key.F5, PatchWriteMode.InPlace)]
    public void A_run_is_of_the_date_that_is_typed(Key key, PatchWriteMode mode)
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, box) = await DeprecatedAsync();
            using (rig)
            {
                Type(box, _typed);

                Assert.True(KeyInput.Press(box, key));
                await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1);

                Assert.Equal(mode, rig.Runner.Requests[0].WriteMode);
                Assert.Equal(_day, DateOf(rig.Runner.Requests[0].Project.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static hook => hook.Hook)));
            }
        });
    }

    [Theory]
    [InlineData(_typed)]
    [InlineData("banana")]
    public void A_typed_date_is_kept_when_Ctrl_comma_changes_the_tab(string typed)
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, box) = await DeprecatedAsync();
            using (rig)
            {
                await SaveAsync(rig, box);
                Type(box, typed);
                var tab = rig.ViewModel.SelectedTab!;

                Assert.True(KeyInput.Press(box, Key.OemComma, control: true));
                await rig.SettleAsync();
                Assert.Equal(TabId.Settings, rig.ViewModel.SelectedTab!.Id);
                Assert.True(editor.HasPendingEdits || DateOf(rig.Session.Project) == _day);

                // Back on the hook, the box shows what was typed (a date in the picker's own spelling).
                rig.ViewModel.SelectedTab = tab;
                await rig.SettleAsync();
                var back = BoxOf(rig);
                Assert.Equal(typed, back.Text);

                // And closing asks: the typed text was not dropped with the view.
                rig.Dialogs.SaveAnswer = SaveChoice.Cancel;
                Assert.True(KeyInput.Press(back, Key.W, control: true));
                await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 1 && !rig.ViewModel.IsBusy);
                Assert.Empty(rig.Windows.Closed);
                if (typed == _typed)
                {
                    Assert.Equal(_day, DateOf(rig.Session.Project));
                }
                else
                {
                    Assert.Equal(typed, editor.RemovalDateText);
                    Assert.Equal(_default, DateOf(rig.Session.Project));
                }
            }
        });
    }

    [Fact]
    public void Typing_a_date_marks_the_tab_and_neither_applies_it_nor_rewrites_the_box()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, box) = await DeprecatedAsync();
            using (rig)
            {
                var before = rig.Session.Project;
                Assert.True(box.Focus());
                box.SelectAll();

                var soFar = string.Empty;
                foreach (var character in _typed)
                {
                    soFar += character;
                    TextInput.Type(box, character.ToString());
                    await rig.SettleAsync();
                    Assert.Equal(soFar, box.Text);
                }

                Assert.True(editor.HasPendingEdits);
                Assert.False(editor.HasRemovalDateError);
                Assert.Same(before, rig.Session.Project);

                // Typed back to the day the hook has: nothing is pending.
                Type(box, "2/19/2027");
                Assert.False(editor.HasPendingEdits);
                Assert.Same(before, rig.Session.Project);
            }
        });
    }

    [Fact]
    public void Junk_that_Enter_hands_to_the_picker_is_still_asked_about()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, box) = await DeprecatedAsync();
            using (rig)
            {
                await SaveAsync(rig, box);
                Type(box, "banana");

                _ = KeyInput.Press(box, Key.Enter);
                await rig.SettleAsync();
                Assert.Equal("banana", box.Text);
                Assert.True(editor.HasRemovalDateError);

                rig.Dialogs.SaveAnswer = SaveChoice.Cancel;
                Assert.True(KeyInput.Press(box, Key.W, control: true));
                await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 1 && !rig.ViewModel.IsBusy);
                Assert.Empty(rig.Windows.Closed);
                Assert.Equal("banana", editor.RemovalDateText);
            }
        });
    }

    [Fact]
    public void A_typed_date_that_a_reload_of_the_hook_drops_leaves_the_box_too()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, box) = await DeprecatedAsync();
            using (rig)
            {
                var shown = box.Text;
                Type(box, _typed);

                // The hook changes from outside the editor (like an undo), its date does not.
                Assert.True(rig.ViewModel.ApplyEdit("Rename", static project => project with
                {
                    Layers = [.. project.Layers.Select(static layer => layer with
                    {
                        Manifests = [.. layer.Manifests.Select(static manifest => manifest with
                        {
                            Hooks = [.. manifest.Hooks.Select(static hook => hook.Name == _hurt ? hook with { Category = "Players" } : hook)],
                        })],
                    })],
                }));
                await rig.SettleAsync();

                Assert.False(editor.HasPendingEdits);
                Assert.Equal(shown, box.Text);
                Assert.Equal(_default, DateOf(rig.Session.Project));
            }
        });
    }

    private static async Task<(EditorRig Rig, SimpleHookEditorViewModel Editor, TextBox Box)> DeprecatedAsync()
    {
        var rig = await EditorRig.ShowAsync(clock: new FixedClock(LauncherRig.Now));
        rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(static row => row.Name == _hurt).Id);
        await rig.SettleAsync();
        var editor = Assert.IsType<SimpleHookEditorViewModel>(rig.ViewModel.SelectedTab!.Content);
        rig.Find<CheckBox>("Deprecated").IsChecked = true;
        await rig.SettleAsync();

        return (rig, editor, BoxOf(rig));
    }

    private static TextBox BoxOf(EditorRig rig)
    {
        var picker = rig.Find<DatePicker>("Removal date");
        picker.Language = XmlLanguage.GetLanguage("en-US");

        return WindowHelpers.Descendants<TextBox>(picker).Single();
    }

    /// <summary>
    /// Types over what the box holds, as the keyboard does; the focus stays in the box.
    /// </summary>
    private static void Type(TextBox box, string text)
    {
        Assert.True(box.Focus());
        box.SelectAll();
        TextInput.Type(box, text);
        Assert.Equal(text, box.Text);
    }

    private static async Task SaveAsync(EditorRig rig, TextBox box)
    {
        await rig.ViewModel.SaveCommand.ExecuteAsync(null);
        await rig.SettleAsync();
        Assert.False(rig.Session.IsDirty);
        Assert.True(box.Focus());
    }

    private static async Task CloseAsync(EditorRig rig, TextBox box, string closer)
    {
        switch (closer)
        {
            case "Ctrl+W":
                Assert.True(KeyInput.Press(box, Key.W, control: true));
                break;
            case "menu":
                var menu = rig.Find<MenuItem>("Main menu");
                menu.IsSubmenuOpen = true;
                await rig.SettleAsync();
                var item = menu.Items.OfType<MenuItem>().Single(static item => AutomationProperties.GetName(item) == "Close project");
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
                break;
            case "chip":
                WindowHelpers.Click(rig.Find<Button>("Close project"));
                break;
            default:
                rig.Window.Close();
                break;
        }
    }

    private static DateTime DateOf(Project project) => DateOf(project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks));

    private static DateTime DateOf(IEnumerable<HookDefinition> hooks) => hooks.OfType<SimpleHook>().Single(static hook => hook.Name == _hurt).Deprecation!.RemovalDate.Date;
}
