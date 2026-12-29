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
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// "Before | After | Combined" in the code pane of a hook tab.
/// </summary>
public sealed class CodeStageViewTests
{
    private const string _first = "OnPlayerHurt";
    private const string _behind = "OnPlayerHurtStart";
    private const string _armour = "_armour = ";
    private const string _before = "Show before this hook";
    private const string _after = "Show after this hook";
    private const string _combined = "Show before and after combined";
    private const string _why = "Why this view is not shown";

    // The instruction of the original method where "_log.Add(reason)" starts.
    private const int _lateIndex = 51;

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

        /// <summary>
        /// With <paramref name="late"/> the second hook runs far down in the method, out of sight of where the first one runs.
        /// </summary>
        public static async Task<Rig> CreateAsync(bool late = false, bool atTheEnd = false)
        {
            var rig = new Rig();
            rig.Editor = await EditorRig.ShowAsync(folder => Build(folder, atTheEnd ? ClosingReturn() : late ? _lateIndex : null), withOxideCore: false, assemblies: rig._assemblies, code: rig._code, previews: rig._previews);
            rig.Editor.Window.Width = 1440;
            rig.Editor.Window.Height = 960;

            return rig;
        }

        // The second hook only calls: a test that returns would be folded into the game's "if", and no line of the C# would be certainly its own.
        private static Project Build(string gameFolder, int? index)
        {
            var project = StandInOxideCore.CreateGame(gameFolder);
            var layer = project.Layers[0];
            var manifest = layer.Manifests[0];
            var hooks = manifest.Hooks.Select(hook => hook is SimpleHook { Name: _behind } own
                ? own with { Order = 1, ReturnBehavior = ReturnBehavior.Continue, InjectionIndex = index ?? own.InjectionIndex }
                : hook with { Order = hook.Name == _first ? 0 : 2 });

            return project with { Layers = [layer with { Manifests = [manifest with { Hooks = [.. hooks] }] }] };
        }

        // The "ret" the sample method ends with, which its early "return" jumps to: no statement of the code has it.
        private static int ClosingReturn()
        {
            using var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(typeof(SampleGame).Assembly.Location);

            return assembly.MainModule.GetType("SampleGameCode.BasePlayer").Methods.Single(static method => method.Name == "Hurt").Body.Instructions.Count - 1;
        }

        public async Task<MethodCodeViewModel> OpenAsync(string name)
        {
            Editor.ViewModel.OpenHookCommand.Execute(Editor.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
            var pane = ((HookEditorViewModel)Editor.ViewModel.SelectedTab!.Content!).OriginalCode!;
            await ReadyAsync(pane);

            return pane;
        }

        public async Task<MethodCodeViewModel> OpenMethodAsync()
        {
            Editor.ViewModel.OpenMethodCommand.Execute(MethodKey.Of(Hooks().Single(static hook => hook.Name == _first)));
            var pane = (MethodCodeViewModel)Editor.ViewModel.SelectedTab!.Content!;
            await ReadyAsync(pane);

            return pane;
        }

        public async Task ReadyAsync(MethodCodeViewModel pane)
        {
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, _timeout);
            await pane.PreviewWork.WaitAsync(_timeout);
            await pane.WeaveWork.WaitAsync(_timeout);
            await pane.ChangeWork.WaitAsync(_timeout);
            await Editor.SettleAsync();
        }

