using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Picking a place for a hook in the views: the button on the selected line and on the selected row, the double click and Ctrl+Enter.
/// </summary>
public sealed class HookPickingViewTests
{
    private const string _first = "OnPlayerHurt";
    private const string _behind = "OnPlayerHurtStart";
    private const string _patch = "OnPlayerHurt [patch]";
    private const string _health = "_health -= ";
    private const string _armour = "_armour = ";
    private const string _replace = "Replace this instruction";
    private const string _replaceTip = "Removes this instruction and puts a copy of it in the hook, to edit";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The sample game, really decompiled, with the hooks before each one applied.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private readonly GameAssemblyService _assemblies = new();
        private readonly GameCodeService _code = new();
        private readonly MethodPreviewService _previews;

        private Rig() => _previews = new MethodPreviewService(_code);

        public EditorRig Editor { get; private set; } = null!;

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Editor = await EditorRig.ShowAsync(Build, withOxideCore: false, assemblies: rig._assemblies, code: rig._code, previews: rig._previews);
            rig.Editor.Window.Width = 1440;
            rig.Editor.Window.Height = 960;

            return rig;
        }

        // In this order: a Simple hook, one behind it, and an IL hook behind both.
        private static Project Build(string gameFolder)
        {
            var project = StandInOxideCore.CreateGame(gameFolder);
            var layer = project.Layers[0];
            var manifest = layer.Manifests[0];
            var hooks = manifest.Hooks.Select(static hook => hook with { Order = hook.Name switch { _first => 0, _behind => 1, _ => 2 } });

            return project with { Layers = [layer with { Manifests = [manifest with { Hooks = [.. hooks] }] }] };
        }

        public async Task<(HookEditorViewModel Editor, MethodCodeViewModel Pane)> OpenAsync(string name)
        {
            Editor.ViewModel.OpenHookCommand.Execute(Editor.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
            var editor = (HookEditorViewModel)Editor.ViewModel.SelectedTab!.Content!;
            await ReadyAsync(editor.OriginalCode!);

            return (editor, editor.OriginalCode!);
        }

        public async Task<MethodCodeViewModel> OpenMethodAsync()
        {
            Editor.ViewModel.OpenMethodCommand.Execute(MethodKey.Of(HookOf(_first)));
            var pane = (MethodCodeViewModel)Editor.ViewModel.SelectedTab!.Content!;
            await ReadyAsync(pane);

            return pane;
        }

        private async Task ReadyAsync(MethodCodeViewModel pane)
        {
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, _timeout);
            await pane.PreviewWork.WaitAsync(_timeout);
            await pane.WeaveWork.WaitAsync(_timeout);
            await Editor.SettleAsync();
        }

        public HookDefinition HookOf(string name) => Hooks().Single(hook => hook.Name == name);

        public IReadOnlyList<HookDefinition> Hooks() => [.. Editor.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

        public MethodCodePaneView View => WindowHelpers.Descendants<MethodCodePaneView>(Editor.Window).Single();

        public CodeView Code => WindowHelpers.Descendants<CodeView>(View).Single();

        public MethodListingView Listing => WindowHelpers.Descendants<MethodListingView>(View).Single();

        public async Task ClickLineAsync(int line, int clicks = 1)
        {
            Code.ScrollToLine(line);
            await Editor.SettleAsync();
            CodeViewMouse.Click(Code, line, clicks);
            await FinishAsync();
        }

        public async Task<ListBoxItem> RowAsync(int index)
        {
            var list = WindowHelpers.Descendants<ListBox>(Listing).Single(static box => AutomationProperties.GetName(box) == "Original IL instructions");
            var item = list.Items.OfType<ListedInstructionRow>().Single(row => row.Index == index);
            list.ScrollIntoView(item);
            await Editor.SettleAsync();

            return (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
        }

        public async Task ClickRowAsync(int index, int clicks = 1)
        {
            var row = await RowAsync(index);
            Listing.PointerModifiers = static () => ModifierKeys.None;
            foreach (var click in Enumerable.Range(1, clicks))
            {
                Raise(row, Mouse.PreviewMouseDownEvent, click);
                if (!row.IsSelected)
                {
                    ItemsControl.ItemsControlFromItemContainer(row).SetValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, row.DataContext);
                }

                Raise(row, Mouse.MouseUpEvent, click);
            }

            await FinishAsync();
        }

        public static void Raise(UIElement row, RoutedEvent what, int clicks)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = what };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
            row.RaiseEvent(args);
        }

        // What a pick started is done, and drawn.
        public async Task FinishAsync()
        {
            await Editor.SettleAsync();
            if (Editor.ViewModel.SelectedTab?.Content is HookEditorViewModel { OriginalCode: { } pane })
            {
                await (pane.PickCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout);
                await ReadyAsync(pane);
            }

            await (Editor.ViewModel.HookThisMethodCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout);
            await Editor.SettleAsync();
        }

        public void Dispose()
        {
            Editor.Dispose();
            _previews.Dispose();
            _code.Dispose();
            _assemblies.Dispose();
        }
    }

    private static List<Button> Buttons(DependencyObject root) =>
        [.. WindowHelpers.Descendants<Button>(root).Where(static button => AutomationProperties.GetName(button) is "Move hook here" or "Hook here" && button.IsVisible)];

    private static List<Button> Named(DependencyObject root, string name) =>
        [.. WindowHelpers.Descendants<Button>(root).Where(button => AutomationProperties.GetName(button) == name && button.IsVisible)];

    private static HeaderedContentControl InsertedCard(Rig rig) =>
        WindowHelpers.Descendants<HeaderedContentControl>(rig.Editor.Window).Single(static card => card.Header is "INSTRUCTIONS INSERTED");

    private static int LineOf(MethodCodeViewModel pane, string text) => Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

    private static int EntryOf(MethodCodeViewModel pane, string text) => pane.Decompiled!.StatementAtLine(LineOf(pane, text))!.EntryInstruction!.Value;

    private static (int Index, IndexBase Base) PlaceOf(HookDefinition hook) => hook is SimpleHook simple ? (simple.InjectionIndex, simple.IndexBase) : (((ModifyHook)hook).InjectionIndex, ((ModifyHook)hook).IndexBase);

    // Where the instruction a hook is at is in the body shown.
    private static int ShownAt(Rig rig, MethodCodeViewModel pane, string hook) =>
        PlaceOf(rig.HookOf(hook)) is (var index, IndexBase.Original) ? pane.Preview!.Rows.Single(row => row.OriginalIndex == index).Instruction.Index : PlaceOf(rig.HookOf(hook)).Index;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_Hook_here_button_appears_on_the_selected_line_or_row_and_not_on_another_line_under_the_mouse(bool ofMethod)
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var pane = ofMethod ? await rig.OpenMethodAsync() : (await rig.OpenAsync(_behind)).Pane;
            var (name, tip) = ofMethod ? ("Hook here", "Add a hook here") : ("Move hook here", "Move this hook here");
            var line = LineOf(pane, _health);
            await rig.ClickLineAsync(line);

            var button = Assert.Single(Buttons(rig.View));
            Assert.Contains(button, Buttons(rig.Code));
            Assert.Equal((name, name, tip, tip), ((string)button.Content, AutomationProperties.GetName(button), (string)button.ToolTip, AutomationProperties.GetHelpText(button)));
            Assert.True(button.IsEnabled);
            Assert.True(button.IsTabStop);
            var top = button.TranslatePoint(default, rig.Code).Y;

            // The mouse over another line, and over another row, brings none.
            var other = LineOf(pane, _armour);
            CodeViewMouse.Move(rig.Code, other);
            (await rig.RowAsync(EntryOf(pane, _armour))).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
            await rig.Editor.SettleAsync();
            Assert.Same(button, Assert.Single(Buttons(rig.View)));
            Assert.Equal(top, button.TranslatePoint(default, rig.Code).Y, 0.5);

            // The keyboard takes it along.
            var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
            Assert.True(area.Focus());
            Assert.True(KeyInput.Press(area, Key.Down));
            await rig.Editor.SettleAsync();
            Assert.NotEqual(line, pane.SelectedLine);
            Assert.NotEqual(top, Assert.Single(Buttons(rig.View)).TranslatePoint(default, rig.Code).Y);

            // A selected row has its own.
            await rig.ClickRowAsync(EntryOf(pane, _armour));
            button = Assert.Single(Buttons(rig.Listing));
            Assert.Equal((name, tip), ((string)button.Content, (string)button.ToolTip));
            Assert.True(button.IsEnabled);
            Assert.Same(button, Assert.Single(Buttons(await rig.RowAsync(EntryOf(pane, _armour)))));
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void The_button_moves_the_hook_and_in_a_method_tab_makes_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_behind);
            await rig.ClickLineAsync(LineOf(pane, _health));
            var row = EntryOf(pane, _health);

            WindowHelpers.Click(Assert.Single(Buttons(rig.Code)));
            await rig.FinishAsync();
            Assert.Equal(row, ShownAt(rig, pane, _behind));
            Assert.Equal(IndexBase.Original, PlaceOf(rig.HookOf(_behind)).Base);

            var method = await rig.OpenMethodAsync();
            await rig.ClickRowAsync(EntryOf(method, _armour));
            var picked = method.RowOffer!.Row;
            var count = rig.Hooks().Count;
            WindowHelpers.Click(Assert.Single(Buttons(rig.Listing)));
            await rig.FinishAsync();

            Assert.Null(rig.Editor.ViewModel.Error);
            Assert.Equal(count + 1, rig.Hooks().Count);
            Assert.Equal((picked!.Value, IndexBase.Modified), PlaceOf(rig.Hooks()[^1]));
        });
    }

    [Fact]
    public void A_disabled_button_shows_its_reason()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_behind);

            void IsOff(DependencyObject part, string reason)
            {
                var button = Assert.Single(Buttons(part));
                Assert.False(button.IsEnabled);
                Assert.True(ToolTipService.GetShowOnDisabled(button));
                Assert.Equal((reason, reason), ((string)button.ToolTip, AutomationProperties.GetHelpText(button)));
            }

            await rig.ClickLineAsync(LineOf(pane, "public void Hurt"));
            IsOff(rig.Code, "The method header, not a statement");
            await rig.ClickLineAsync(LineOf(pane, "{"));
            IsOff(rig.Code, "A brace, not a statement");

            // The line of a row in the middle of a statement can be picked, the row cannot.
            await rig.ClickRowAsync(EntryOf(pane, _health) + 1);
            IsOff(rig.Listing, $"Halfway through line {LineOf(pane, _health)}");
            Assert.True(Assert.Single(Buttons(rig.Code)).IsEnabled);

            await rig.ClickRowAsync(pane.Preview!.Rows.First(static row => row.Hook is not null).Instruction.Index + 1);
            IsOff(rig.Listing, "Inside the code of " + _first);
            Assert.False(rig.Editor.Session.CanUndo);
        });
    }

    [Fact]
    public void The_index_base_list_is_gone_from_every_editor()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            foreach (var hook in new[] { _first, _patch })
            {
                _ = await rig.OpenAsync(hook);

                Assert.DoesNotContain(WindowHelpers.Descendants<FrameworkElement>(rig.Editor.Window), static element => AutomationProperties.GetName(element).Contains("index base", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(WindowHelpers.VisibleTexts(rig.Editor.Window), static text => text.Contains("The index counts", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(WindowHelpers.Descendants<ComboBox>(rig.Editor.Window), static box => box.Items.OfType<IndexBase>().Any());
            }
        });
    }

    [Theory]
    [InlineData(_behind)]
    [InlineData(_patch)]
    public void A_double_click_and_Ctrl_Enter_do_the_same_as_the_button(string hook)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(hook);
            async Task MovesToAsync(int row, Func<Task> act)
            {
                await act();
                Assert.Equal(row, ShownAt(rig, pane, hook));
                Assert.True(rig.Editor.Session.Undo());
                Assert.False(rig.Editor.Session.CanUndo);
                await rig.FinishAsync();
            }

            var row = EntryOf(pane, _health);
            await MovesToAsync(row, () => rig.ClickLineAsync(LineOf(pane, _health), clicks: 2));
            await MovesToAsync(row, () => rig.ClickRowAsync(row, clicks: 2));
            await MovesToAsync(row, async () =>
            {
                await rig.ClickLineAsync(LineOf(pane, _health));
                var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
                Assert.True(area.Focus());
                Assert.True(KeyInput.Press(area, Key.Enter, control: true));
                await rig.FinishAsync();
            });
            await MovesToAsync(row, async () =>
            {
                await rig.ClickRowAsync(row);
                var item = await rig.RowAsync(row);
                Assert.True(item.Focus());
                _ = KeyInput.Press(item, Key.Enter, control: true);
                await rig.FinishAsync();
            });

            // In the middle of a statement only the IL hook has a place.
            await rig.ClickRowAsync(row + 1, clicks: 2);
            Assert.Equal(hook == _patch, rig.Editor.Session.CanUndo);
            if (hook == _patch)
            {
                Assert.Equal(row + 1, ShownAt(rig, pane, hook));
            }
        });
    }

    [Fact]
    public void A_double_click_that_ends_on_another_row_picks_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_patch);
            var row = EntryOf(pane, _health);
            await rig.ClickRowAsync(row);
            var pressed = await rig.RowAsync(row);
            var other = await rig.RowAsync(row + 1);

            Rig.Raise(pressed, Mouse.PreviewMouseDownEvent, 2);
            Rig.Raise(other, Mouse.MouseUpEvent, 2);
            await rig.FinishAsync();
            Assert.False(rig.Editor.Session.CanUndo);

            Rig.Raise(pressed, Mouse.PreviewMouseDownEvent, 2);
            Rig.Raise(pressed, Mouse.MouseUpEvent, 2);
            await rig.FinishAsync();
            Assert.Equal(row, ShownAt(rig, pane, _patch));
        });
    }

    [Fact]
    public void With_several_rows_selected_Ctrl_Enter_moves_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_patch);
            var row = EntryOf(pane, _health);
            await rig.ClickRowAsync(row);
            var item = await rig.RowAsync(row);
            (await rig.RowAsync(row + 1)).IsSelected = true;
            await rig.Editor.SettleAsync();
            Assert.Empty(Buttons(rig.Listing));

            Assert.True(item.Focus());
            _ = KeyInput.Press(item, Key.Enter, control: true);
            await rig.FinishAsync();

            Assert.False(rig.Editor.Session.CanUndo);
        });
    }

    [Theory]
    [InlineData(1440)]
    [InlineData(1000)]
    public void The_button_never_covers_the_text_under_the_caret(double width)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_behind);
            rig.Editor.Window.Width = Math.Max(width, rig.Editor.Window.MinWidth);
            await rig.Editor.SettleAsync();
            var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
            var lines = pane.Text.Split('\n');
            for (var line = 1; line <= lines.Length; line++)
            {
                if (lines[line - 1].Trim().Length == 0)
                {
                    continue;
                }

                await rig.ClickLineAsync(line);
                var button = Assert.Single(Buttons(rig.Code));
                var bounds = button.TransformToAncestor(area.TextView).TransformBounds(new Rect(button.RenderSize));
                var shown = rig.Code.ShownOf(line);
                foreach (var column in Enumerable.Range(1, area.Document.GetLineByNumber(shown).Length))
                {
                    area.Caret.Position = new ICSharpCode.AvalonEdit.TextViewPosition(shown, column);
                    var caret = area.Caret.CalculateCaretRectangle();
                    caret.Offset(-area.TextView.ScrollOffset.X, -area.TextView.ScrollOffset.Y);
                    var overlap = Rect.Intersect(bounds, new Rect(caret.X, caret.Y + 1, area.TextView.WideSpaceWidth, Math.Max(0, caret.Height - 2)));
                    Assert.True(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5, $"The button at {bounds} covers column {column} of line {line} at {caret}.");
                }
            }
        });
    }

    [Fact]
    public void An_IL_row_of_an_IL_hook_has_a_Replace_button_beside_the_pick_button()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var (_, pane) = await rig.OpenAsync(_patch);
            var row = EntryOf(pane, _health);
            await rig.ClickRowAsync(row);

            var replace = Assert.Single(Named(rig.View, _replace));
            var pick = Assert.Single(Buttons(rig.Listing));
            var item = await rig.RowAsync(row);
            Assert.Same(replace, Assert.Single(Named(item, _replace)));
            Assert.Equal((_replace, _replaceTip, _replaceTip), ((string)replace.Content, (string)replace.ToolTip, AutomationProperties.GetHelpText(replace)));
            Assert.True(replace.IsEnabled);
            Assert.True(replace.IsTabStop);

            // Side by side at the right of the row, the pick first.
            var picked = pick.TransformToAncestor(item).TransformBounds(new Rect(pick.RenderSize));
            var replaced = replace.TransformToAncestor(item).TransformBounds(new Rect(replace.RenderSize));
            Assert.Equal(picked.Top, replaced.Top, 0.5);
            Assert.InRange(replaced.Left - picked.Right, 0, 12);
            Assert.InRange(item.ActualWidth - replaced.Right, 0, 16);

            // The last instruction cannot be removed: the button says so.
            await rig.ClickRowAsync(pane.Il.Rows.Length - 1);
            replace = Assert.Single(Named(rig.Listing, _replace));
            Assert.False(replace.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(replace));
            const string reason = "The last instruction of a method cannot be removed.";
            Assert.Equal((reason, reason), ((string)replace.ToolTip, AutomationProperties.GetHelpText(replace)));
            Assert.Empty(listener.Errors);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Simple_hook_and_a_method_tab_have_no_Replace_button(bool ofMethod)
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var pane = ofMethod ? await rig.OpenMethodAsync() : (await rig.OpenAsync(_behind)).Pane;

            await rig.ClickRowAsync(EntryOf(pane, _armour));

            Assert.Single(Buttons(rig.Listing));
            Assert.Empty(Named(rig.View, _replace));
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void The_Replace_question_stands_in_the_Instructions_inserted_card_and_takes_the_focus()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var (editor, pane) = await rig.OpenAsync(_patch);
            var il = (ModifyHookEditorViewModel)editor;
            var row = EntryOf(pane, _health);
            var question = $"Replace the instruction in this hook with a copy of #{row}? The hook then removes that instruction and inserts the copy.";
            Assert.DoesNotContain(WindowHelpers.VisibleTexts(InsertedCard(rig)), static text => text.StartsWith("Replac", StringComparison.Ordinal));

            // A window low enough for the card to be out of sight.
            rig.Editor.Window.Height = rig.Editor.Window.MinHeight;
            await rig.Editor.SettleAsync();

            async Task AskAsync()
            {
                await rig.ClickRowAsync(row);
                WindowHelpers.Click(Assert.Single(Named(rig.Listing, _replace)));
                await rig.Editor.SettleAsync();
                await (il.ReplaceCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout);
                await rig.FinishAsync();
            }

            await AskAsync();
            Assert.Contains(question, WindowHelpers.VisibleTexts(InsertedCard(rig)));
            var keep = Assert.Single(Named(InsertedCard(rig), "Keep them"));
            var replace = Assert.Single(Named(InsertedCard(rig), "Replace"));
            Assert.Equal(("Keep them", "Replace"), ((string)keep.Content, (string)replace.Content));
            Assert.Same(keep, Keyboard.FocusedElement);
            var scroll = WindowHelpers.Descendants<ScrollViewer>(WindowHelpers.Descendants<ModifyHookEditorView>(rig.Editor.Window).Single()).First();
            var banner = Assert.Single(WindowHelpers.Descendants<Border>(InsertedCard(rig)), static each => AutomationProperties.GetName(each) == "Replace question");
            var shown = banner.TransformToAncestor(scroll).TransformBounds(new Rect(banner.RenderSize));
            Assert.True(shown.Top >= 0 && shown.Bottom <= scroll.ActualHeight, $"The question is at {shown} of {scroll.ActualHeight}.");

            WindowHelpers.Click(keep);
            await rig.FinishAsync();
            Assert.DoesNotContain(question, WindowHelpers.VisibleTexts(InsertedCard(rig)));
            Assert.False(rig.Editor.Session.CanUndo);

            await AskAsync();
            WindowHelpers.Click(Assert.Single(Named(InsertedCard(rig), "Replace")));
            await rig.Editor.SettleAsync();
            await (il.ConfirmReplaceCommand.ExecutionTask ?? Task.CompletedTask).WaitAsync(_timeout);
            await rig.FinishAsync();

            Assert.True(rig.Editor.Session.CanUndo);
            Assert.DoesNotContain(question, WindowHelpers.VisibleTexts(InsertedCard(rig)));
            var message = $"Replacing {il.Instructions.Single().OpCode}. Edit the copy under Instructions inserted.";
            Assert.Contains(message, WindowHelpers.VisibleTexts(InsertedCard(rig)));
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void A_typed_number_that_has_no_place_says_so_under_the_box()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(_patch);
            var box = rig.Editor.Find<TextBox>("Injection index");

            box.Text = "5000";
            await rig.Editor.SettleAsync();

            const string message = "The method has no instruction #5000.";
            Assert.Equal(message, AutomationProperties.GetHelpText(box));
            Assert.Contains(message, WindowHelpers.VisibleTexts(WindowHelpers.Descendants<WhereCardView>(rig.Editor.Window).Single()));
            Assert.False(KeyInput.Press(box, Key.Enter) && rig.Editor.Session.CanUndo);

            box.Text = "x";
            await rig.Editor.SettleAsync();
            Assert.Equal("Enter a whole number", AutomationProperties.GetHelpText(box));
        });
    }
}
