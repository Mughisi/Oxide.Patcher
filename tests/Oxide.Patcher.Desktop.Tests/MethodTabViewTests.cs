using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Shell;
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
/// The tab of a method: its code and IL, and the buttons that make and find hooks. Over a compiled method that is really decompiled.
/// </summary>
public class MethodTabViewTests
{
    private const string _type = "SampleGameCode.BasePlayer";

    private static MethodKey Hurt { get; } =
        new(EditorProjects.Main, _type, new MethodSignature(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]));

    private static MethodKey Die { get; } =
        new(EditorProjects.Main, _type, new MethodSignature(MethodExposure.Private, "System.Void", "Die", ["System.String"]));

    private static Project SwitchedOff(string gameFolder)
    {
        var project = SampleGame.Create(gameFolder);
        var manifest = project.Layers[0].Manifests[0];
        manifest = manifest with { Hooks = [.. manifest.Hooks.Select(static hook => hook with { Disabled = true })] };

        return project with { Layers = [project.Layers[0] with { Manifests = [manifest] }] };
    }

    private sealed class Rig : IDisposable
    {
        private readonly GameAssemblyService _assemblies = new();
        private readonly GameCodeService _code = new();

        public EditorRig Editor { get; private set; } = null!;

        /// <summary>
        /// With <paramref name="hooksOff"/> the hooks of the game are disabled, so that a new hook counts the game's own instructions.
        /// </summary>
        public static async Task<Rig> CreateAsync(bool hooksOff = false)
        {
            var rig = new Rig();
            rig.Editor = await EditorRig.ShowAsync(hooksOff ? SwitchedOff : SampleGame.Create, assemblies: rig._assemblies, code: rig._code);
            rig.Editor.Window.Width = 1280;
            rig.Editor.Window.Height = 800;
            await rig.Editor.SettleAsync();

            return rig;
        }

        public async Task<MethodCodeViewModel> OpenAsync(MethodKey key)
        {
            Editor.ViewModel.OpenMethodCommand.Execute(key);
            var pane = (MethodCodeViewModel)Editor.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            await Editor.SettleAsync();

            return pane;
        }

        public async Task<(HookEditorViewModel Editor, MethodCodeViewModel Pane)> OpenHookAsync(string name)
        {
            Editor.ViewModel.OpenHookCommand.Execute(Editor.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
            var editor = (HookEditorViewModel)Editor.ViewModel.SelectedTab!.Content!;
            var pane = editor.OriginalCode!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            await Editor.SettleAsync();

            return (editor, pane);
        }

        public MethodTabView View => WindowHelpers.Descendants<MethodTabView>(Editor.Window).Single();

        public CodeView Code => WindowHelpers.Descendants<CodeView>(View).Single();

        public IReadOnlyList<HookDefinition> Hooks() =>
            [.. Editor.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

        /// <summary>
        /// Waits for the hook a request made and returns it.
        /// </summary>
        public async Task<SimpleHook> NewHookAsync(IReadOnlyList<HookDefinition> before)
        {
            // A button runs its command after the click.
            await Editor.SettleAsync();
            await Editor.ViewModel.HookThisMethodCommand.ExecutionTask!;
            await Editor.SettleAsync();

            return Assert.IsType<SimpleHook>(Assert.Single(Hooks(), hook => before.All(old => old.Id != hook.Id)));
        }

        public void Dispose()
        {
            Editor.Dispose();
            _code.Dispose();
            _assemblies.Dispose();
        }
    }

    private static int LineOf(MethodCodeViewModel pane, string text) =>
        Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

    [Fact]
    public void Opening_a_method_adds_a_tab_with_the_code_pane_and_the_button_adds_a_hook_and_switches_to_its_tab()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(Hurt);

            var codePane = Assert.Single(WindowHelpers.Descendants<MethodCodePaneView>(rig.View));
            Assert.Same(pane, codePane.DataContext);
            Assert.Equal(pane.Text, rig.Code.Text);
            Assert.Contains("BasePlayer.Hurt", WindowHelpers.VisibleTexts(rig.Editor.Window));

            // The pane fills the tab.
            Assert.InRange(codePane.ActualWidth, rig.View.ActualWidth - 1, rig.View.ActualWidth);

            var before = rig.Hooks();
            WindowHelpers.Click(rig.Editor.Find<Button>("Add hook at the start"));
            var hook = await rig.NewHookAsync(before);
            Assert.Equal(0, hook.InjectionIndex);
            Assert.Equal(hook.Id, rig.Editor.ViewModel.SelectedTab!.HookId);
            Assert.Single(WindowHelpers.Descendants<SimpleHookEditorView>(rig.Editor.Window));
            Assert.Empty(WindowHelpers.Descendants<MethodTabView>(rig.Editor.Window));
        });
    }

    [Fact]
    public void The_selected_line_of_a_method_has_a_Hook_here_button_and_a_click_on_the_line_only_selects_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(hooksOff: true);
            var pane = await rig.OpenAsync(Hurt);
            var line = LineOf(pane, "_health -= ");
            rig.Code.ScrollToLine(line);
            await rig.Editor.SettleAsync();
            var before = rig.Hooks();

            CodeViewMouse.Click(rig.Code, line);
            await rig.Editor.SettleAsync();
            Assert.Equal(before.Count, rig.Hooks().Count);
            var button = WindowHelpers.Descendants<Button>(rig.Code).Single(static button => AutomationProperties.GetName(button) == "Hook here" && button.IsVisible);
            Assert.Equal("Hook here", button.Content);
            Assert.True(button.IsEnabled);
            var expected = pane.HighlightedIlIndexes!.Value.From;

            WindowHelpers.Click(button);

            var hook = await rig.NewHookAsync(before);
            Assert.Equal(expected, hook.InjectionIndex);
        });
    }

    [Fact]
    public void Double_clicking_a_code_line_asks_to_hook_here_with_that_statement()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(hooksOff: true);
            var pane = await rig.OpenAsync(Hurt);
            var line = LineOf(pane, "_health -= ");
            pane.SelectLineCommand.Execute(line);
            var expected = pane.HighlightedIlIndexes!.Value.From;
            Assert.NotEqual(0, expected);
            pane.SelectLineCommand.Execute(0);
            rig.Code.ScrollToLine(line);
            await rig.Editor.SettleAsync();
            var before = rig.Hooks();

            CodeViewMouse.Click(rig.Code, line);
            CodeViewMouse.Click(rig.Code, line, clicks: 2);

            var hook = await rig.NewHookAsync(before);
            Assert.Equal(expected, hook.InjectionIndex);
            Assert.Equal(IndexBase.Original, hook.IndexBase);
        });
    }

    [Fact]
    public void Ctrl_Enter_after_picking_an_instruction_hooks_at_that_instructions_statement()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(hooksOff: true);
            var pane = await rig.OpenAsync(Hurt);

            // The header of the loop has several statements on one line: the condition is not the first of them.
            var line = LineOf(pane, "for (");
            pane.SelectLineCommand.Execute(line);
            var first = pane.HighlightedIlIndexes!.Value.From;
            var row = pane.Il.Rows.Last(candidate =>
            {
                pane.SelectIlRowCommand.Execute(candidate);

                return pane.SelectedLine == line && pane.HookHereNote is null && pane.HighlightedIlIndexes!.Value.From != first;
            });
            var list = WindowHelpers.Descendants<ListBox>(rig.View).Single(static box => AutomationProperties.GetName(box) == "Original IL instructions");
            pane.SelectLineCommand.Execute(0);
            list.SelectedItem = row;
            await rig.Editor.SettleAsync();
            var expected = pane.HighlightedIlIndexes!.Value.From;
            Assert.NotEqual(first, expected);
            var before = rig.Hooks();

            var area = WindowHelpers.Descendants<TextArea>(rig.Code).Single();
            Assert.True(area.Focus());
            Assert.True(KeyInput.Press(area, Key.Enter, control: true));

            var hook = await rig.NewHookAsync(before);
            Assert.Equal(expected, hook.InjectionIndex);
        });
    }

    [Fact]
    public void Ctrl_Enter_on_the_IL_list_of_a_method_hooks_at_the_picked_instruction()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(hooksOff: true);
            var pane = await rig.OpenAsync(Hurt);
            pane.SelectLineCommand.Execute(LineOf(pane, "_health -= "));
            var expected = pane.HighlightedIlIndexes!.Value.From;
            Assert.NotEqual(0, expected);
            var list = WindowHelpers.Descendants<ListBox>(rig.View).Single(static box => AutomationProperties.GetName(box) == "Original IL instructions");
            var row = pane.Il.Rows[expected];
            pane.SelectLineCommand.Execute(0);
            list.SelectedItem = row;
            list.ScrollIntoView(row);
            await rig.Editor.SettleAsync();
            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(row);
            Assert.True(container.Focus());
            Assert.Equal(expected, pane.HighlightedIlIndexes!.Value.From);
            var before = rig.Hooks();

            Assert.True(KeyInput.Press(container, Key.Enter, control: true));

            var hook = await rig.NewHookAsync(before);
            Assert.Equal(expected, hook.InjectionIndex);
        });
    }

    [Fact]
    public void The_method_header_shows_the_path_the_signature_and_one_primary_button()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(Hurt);

            var texts = WindowHelpers.VisibleTexts(rig.View).ToList();
            Assert.Contains($"{EditorProjects.Main} \u203a {_type}", texts);
            Assert.Contains("Hurt(Single, String)", texts);
            Assert.Contains("public void", texts);

            var accent = rig.Editor.Window.FindResource("Style.Button.Accent");
            var primary = Assert.Single(WindowHelpers.Descendants<Button>(rig.View), button => button.Style == accent);
            Assert.Equal("Add hook at the start", primary.Content);
            Assert.Equal("Add hook at the start", AutomationProperties.GetName(primary));
            Assert.True(primary.IsEnabled);

            // It is the one button that makes a hook.
            var names = WindowHelpers.Descendants<Button>(rig.View).Select(static button => AutomationProperties.GetName(button)).ToList();
            Assert.DoesNotContain("Hook this method", names);
            Assert.DoesNotContain("Hook at the selected line", names);
        });
    }

    [Fact]
    public void The_button_names_the_selected_line_and_hooks_there()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync(hooksOff: true);
            var pane = await rig.OpenAsync(Hurt);
            var button = rig.Editor.Find<Button>("Add hook at the start");
            var line = LineOf(pane, "_health -= ");

            pane.SelectLineCommand.Execute(line);
            await rig.Editor.SettleAsync();

            Assert.Equal($"Add hook before line {line}", button.Content);
            Assert.Equal($"Add hook before line {line}", AutomationProperties.GetName(button));
            Assert.True(button.IsEnabled);
            var expected = pane.HighlightedIlIndexes!.Value.From;
            Assert.NotEqual(0, expected);
            var before = rig.Hooks();
            WindowHelpers.Click(button);
            var hook = await rig.NewHookAsync(before);
            Assert.Equal(expected, hook.InjectionIndex);
        });
    }

    [Fact]
    public void A_line_that_takes_no_hook_disables_the_button_and_says_why()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(Hurt);
            var button = rig.Editor.Find<Button>("Add hook at the start");

            // The first line is the declaration: no statement starts there.
            pane.SelectLineCommand.Execute(1);
            await rig.Editor.SettleAsync();

            Assert.False(button.IsEnabled);
            Assert.Equal("Add hook at the start", button.Content);
            Assert.NotNull(pane.HookHereNote);
            Assert.Single(WindowHelpers.VisibleTexts(rig.View), text => text == pane.HookHereNote);
            Assert.Equal(pane.HookHereNote, AutomationProperties.GetHelpText(button));
            Assert.Equal(pane.HookHereNote, button.ToolTip);
            Assert.True(ToolTipService.GetShowOnDisabled(button));

            var before = rig.Hooks();
            CodeViewMouse.Click(rig.Code, 1);
            CodeViewMouse.Click(rig.Code, 1, clicks: 2);
            Assert.Null(rig.Editor.ViewModel.HookThisMethodCommand.ExecutionTask);
            Assert.Equal(before.Count, rig.Hooks().Count);
        });
    }

    [Fact]
    public void A_double_click_on_a_hook_dot_or_a_line_number_makes_no_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = await rig.OpenAsync(Hurt);
            var line = Assert.Single(pane.Markers.Select(static marker => marker.Line).Distinct());
            var dot = WindowHelpers.Descendants<Border>(WindowHelpers.Descendants<HookGutterMargin>(rig.Code).Single()).Single();
            var numbers = WindowHelpers.Descendants<LineNumberMargin>(rig.Code).Single();
            var before = rig.Hooks().Count;

            foreach (var target in new FrameworkElement[] { dot, numbers })
            {
                CodeViewMouse.ClickMargin(rig.Code, target, line);
                CodeViewMouse.ClickMargin(rig.Code, target, line, clicks: 2);
                await rig.Editor.SettleAsync();

                Assert.Null(rig.Editor.ViewModel.HookThisMethodCommand.ExecutionTask);
                Assert.Equal(before, rig.Hooks().Count);
                Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            }
        });
    }

    [Fact]
    public void In_a_hook_tab_a_click_only_selects_a_double_click_or_Ctrl_Enter_moves_the_hook_and_Ctrl_Z_takes_it_back()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var hookTab = await rig.OpenHookAsync("OnPlayerHurt");
            var pane = hookTab.Pane;
            var view = WindowHelpers.Descendants<CodeView>(rig.Editor.Window).Single();
            var line = LineOf(pane, "_health -= ");
            view.ScrollToLine(line);
            await rig.Editor.SettleAsync();
            var area = WindowHelpers.Descendants<TextArea>(view).Single();
            Assert.True(area.Focus());
            var before = rig.Hooks();
            var where = hookTab.Editor.Where;
            var start = where.PositionText;

            CodeViewMouse.Click(view, line);
            await rig.Editor.SettleAsync();
            Assert.Equal(before.Count, rig.Hooks().Count);
            Assert.Equal(start, where.PositionText);
            Assert.False(rig.Editor.Session.CanUndo);

            CodeViewMouse.Click(view, line, clicks: 2);
            await rig.Editor.SettleAsync();
            Assert.Equal($"line {line}", where.PositionText);
            Assert.Equal(before.Count, rig.Hooks().Count);
            Assert.True(rig.Editor.Session.Undo());
            await rig.Editor.SettleAsync();
            pane.SelectLineCommand.Execute(line);

            Assert.True(KeyInput.Press(area, Key.Enter, control: true));
            await rig.Editor.SettleAsync();
            Assert.Equal($"line {line}", where.PositionText);
            Assert.Equal(before.Count, rig.Hooks().Count);

            var focused = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
            Assert.True(KeyInput.Press(focused, Key.Z, control: true));
            await rig.Editor.SettleAsync();
            Assert.Equal(start, where.PositionText);
        });
    }

    [Fact]
    public void A_hook_tab_says_why_no_hook_can_be_made_at_a_line_and_the_code_does_not_move()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            var pane = (await rig.OpenHookAsync("OnPlayerHurt")).Pane;
            var view = WindowHelpers.Descendants<CodeView>(rig.Editor.Window).Single();
            double Top() => view.TransformToAncestor(rig.Editor.Window).Transform(default).Y;
            var top = Top();

            pane.SelectLineCommand.Execute(1);
            await rig.Editor.SettleAsync();
            Assert.NotNull(pane.HookHereNote);
            Assert.Contains(pane.HookHereNote, WindowHelpers.VisibleTexts(rig.Editor.Window));
            Assert.Equal(top, Top());

            // A method tab says it in its pane, once.
            var method = await rig.OpenAsync(Hurt);
            method.SelectLineCommand.Execute(1);
            await rig.Editor.SettleAsync();
            Assert.Single(WindowHelpers.VisibleTexts(rig.Editor.Window), text => text == method.HookHereNote);
        });
    }

    [Fact]
    public void The_header_keeps_its_buttons_in_a_narrow_window()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(Hurt);
            rig.Editor.Find<RadioButton>("Code").IsChecked = true;
            rig.Editor.Window.Width = 700;
            await rig.Editor.SettleAsync();

            foreach (var name in new[] { "Add hook at the start", "Add hook to this method" })
            {
                var button = rig.Editor.Find<Button>(name);
                var right = button.TransformToAncestor(rig.View).Transform(new Point(button.ActualWidth, 0)).X;
                Assert.True(right <= rig.View.ActualWidth + 0.5, $"{name} ends at {right} of {rig.View.ActualWidth}.");
            }
        });
    }

    [Fact]
    public void The_hooks_on_the_method_are_listed_and_a_pill_opens_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(Die);
            Assert.Contains("None yet", WindowHelpers.VisibleTexts(rig.View));

            var pane = await rig.OpenAsync(Hurt);
            Assert.Equal(3, pane.HookCount);
            var pills = WindowHelpers.Descendants<Button>(rig.View).Where(static button => button.IsVisible && button.DataContext is ChainPill).ToList();
            Assert.Equal(3, pills.Count);
            WindowHelpers.Click(pills[0]);
            await rig.Editor.SettleAsync();
            Assert.Equal(TabKind.Hook, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
        });
    }

    [Fact]
    public void The_header_button_does_not_say_which_kind_of_hook_it_makes()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(Hurt);

            Assert.Equal(
                "Adds a hook in front of the selected line, or at the start of the method while no line is selected (double click a line, or Ctrl+Enter)",
                rig.Editor.Find<Button>("Add hook at the start").ToolTip);
        });
    }

    [Fact]
    public void The_header_buttons_are_themed_not_Aero2()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await Rig.CreateAsync();
            _ = await rig.OpenAsync(Hurt);

            Assert.Same(rig.Editor.Window.FindResource("Style.Button.Accent"), rig.Editor.Find<Button>("Add hook at the start").Style);
            var add = rig.Editor.Find<Button>("Add hook to this method");
            Assert.Equal(DependencyProperty.UnsetValue, add.ReadLocalValue(FrameworkElement.StyleProperty));
            Assert.Same(rig.Editor.Window.FindResource(typeof(Button)), add.Style);
        });
    }
}