        public IReadOnlyList<HookDefinition> Hooks() => [.. Editor.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

        public MethodCodePaneView View => WindowHelpers.Descendants<MethodCodePaneView>(Editor.Window).Single();

        // The one of those there that is on the screen.
        public CodeView Code => WindowHelpers.Descendants<CodeView>(View).Single(static view => view.IsVisible);

        public MethodListingView Listing => WindowHelpers.Descendants<MethodListingView>(View).Single(static view => view.IsVisible);

        public async Task ChooseAsync(MethodCodeViewModel pane, string name)
        {
            var choice = Editor.Find<RadioButton>(name);
            choice.IsChecked = true;
            await ReadyAsync(pane);
        }

        public async Task ClickLineAsync(int line, int clicks = 1)
        {
            Code.ScrollToLine(line);
            await Editor.SettleAsync();
            CodeViewMouse.Click(Code, line, clicks);
            await Editor.SettleAsync();
        }

        /// <summary>
        /// Whether the whole row of an instruction is on the screen.
        /// </summary>
        public bool IsRowShown(int index)
        {
            var list = WindowHelpers.Descendants<ListBox>(Listing).Single(static box => AutomationProperties.GetName(box) == "Original IL instructions");
            var item = list.Items.OfType<ListedInstructionRow>().Single(row => row.Index == index);
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not ListBoxItem { IsVisible: true } row)
            {
                return false;
            }

            var top = row.TranslatePoint(default, list).Y;

            return top >= 0 && top + row.ActualHeight <= list.ActualHeight;
        }

        public async Task<ListBoxItem> ClickRowAsync(int index, int clicks = 1)
        {
            var listing = Listing;
            var list = WindowHelpers.Descendants<ListBox>(listing).Single(static box => AutomationProperties.GetName(box) == "Original IL instructions");
            var item = list.Items.OfType<ListedInstructionRow>().Single(row => row.Index == index);
            list.ScrollIntoView(item);
            await Editor.SettleAsync();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
            listing.PointerModifiers = static () => ModifierKeys.None;
            foreach (var click in Enumerable.Range(1, clicks))
            {
                Raise(row, Mouse.PreviewMouseDownEvent, click);
                if (!row.IsSelected)
                {
                    list.SelectedItem = item;
                }

                Raise(row, Mouse.MouseUpEvent, click);
            }

            await Editor.SettleAsync();

            return row;

            static void Raise(UIElement row, RoutedEvent what, int clicks)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = what };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
                row.RaiseEvent(args);
            }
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
        [.. WindowHelpers.Descendants<Button>(root).Where(static button => AutomationProperties.GetName(button) is "Move hook here" or "Hook here" or "Replace this instruction" && button.IsVisible)];

    private static int LineOf(string code, string text) => Array.FindIndex(code.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

    [Fact]
    public void The_tab_of_a_hook_has_the_choice_and_the_tab_of_a_method_has_none()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(_behind);

            var choices = new[] { _before, _after, _combined }.Select(name => rig.Editor.Find<RadioButton>(name)).ToArray();
            Assert.Equal(["Before", "After", "Combined"], choices.Select(static choice => (string)choice.Content));
            Assert.All(choices, static choice => Assert.True(choice.IsVisible));
            Assert.Equal([false, false, true], choices.Select(static choice => choice.IsChecked == true));

            await rig.ChooseAsync(pane, _before);
            Assert.Equal(CodeStage.Before, pane.Stage);
            Assert.Equal("Before this hook: 1 earlier hook applied", rig.Editor.Find<TextBlock>("State of the code shown").Text);

            _ = await rig.OpenMethodAsync();
            Assert.DoesNotContain(WindowHelpers.Descendants<RadioButton>(rig.View), static choice => choice.IsVisible && (string)choice.Content is "Before" or "After" or "Combined");

            // Back in the tab of the hook, the choice is what it was.
            Assert.Same(pane, await rig.OpenAsync(_behind));
            Assert.Equal(CodeStage.Before, pane.Stage);
            Assert.True(rig.Editor.Find<RadioButton>(_before).IsChecked);
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void The_lines_of_a_hook_that_has_no_line_of_its_own_are_drawn_and_brought_into_view()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(atTheEnd: true);

            // Too low for the whole method: its end is not on the screen by itself.
            rig.Editor.Window.Height = 480;
            var pane = await rig.OpenAsync(_behind);
            await rig.Editor.SettleAsync();

            Assert.Null(pane.InjectionLine);
            Assert.NotNull(pane.DrawnLine);
            Assert.Null(pane.InjectionNote);
            var shown = pane.CodeLines.ToList().FindIndex(static line => line is { Kind: CodeLineKind.OwnHook }) + 1;
            Assert.True(shown > 0, "Nothing is drawn.");
            Assert.True(CodeViewMouse.TextViewOf(rig.Code).VerticalOffset > 0, "The method fits the window, so this tells nothing.");
            AssertDrawnLinesShown(rig, pane);
        });
    }

    [Fact]
    public void The_view_follows_the_drawn_lines_again_after_the_hook_was_elsewhere()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(atTheEnd: true);
            rig.Editor.Window.Height = 480;
            var pane = await rig.OpenAsync(_behind);
            await rig.Editor.SettleAsync();

            // To a statement higher up, picked there, and back: the drawn lines are where they were.
            var drawn = pane.DrawnLine;
            var line = LineOf(pane.Text, _armour);
            pane.SelectLineCommand.Execute(line);
            await rig.Editor.SettleAsync();
            await pane.PickCommand.ExecuteAsync(pane.LineOffer);
            await rig.ReadyAsync(pane);
            Assert.Equal(line, pane.InjectionLine);
            rig.Code.ScrollToLine(1);
            await rig.Editor.SettleAsync();
            Assert.Equal(0, CodeViewMouse.TextViewOf(rig.Code).VerticalOffset);
            var session = rig.Editor.Session;

            Assert.True(session.Undo());
            await rig.ReadyAsync(pane);
            Assert.Null(pane.InjectionLine);
            Assert.Equal(drawn, pane.DrawnLine);
            AssertDrawnLinesShown(rig, pane);
        });
    }

    [Fact]
    public void The_view_stays_where_it_is_when_the_drawn_lines_come_again_to_the_same_place()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(atTheEnd: true);
            rig.Editor.Window.Height = 480;
            var pane = await rig.OpenAsync(_behind);

            // With a line selected, another tab and back; then the top of the method is looked at.
            pane.SelectLineCommand.Execute(1);
            await rig.Editor.SettleAsync();
            _ = await rig.OpenAsync(_first);
            Assert.Same(pane, await rig.OpenAsync(_behind));
            var text = CodeViewMouse.TextViewOf(rig.Code);
            rig.Code.ScrollToLine(1);
            await rig.Editor.SettleAsync();
            Assert.Equal(0, text.VerticalOffset);

            await rig.ChooseAsync(pane, _before);
            await rig.ChooseAsync(pane, _combined);
            await rig.Editor.SettleAsync();

            Assert.NotNull(pane.DrawnLine);
            Assert.Equal(0, CodeViewMouse.TextViewOf(rig.Code).VerticalOffset);
        });
    }

    private static void AssertDrawnLinesShown(Rig rig, MethodCodeViewModel pane)
    {
        var shown = pane.CodeLines.ToList().FindIndex(static line => line is { Kind: CodeLineKind.OwnHook }) + 1;
        var text = CodeViewMouse.TextViewOf(rig.Code);
        Assert.InRange(text.GetVisualTopByDocumentLine(shown) - text.VerticalOffset, 0, text.ActualHeight - text.DefaultLineHeight);
    }

    [Fact]
    public void In_Before_the_button_the_double_click_and_Ctrl_Enter_pick_a_place()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(_behind);
            await rig.ChooseAsync(pane, _before);
            var line = LineOf(pane.Text, _armour);

            async Task MovesAsync(Func<Task> act)
            {
                await act();
                await rig.ReadyAsync(pane);
                Assert.Equal(line, pane.InjectionLine);
                Assert.Equal(CodeStage.Before, pane.Stage);
                Assert.True(rig.Editor.Session.Undo());
                Assert.False(rig.Editor.Session.CanUndo);
                await rig.ReadyAsync(pane);
            }

            await MovesAsync(async () =>
            {
                await rig.ClickLineAsync(line);
                var button = Assert.Single(Buttons(rig.Code));
                Assert.Equal(("Move hook here", true), ((string)button.Content, button.IsEnabled));
                WindowHelpers.Click(button);
            });
            await MovesAsync(() => rig.ClickLineAsync(line, clicks: 2));
            await MovesAsync(async () => _ = await rig.ClickRowAsync(pane.Decompiled!.StatementAtLine(line)!.EntryInstruction!.Value, clicks: 2));
            await MovesAsync(async () =>
            {
                await rig.ClickLineAsync(line);
                var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
                Assert.True(area.Focus());
                Assert.True(KeyInput.Press(area, Key.Enter, control: true));
                await rig.Editor.SettleAsync();
            });
        });
    }

    [Fact]
    public void After_shows_the_result_and_picks_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(_behind);
            await rig.ClickLineAsync(LineOf(pane.Text, _armour));
            Assert.Single(Buttons(rig.Code));

            await rig.ChooseAsync(pane, _after);
            var after = pane.After!;
            Assert.Equal("Code after this hook", AutomationProperties.GetName(rig.Code));
            Assert.Same(after.Il, rig.Listing.DataContext);
            var marked = after.FirstAddedLine!.Value;
            Assert.Contains("CallHook(\"" + _behind, after.Text.Split('\n')[marked - 1], StringComparison.Ordinal);
            Assert.Empty(Buttons(rig.View));

            var line = LineOf(after.Text, _armour);
            await rig.ClickLineAsync(line, clicks: 2);
            Assert.Equal(line, after.SelectedLine);
            var row = await rig.ClickRowAsync(after.HighlightedIlIndexes!.Value.From, clicks: 2);
            var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
            Assert.True(area.Focus());
            _ = KeyInput.Press(area, Key.Enter, control: true);
            Assert.True(row.Focus());
            _ = KeyInput.Press(row, Key.Enter, control: true);
            await rig.Editor.SettleAsync();
            Assert.Empty(Buttons(rig.View));
            Assert.False(rig.Editor.Session.CanUndo);

            await rig.ChooseAsync(pane, _combined);
            Assert.Null(pane.After);
            Assert.NotEqual("Code after this hook", AutomationProperties.GetName(rig.Code));
            Assert.Same(pane.Il, rig.Listing.DataContext);
            Assert.Single(Buttons(rig.Code));
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void After_is_brought_to_what_its_hook_added_also_when_one_tab_in_After_gives_way_to_another()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(late: true);
            rig.Editor.Window.Height = 700;

            void AssertShown(MethodCodeViewModel pane)
            {
                Assert.True(CodeViewMouse.IsOnScreen(rig.Code, pane.After!.FirstAddedLine!.Value), "The added line is not on the screen.");
                Assert.True(rig.IsRowShown(pane.After.FirstAddedRow!.Value), "The added row is not on the screen.");
            }

            var first = await rig.OpenAsync(_first);
            await rig.ChooseAsync(first, _after);
            AssertShown(first);
            var behind = await rig.OpenAsync(_behind);
            await rig.ChooseAsync(behind, _after);
            Assert.True(behind.After!.FirstAddedRow > 30, "The second hook does not run far down.");
            AssertShown(behind);

            // Both are in After now: the views stay, and get the other method's After.
            _ = await rig.OpenAsync(_first);
            AssertShown(first);
            _ = await rig.OpenAsync(_behind);
            AssertShown(behind);
        });
    }

    [Fact]
    public void A_view_that_cannot_be_shown_says_why_in_place_of_the_code_and_the_IL()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(_behind);

            // Without the stand-in Oxide.Core the hooks cannot be applied.
            File.Delete(Path.Combine(rig.Editor.GameFolder, "Oxide.Core.dll"));
            rig.Editor.Find<Button>("Reload original code").Command.Execute(null);
            await rig.ReadyAsync(pane);
            await rig.ChooseAsync(pane, _before);

            var why = rig.Editor.Find<TextBlock>(_why);
            Assert.True(why.IsVisible);
            Assert.StartsWith("Before is not shown: the earlier hook " + _first, why.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(WindowHelpers.Descendants<CodeView>(rig.View), static view => view.IsVisible);
            Assert.DoesNotContain(WindowHelpers.Descendants<MethodListingView>(rig.View), static view => view.IsVisible);

            await rig.ChooseAsync(pane, _combined);
            Assert.False(why.IsVisible);
            Assert.True(rig.Code.IsVisible);
        });
    }
}
