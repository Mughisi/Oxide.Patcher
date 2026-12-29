using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The cards of the hook editors. Simple: "Where", "In scope here", "Call", "Deprecation" and "Hook". IL (Modify): "Where", "In scope here", "Instructions inserted" and "Hook".
/// </summary>
public class HookCardsTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _patch = "OnPlayerHurt [patch]";

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static SimpleHook HookOf(EditorRig rig, string name) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == name);

    private static async Task<SimpleHookEditorViewModel> OpenAsync(EditorRig rig, string name)
    {
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
        await rig.SettleAsync();

        return (SimpleHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
    }

    private static Task<SimpleHookEditorViewModel> OpenWithCodeAsync(EditorRig rig) => OpenWithCodeAsync<SimpleHookEditorViewModel>(rig, _hurt);

    private static Task<HookEditorViewModel> OpenWithCodeAsync(EditorRig rig, string hook) => OpenWithCodeAsync<HookEditorViewModel>(rig, hook);

    // The part of the code pane that shows the C#.
    private static CodeView CodeOf(EditorRig rig) => One<CodeView>(One<MethodCodePaneView>(rig.Window));

    private static ListBox IlRowsOf(EditorRig rig) => rig.Find<ListBox>("Original IL instructions");

    // The button on the selected line of the code, and the one on the selected row of the IL.
    private static Button LineButton(DependencyObject part, string name) =>
        WindowHelpers.Descendants<Button>(part).Single(button => AutomationProperties.GetName(button) == name && button.IsVisible);

    private static List<Button> LineButtons(DependencyObject root) =>
        [.. WindowHelpers.Descendants<Button>(root).Where(static button => AutomationProperties.GetName(button) is "Move hook here" or "Hook here" or "Add hook here" && button.IsVisible)];

    private static async Task PressLineAsync(EditorRig rig, DependencyObject part, string name)
    {
        WindowHelpers.Click(LineButton(part, name));
        await rig.SettleAsync();
    }

    // The sample game with an "Initialize Oxide" hook on the same method, at its start.
    private static Project LineHooks(string gameFolder)
    {
        var project = SampleGame.Create(gameFolder);
        var layer = project.Layers[0];
        var manifest = layer.Manifests[0];
        var init = EditorProjects.InitOxide("InitOxide", EditorProjects.Main, "SampleGameCode.BasePlayer") with
        {
            Signature = manifest.Hooks[0].Signature,
            InjectionIndex = 0,
            IndexBase = IndexBase.Original,
        };

        return project with { Layers = [layer with { Manifests = [manifest with { Hooks = [.. manifest.Hooks, init] }] }] };
    }

    private static async Task<ListBoxItem> IlRowAsync(EditorRig rig, int index)
    {
        var rows = IlRowsOf(rig);
        rows.ScrollIntoView(rows.Items[index]);
        await rig.SettleAsync();

        return (ListBoxItem)rows.ItemContainerGenerator.ContainerFromIndex(index);
    }

    // A click on a row of the IL: what the list itself does on the press (selecting the row), and the two events the view listens to.
    private static async Task ClickRowAsync(EditorRig rig, int index, int clicks = 1, ModifierKeys modifiers = ModifierKeys.None)
    {
        var item = await IlRowAsync(rig, index);
        One<MethodListingView>(rig.Window).PointerModifiers = () => modifiers;
        // Without a modifier key the list selects that row alone; with one it adds to what is selected.
        if (modifiers == ModifierKeys.None && !(IlRowsOf(rig).SelectedItems.Count == 1 && item.IsSelected))
        {
            IlRowsOf(rig).UnselectAll();
        }

        item.IsSelected = true;
        foreach (var routed in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseUpEvent })
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = routed };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
            item.RaiseEvent(args);
        }

        await rig.SettleAsync();
    }

    private static async Task PressAsync(EditorRig rig, string button)
    {
        WindowHelpers.Click(rig.Find<Button>(button));
        await rig.SettleAsync();
    }

    private static int LineOf(MethodCodeViewModel pane, string part) => Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(part, StringComparison.Ordinal)) + 1;

    // A click on a line of the code, scrolled to it first.
    private static async Task ClickLineAsync(EditorRig rig, int line, int clicks = 1)
    {
        var view = CodeOf(rig);
        view.ScrollToLine(line);
        await rig.SettleAsync();
        CodeViewMouse.Click(view, line, clicks);
        await rig.SettleAsync();
    }

    private static bool HasNoSwitch(EditorRig rig) =>
        !WindowHelpers.Descendants<FrameworkElement>(rig.Window).Any(static element => AutomationProperties.GetName(element) is "C# line" or "IL instruction" or "Choose the position by" or "Index base");

    // The editor over the method of the sample game, really decompiled, once the code, the IL and what is in scope are there.
    private static async Task<T> OpenWithCodeAsync<T>(EditorRig rig, string hook)
        where T : HookEditorViewModel
    {
        rig.Window.Width = 1440;
        rig.Window.Height = 960;
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, hook));
        await rig.SettleAsync();
        var editor = (T)rig.ViewModel.SelectedTab!.Content!;
        var pane = editor.OriginalCode!;
        await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready } && !pane.Scope.Rows.IsEmpty, TimeSpan.FromSeconds(30));
        await rig.SettleAsync();

        return editor;
    }

    private static ModifyHook ModifyOf(EditorRig rig) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<ModifyHook>().Single(hook => hook.Name == _patch);

    // The IL editor over the method of the sample game, once the code and the IL are there.
    private static async Task<ModifyHookEditorViewModel> OpenIlWithCodeAsync(EditorRig rig)
    {
        rig.Window.Width = 1440;
        rig.Window.Height = 960;
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, _patch));
        await rig.SettleAsync();
        var editor = (ModifyHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
        var pane = editor.OriginalCode!;
        await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready } && !pane.Scope.Rows.IsEmpty, TimeSpan.FromSeconds(30));
        await rig.SettleAsync();

        return editor;
    }

    private static void NothingIsCutOff(FrameworkElement view)
    {
        foreach (var card in WindowHelpers.Descendants<HeaderedContentControl>(view))
        {
            var inside = BoundsIn(card, view);
            Assert.True(inside.Right <= view.ActualWidth + 0.5, $"{card.Header} ends at {inside.Right}.");
            foreach (var element in WindowHelpers.Descendants<FrameworkElement>(card).Where(static e => e is TextBlock or ButtonBase or ListBoxItem or TextBox or DatePicker or ComboBox && e.IsVisible))
            {
                // What is laid out wider than its place is clipped by the layout.
                var clip = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(element);
                Assert.True(clip is null || clip.Bounds.Width >= element.RenderSize.Width - 0.5, $"{card.Header}: {element} {(element as TextBlock)?.Text} is cut off.");
                Assert.True(BoundsIn(element, view).Right <= inside.Right + 0.5, $"{card.Header}: {element} {(element as TextBlock)?.Text} sticks out.");
            }
        }
    }

    // The words the operand type box of a row shows have all the width they ask for.
    private static void AssertReadWhole(EditorRig rig, int row)
    {
        var type = rig.Find<ComboBox>($"Operand type of instruction {row}");
        var words = WindowHelpers.Descendants<TextBlock>(type).Single(static block => block.IsVisible && block.Text == "Instruction");
        var wanted = new FormattedText("Instruction", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(words.FontFamily, words.FontStyle, words.FontWeight, words.FontStretch), words.FontSize, Brushes.Black, 1).Width;
        var clip = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(words);
        var given = clip is null ? words.ActualWidth : Math.Min(clip.Bounds.Width, words.ActualWidth);
        Assert.True(given >= wanted - 0.5, $"\"Instruction\" has {given} of {wanted}.");
    }

    private static T One<T>(DependencyObject root)
        where T : DependencyObject => Assert.Single(WindowHelpers.Descendants<T>(root));

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    // The "Where" card has one block for code and one for a sentence under one name, and shows one of them.
    private static TextBlock Named(DependencyObject root, string name)
    {
        var named = WindowHelpers.Descendants<TextBlock>(root).Where(block => AutomationProperties.GetName(block) == name).ToList();

        return named.Count > 1 ? named.Single(static block => block.IsVisible) : named.Single();
    }

    // A hook in the category "Player" and one built on it.
    private static Project Clones(string gameFolder)
    {
        var first = EditorProjects.Simple(_hurt, EditorProjects.Main, "BasePlayer", category: "Player");
        var clone = EditorProjects.Simple(_patch, EditorProjects.Main, "BasePlayer", category: "Player") with { BaseHookName = _hurt, Order = 1 };

        return new Project("Rust (Oxide)", gameFolder, null, [new Layer("main", LayerRole.Custom, false, "build-1", [new Manifest(EditorProjects.Main, [first, clone], [], [])])]);
    }

    [Fact]
    public void The_category_of_a_clone_is_read_only_and_says_where_it_is_set()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await EditorRig.ShowAsync(Clones);
            _ = await OpenAsync(rig, _patch);

            var box = rig.Find<TextBox>("Category");
            Assert.True(box.IsReadOnly);
            Assert.Equal("Player", box.Text);
            var note = WindowHelpers.Descendants<TextBlock>(One<HookCardView>(rig.Window)).Single(block => block.Text == "Set on " + _hurt);
            Assert.True(note.IsVisible);
            Assert.True(BoundsIn(note, rig.Window).Top >= BoundsIn(box, rig.Window).Bottom, "The note is under the box.");

            // On the first hook the box is the usual one, and what is typed there goes to the clone too.
            _ = await OpenAsync(rig, _hurt);
            box = rig.Find<TextBox>("Category");
            Assert.False(box.IsReadOnly);
            Assert.DoesNotContain(WindowHelpers.VisibleTexts(One<HookCardView>(rig.Window)), static text => text.StartsWith("Set on", StringComparison.Ordinal));
            Assert.True(box.Focus());
            box.Text = "Server";
            Assert.True(KeyInput.Press(box, Key.Enter));
            await rig.SettleAsync();
            Assert.Equal("Server", HookOf(rig, _patch).Category);

            _ = await OpenAsync(rig, _patch);
            Assert.Equal("Server", rig.Find<TextBox>("Category").Text);
            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void The_cards_stand_in_the_order_of_the_mockup()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync(rig, _hurt);
            var view = One<SimpleHookEditorView>(rig.Window);

            var titles = WindowHelpers.Descendants<HeaderedContentControl>(view)
                .OrderBy(card => BoundsIn(card, view).Top)
                .Select(static card => (string)card.Header);

            Assert.Equal(["WHERE", "IN SCOPE HERE", "CALL", "DEPRECATION", "HOOK"], titles);
            Assert.Equal("Saves to " + ((SimpleHookEditorViewModel)view.DataContext).LayerFileName, Named(view, "Layer file").Text);
            Assert.Equal(_hurt, Named(view, "Name in the project").Text);
        });
    }

    [Fact]
    public void The_collapsible_above_the_IL_is_gone()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new ListingGameAssemblies(30);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            var editor = await OpenAsync(rig, _hurt);
            await StaRunner.WaitUntilAsync(() => editor.OriginalIl!.State == MethodListingState.Ready);
            await rig.SettleAsync();

            Assert.DoesNotContain(WindowHelpers.Descendants<ToggleButton>(rig.Window), static toggle => AutomationProperties.GetName(toggle) == "Locals and parameters");
            Assert.DoesNotContain("Locals and parameters", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void Where_shows_the_statement_and_its_arrows_move_the_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var card = One<WhereCardView>(rig.Window);
            var lines = editor.OriginalCode!.Text.Split('\n');

            var next = rig.Find<Button>("Next statement");
            Assert.True(next.IsEnabled);
            Assert.False(rig.Find<Button>("Previous statement").IsEnabled);
            var line = editor.OriginalCode.InjectionLine!.Value;
            Assert.Equal($"line {line}", Named(card, "Position").Text);
            Assert.Equal(lines[line - 1].Trim(), Named(card, "Target statement").Text);

            WindowHelpers.Click(next);
            await rig.SettleAsync();

            var moved = editor.OriginalCode.InjectionLine!.Value;
            Assert.True(moved > line);
            Assert.True(HookOf(rig, _hurt).InjectionIndex > 0);
            Assert.Equal($"line {moved}", Named(card, "Position").Text);
            Assert.Equal(lines[moved - 1].Trim(), Named(card, "Target statement").Text);
            Assert.True(rig.Find<Button>("Previous statement").IsEnabled);
        });
    }

    [Fact]
    public void A_Simple_hook_is_shown_by_line_with_the_side_choice_and_no_switch()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var card = One<WhereCardView>(rig.Window);

            Assert.True(HasNoSwitch(rig));
            Assert.True(rig.Find<ListBoxItem>("Insert before").IsSelected);
            Assert.True(rig.Find<ListBoxItem>("Insert after").IsVisible);
            Assert.False(rig.Find<TextBox>("Injection index").IsVisible);
            Assert.StartsWith("line ", Named(card, "Position").Text, StringComparison.Ordinal);
            Assert.True(rig.Find<Button>("Next statement").IsVisible);
            Assert.DoesNotContain("#", WindowHelpers.VisibleTexts(card));
            Assert.DoesNotContain("Replace", WindowHelpers.VisibleTexts(card));

            // The choice stands over the arrows.
            Assert.True(BoundsIn(rig.Find<ListBoxItem>("Insert before"), card).Bottom <= BoundsIn(rig.Find<Button>("Next statement"), card).Top);

            // The hook starts on the condition, which has no place after it: the choice says why.
            var after = rig.Find<ListBoxItem>("Insert after");
            Assert.False(after.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(after));
            Assert.Equal(editor.Where.InsertAfterHelp, after.ToolTip);
            Assert.Equal(editor.Where.InsertAfterHelp, AutomationProperties.GetHelpText(after));
            Assert.Contains("A hook cannot go after this line", Named(card, "Where note").Text, StringComparison.Ordinal);
            Assert.False(rig.Session.CanUndo);
        });
    }

    [Fact]
    public void The_IL_hook_is_shown_by_number_with_no_switch_and_no_side_choice()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenIlWithCodeAsync(rig);
            var card = One<WhereCardView>(rig.Window);

            Assert.True(HasNoSwitch(rig));
            Assert.False(rig.Find<ListBoxItem>("Insert before").IsVisible);
            Assert.False(rig.Find<ListBoxItem>("Insert after").IsVisible);
            var index = rig.Find<TextBox>("Injection index");
            Assert.True(index.IsVisible);
            Assert.Equal("0", index.Text);
            Assert.Contains("#", WindowHelpers.VisibleTexts(card));
            Assert.DoesNotContain(WindowHelpers.VisibleTexts(card), static text => text.StartsWith("line ", StringComparison.Ordinal));
            Assert.Equal(editor.Where.TargetText, Named(card, "Target instruction").Text);
            Assert.EndsWith("Use the arrows, click the number to type it, or Move hook here on a code line or IL row.", Named(card, "Where note").Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Injection index", WindowHelpers.VisibleTexts(rig.Window));

            // One row: the arrows, the number and the instruction.
            var row = BoundsIn(rig.Find<Button>("Next instruction"), card);
            Assert.InRange(BoundsIn(index, card).Top, row.Top - 8, row.Bottom);
            Assert.InRange(BoundsIn(Named(card, "Target instruction"), card).Top, row.Top - 8, row.Bottom);

            WindowHelpers.Click(rig.Find<Button>("Next instruction"));
            await rig.SettleAsync();
            Assert.Equal(1, ModifyOf(rig).InjectionIndex);
            Assert.Equal("1", index.Text);
        });
    }

    [Fact]
    public void The_numbers_of_the_IL_card_read_as_text_and_become_fields_when_they_have_the_keyboard()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            _ = await OpenIlWithCodeAsync(rig);

            foreach (var name in new[] { "Injection index", "Remove count" })
            {
                var box = rig.Find<TextBox>(name);
                Assert.Same(rig.Window.FindResource("Style.TextBox.PlainNumber"), box.Style);
                Assert.True(box.IsTabStop);
                var frame = (Border)box.Template.FindName("Frame", box);
                var width = box.ActualWidth;
                Assert.Equal(Colors.Transparent, ((SolidColorBrush)frame.BorderBrush).Color);
                Assert.Equal(Colors.Transparent, ((SolidColorBrush)frame.Background).Color);

                Assert.True(box.Focus());
                await rig.SettleAsync();

                Assert.NotEqual(Colors.Transparent, ((SolidColorBrush)frame.BorderBrush).Color);
                Assert.NotEqual(Colors.Transparent, ((SolidColorBrush)frame.Background).Color);

                // Its size stays, so that no button moves from under the pointer when the box loses the keyboard.
                Assert.Equal(width, box.ActualWidth);
            }
        });
    }

    [Fact]
    public void Without_code_the_card_shows_the_number_and_why()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            foreach (var name in new[] { _hurt, "InitOxide" })
            {
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
                await rig.SettleAsync();
                var editor = (HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                var card = One<WhereCardView>(rig.Window);

                Assert.True(HasNoSwitch(rig));
                Assert.False(rig.Find<ListBoxItem>("Insert before").IsVisible);
                Assert.True(rig.Find<TextBox>("Injection index").IsVisible);
                Assert.Equal(editor.Where.TargetText, Named(card, "Target instruction").Text);
                Assert.NotEmpty(editor.Where.TargetText);
            }
        });
    }

    [Fact]
    public void The_side_choice_is_worked_by_the_keyboard_and_one_of_the_two_stays_selected()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            await ClickLineAsync(rig, LineOf(editor.OriginalCode!, "_health -= "));
            await PressLineAsync(rig, CodeOf(rig), "Move hook here");
            var start = HookOf(rig, _hurt).InjectionIndex;
            var before = rig.Find<ListBoxItem>("Insert before");
            var after = rig.Find<ListBoxItem>("Insert after");
            Assert.True(after.IsEnabled);

            Assert.True(before.Focus());
            Assert.True(KeyInput.Press(before, Key.Right));
            await rig.SettleAsync();
            Assert.True(HookOf(rig, _hurt).InjectionIndex > start);
            Assert.True(after.IsSelected);
            Assert.True(after.IsKeyboardFocused);

            // What UI Automation or Ctrl+Space takes off is put back.
            ((ISelectionItemProvider)new ListBoxItemAutomationPeer(after, new ListBoxAutomationPeer(rig.Find<ListBox>("Insert before or after the line")))).RemoveFromSelection();
            await rig.SettleAsync();
            Assert.True(after.IsSelected);

            Assert.True(KeyInput.Press(after, Key.Left));
            await rig.SettleAsync();
            Assert.Equal(start, HookOf(rig, _hurt).InjectionIndex);
            Assert.True(before.IsSelected);
        });
    }

    [Theory]
    [InlineData(_hurt)]
    [InlineData("InitOxide")]
    public void No_single_click_or_Enter_in_the_code_or_the_IL_changes_anything(string hook)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(LineHooks, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig, hook);
            var pane = editor.OriginalCode!;
            var before = rig.Session.Project;
            var asked = 0;
            pane.HookRequested += (_, _) => asked++;
            var line = LineOf(pane, "_health -= ");
            var view = CodeOf(rig);
            view.ScrollToLine(line);
            await rig.SettleAsync();

            // A single click and a Shift click on the code only select.
            CodeViewMouse.Click(view, line);
            await rig.SettleAsync();
            Assert.Equal(line, pane.SelectedLine);
            var block = pane.Decompiled!.StatementAtLine(line)!;
            Assert.Equal((block.InstructionStart, block.InstructionEnd - 1), pane.HighlightedIlIndexes);
            CodeViewMouse.Click(view, line);
            var at = CodeViewMouse.MiddleOf(view, line);
            CodeViewMouse.Raise(view, Mouse.MouseDownEvent, at, 1, shift: true);
            CodeViewMouse.Raise(view, Mouse.MouseUpEvent, at, 1, shift: true);
            var area = WindowHelpers.Descendants<ICSharpCode.AvalonEdit.Editing.TextArea>(view).Single();
            Assert.True(area.Focus());
            _ = KeyInput.Press(area, Key.Enter);
            await rig.SettleAsync();

            // The same on the instructions.
            var other = pane.Decompiled.StatementAtLine(LineOf(pane, "_armour = "))!;
            await ClickRowAsync(rig, other.InstructionEnd - 1);
            Assert.Equal(other.StartLine, pane.SelectedLine);
            await ClickRowAsync(rig, other.InstructionEnd - 1);
            await ClickRowAsync(rig, block.InstructionStart, modifiers: ModifierKeys.Shift);
            _ = KeyInput.Press(await IlRowAsync(rig, other.InstructionStart), Key.Enter);
            await rig.SettleAsync();

            Assert.Same(before, rig.Session.Project);
            Assert.False(rig.Session.CanUndo);
            Assert.Equal(0, asked);

            // A click on the row that is selected already says it again, after the code showed another line.
            var row = other.InstructionEnd - 1;
            await ClickRowAsync(rig, row);
            pane.SelectLineCommand.Execute(line);
            await rig.SettleAsync();
            await ClickRowAsync(rig, row);
            Assert.Equal(other.StartLine, pane.SelectedLine);
        });
    }

    [Theory]
    [InlineData(_hurt)]
    [InlineData("InitOxide")]
    public void Move_hook_here_is_on_the_selected_line_and_takes_the_hook_there_and_Ctrl_Enter_does_the_same(string hook)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(LineHooks, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig, hook);
            var pane = editor.OriginalCode!;
            var card = One<WhereCardView>(rig.Window);
            var view = CodeOf(rig);
            var move = LineButton(view, "Move hook here");
            Assert.Equal("Move hook here", move.Content);
            Assert.EndsWith("Use the arrows, or Move hook here on a code line or IL row.", Named(card, "Where note").Text, StringComparison.Ordinal);

            // There is no other button for it, and none that adds a hook.
            Assert.Same(move, Assert.Single(LineButtons(rig.Window)));
            Assert.DoesNotContain(WindowHelpers.Descendants<Button>(rig.Window), static button => AutomationProperties.GetName(button) == "Add hook here");

            // The hook's own line is selected: nothing to move, and the button says why.
            Assert.False(move.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(move));
            Assert.Equal("The hook is here already.", move.ToolTip);
            Assert.Equal("The hook is here already.", AutomationProperties.GetHelpText(move));

            var line = LineOf(pane, "_health -= ");
            await ClickLineAsync(rig, line);
            move = LineButton(view, "Move hook here");
            Assert.True(move.IsEnabled);
            Assert.False(rig.Session.CanUndo);
            await PressLineAsync(rig, view, "Move hook here");

            Assert.Equal($"line {line}", Named(card, "Position").Text);
            Assert.False(LineButton(view, "Move hook here").IsEnabled);
            Assert.True(rig.Session.Undo());
            Assert.False(rig.Session.CanUndo);
            await rig.SettleAsync();

            // Ctrl+Enter is the same, on the code and on the instructions.
            await ClickLineAsync(rig, line);
            var area = WindowHelpers.Descendants<ICSharpCode.AvalonEdit.Editing.TextArea>(view).Single();
            Assert.True(area.Focus());
            Assert.True(KeyInput.Press(area, Key.Enter, control: true));
            await rig.SettleAsync();
            Assert.Equal($"line {line}", Named(card, "Position").Text);

            var other = pane.Decompiled!.StatementAtLine(LineOf(pane, "_armour = "))!;
            await ClickRowAsync(rig, other.InstructionStart);
            var item = await IlRowAsync(rig, other.InstructionStart);
            Assert.True(item.Focus());
            _ = KeyInput.Press(item, Key.Enter, control: true);
            await rig.SettleAsync();
            Assert.Equal($"line {other.StartLine}", Named(card, "Position").Text);
        });
    }

    [Fact]
    public void The_selected_row_of_the_IL_has_the_button_so_that_the_IL_alone_has_it_too()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var pane = editor.OriginalCode!;
            pane.Mode = CodePaneMode.Il;
            await rig.SettleAsync();
            var card = One<WhereCardView>(rig.Window);
            var target = pane.Decompiled!.StatementAtLine(LineOf(pane, "_health -= "))!;
            var other = pane.Decompiled.StatementAtLine(LineOf(pane, "_armour = "))!;

            await ClickRowAsync(rig, target.InstructionStart);
            var row = await IlRowAsync(rig, target.InstructionStart);
            var move = LineButton(row, "Move hook here");
            Assert.Same(move, Assert.Single(LineButtons(rig.Window)));
            Assert.True(move.IsEnabled);
            Assert.False(rig.Session.CanUndo);

            // It covers none of the row's text.
            CoversNoText(row, move);

            WindowHelpers.Click(move);
            await rig.SettleAsync();
            Assert.Equal(target.InstructionStart, HookOf(rig, _hurt).InjectionIndex);
            Assert.Equal($"line {target.StartLine}", Named(card, "Position").Text);
            Assert.False(LineButton(await IlRowAsync(rig, target.InstructionStart), "Move hook here").IsEnabled);

            // Several rows are a selection to copy, not a place.
            await ClickRowAsync(rig, other.InstructionStart, modifiers: ModifierKeys.Shift);
            Assert.True(IlRowsOf(rig).SelectedItems.Count > 1);
            Assert.Empty(LineButtons(rig.Window));

            // A line picked in the code takes the selection of the list with it.
            IlRowsOf(rig).UnselectAll();
            await ClickRowAsync(rig, other.InstructionStart);
            Assert.Single(LineButtons(rig.Window));
            pane.Mode = CodePaneMode.Both;
            await rig.SettleAsync();
            Assert.Equal(2, LineButtons(rig.Window).Count);
            await ClickLineAsync(rig, LineOf(pane, "_log.Add("));
            Assert.Same(LineButton(CodeOf(rig), "Move hook here"), Assert.Single(LineButtons(rig.Window)));

            // A row that is left selected while the code shows another statement has none either.
            await ClickRowAsync(rig, other.InstructionStart);
            pane.SelectLineCommand.Execute(target.StartLine);
            await rig.SettleAsync();
            Assert.Same(LineButton(CodeOf(rig), "Move hook here"), Assert.Single(LineButtons(rig.Window)));
        });
    }

    // Where the characters of a text block of a row are: the block itself may be wider than its text.
    private static Rect DrawnText(TextBlock block, FrameworkElement row)
    {
        var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
        var width = new FormattedText(block.Text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, block.FontSize, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
        var bounds = BoundsIn(block, row);

        return new Rect(bounds.Left, bounds.Top, Math.Min(bounds.Width, width), bounds.Height);
    }

    private static void CoversNoText(ListBoxItem row, Button button)
    {
        var bounds = BoundsIn(button, row);
        foreach (var block in WindowHelpers.Descendants<TextBlock>(row).Where(block => block.IsVisible && block.Text.Length > 0 && !button.IsAncestorOf(block)))
        {
            var overlap = Rect.Intersect(bounds, DrawnText(block, row));
            Assert.True(overlap.IsEmpty || overlap.Width < 0.5 || overlap.Height < 0.5, $"The button at {bounds} covers \"{block.Text}\".");
        }
    }

    // Where there is no space beside the operand, the button has a line of its own in the row.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_button_of_an_IL_row_takes_nothing_from_its_opcode_and_operand(bool narrow)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var pane = editor.OriginalCode!;
            rig.Window.Width = narrow ? rig.Window.MinWidth : 1800;
            rig.Window.Height = 800;
            pane.Mode = narrow ? CodePaneMode.Both : CodePaneMode.Il;
            await rig.SettleAsync();
            var statement = pane.Decompiled!.StatementAtLine(LineOf(pane, "_armour = "))!;
            var index = pane.Il.Rows.Skip(statement.InstructionStart).First(static row => row.OpCode == "call").Index;

            // The opcode and the operand, as wide as they are in a row without the button.
            static TextBlock[] Texts(ListBoxItem row) => [.. WindowHelpers.Descendants<TextBlock>(row).Where(static block => block.IsVisible && block.DataContext is ListedInstructionRow instruction
                && (block.Text == instruction.OpCode || block.Text == instruction.ShortOperand))];
            var widths = Texts(await IlRowAsync(rig, index)).Select(static block => block.ActualWidth).ToList();
            Assert.Equal(2, widths.Count);
            Assert.All(widths, static width => Assert.True(width > 0));

            await ClickRowAsync(rig, index);
            var row = await IlRowAsync(rig, index);
            var move = LineButton(row, "Move hook here");

            Assert.Equal(widths, Texts(row).Select(static block => block.ActualWidth));
            CoversNoText(row, move);
            var bounds = BoundsIn(move, row);
            Assert.True(bounds.Left >= 0 && bounds.Right <= row.ActualWidth + 0.5 && bounds.Bottom <= row.ActualHeight + 0.5, $"The button at {bounds} leaves the row of {row.ActualWidth} by {row.ActualHeight}.");
            Assert.InRange(row.ActualWidth - bounds.Right, 0, 12);
            if (narrow)
            {
                Assert.True(bounds.Top >= BoundsIn(Texts(row)[1], row).Bottom - 0.5, "The button has its own line.");
            }
            else
            {
                Assert.Equal(20, row.ActualHeight, 1.0);
            }
        });
    }

    // The line of the button makes the row taller, and the rows below move: the second press of a double click may be on another one.
    [Fact]
    public void The_second_press_of_a_double_click_in_the_IL_does_not_move_the_selection_to_another_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var index = editor.OriginalCode!.Decompiled!.StatementAtLine(LineOf(editor.OriginalCode, "_health -= "))!.InstructionStart;
            await ClickRowAsync(rig, index);

            async Task<bool> PressedAsync(int row, int clicks)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
                typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
                (await IlRowAsync(rig, row)).RaiseEvent(args);

                return args.Handled;
            }

            // Handled, the press does not reach the list, which selects on it.
            Assert.True(await PressedAsync(index + 1, 2));
            Assert.False(await PressedAsync(index, 2));
            Assert.False(await PressedAsync(index + 1, 1));
        });
    }

    [Fact]
    public void The_button_of_the_last_row_on_the_screen_is_brought_into_view()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            await OpenWithCodeAsync(rig);
            rig.Window.Width = rig.Window.MinWidth;
            rig.Window.Height = 800;
            await rig.SettleAsync();
            var rows = IlRowsOf(rig);
            double Bottom(FrameworkElement element) => element.TransformToAncestor(rows).TransformBounds(new Rect(element.RenderSize)).Bottom;
            var last = Enumerable.Range(0, rows.Items.Count).Last(i => rows.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem { IsVisible: true } item && Bottom(item) <= rows.ActualHeight + 0.5);

            await ClickRowAsync(rig, last);
            await rig.SettleAsync();

            var row = (ListBoxItem)rows.ItemContainerGenerator.ContainerFromIndex(last);
            var move = LineButton(row, "Move hook here");
            Assert.True(row.ActualHeight > 30, "The button has its own line.");
            Assert.True(Bottom(move) <= rows.ActualHeight + 0.5, $"The button ends at {Bottom(move)} of {rows.ActualHeight}.");
        });
    }

    [Fact]
    public void A_move_to_an_instruction_picked_in_the_IL_leaves_the_list_where_it_is()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);
            var pane = editor.OriginalCode!;
            var target = pane.Decompiled!.StatementAtLine(LineOf(pane, "_health -= "))!;
            await ClickRowAsync(rig, target.InstructionStart);

            // With the row at the top of the list, centring it would move the list.
            var scroll = WindowHelpers.Descendants<ScrollViewer>(IlRowsOf(rig)).First();
            scroll.ScrollToVerticalOffset(target.InstructionStart);
            await rig.SettleAsync();
            var offset = scroll.VerticalOffset;
            Assert.Equal(target.InstructionStart, offset);

            await PressLineAsync(rig, await IlRowAsync(rig, target.InstructionStart), "Move hook here");

            Assert.Equal(target.InstructionStart, HookOf(rig, _hurt).InjectionIndex);
            Assert.Equal(offset, scroll.VerticalOffset);
        });
    }

    [Fact]
    public void The_typed_index_is_applied_on_Enter_focus_loss_and_Ctrl_S_and_half_typed_text_stays_across_tabs()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            _ = await OpenIlWithCodeAsync(rig);

            var index = rig.Find<TextBox>("Injection index");
            index.Text = "1";
            Assert.True(KeyInput.Press(index, Key.Enter));
            await rig.SettleAsync();
            Assert.Equal(1, ModifyOf(rig).InjectionIndex);

            Assert.True(index.Focus());
            index.Text = "2";
            Assert.True(rig.Find<TextBox>("Category").Focus());
            await rig.SettleAsync();
            Assert.Equal(2, ModifyOf(rig).InjectionIndex);

            // Text that is no number is there again after another tab.
            index.Text = "1x";
            await rig.SettleAsync();
            _ = await OpenAsync(rig, "OnPlayerHurtStart");
            _ = await OpenIlWithCodeAsync(rig);
            index = rig.Find<TextBox>("Injection index");
            Assert.Equal("1x", index.Text);
            Assert.Contains("Enter a whole number", WindowHelpers.VisibleTexts(One<WhereCardView>(rig.Window)));

            index.Text = "0";
            Assert.True(KeyInput.Press(index, Key.S, control: true));
            await StaRunner.WaitUntilAsync(() => !rig.Session.IsDirty && !rig.ViewModel.IsBusy);
            var saved = await ProjectSession.OpenAsync(rig.Session.FilePath!, CancellationToken.None);
            var written = saved.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<ModifyHook>().Single(hook => hook.Name == _patch);
            Assert.Equal((0, IndexBase.Original), (written.InjectionIndex, written.IndexBase));
        });
    }

    [Theory]
    [InlineData(_hurt)]
    [InlineData(_patch)]
    public void Nothing_of_the_Where_card_is_cut_off_in_the_narrowest_column_either_way(string hook)
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig, hook);
            ((ColumnDefinition)One<HookEditorTabView>(rig.Window).FindName("ConfigColumn")).Width = new GridLength(380);
            await rig.SettleAsync();
            var view = (FrameworkElement)VisualTreeHelper.GetParent(One<WhereCardView>(rig.Window));

            NothingIsCutOff(view);

            if (hook == _hurt)
            {
                // With the choice after a line.
                await ClickLineAsync(rig, LineOf(editor.OriginalCode!, "_health -= "));
                await PressLineAsync(rig, CodeOf(rig), "Move hook here");
                rig.Find<ListBoxItem>("Insert after").IsSelected = true;
                await rig.SettleAsync();
                NothingIsCutOff(view);

                return;
            }

            rig.Find<TextBox>("Injection index").Text = "abc";
            await rig.SettleAsync();
            NothingIsCutOff(view);
            var message = WindowHelpers.Descendants<TextBlock>(view).Single(static block => block.IsVisible && block.Text == "Enter a whole number");
            var note = Named(view, "Where note");
            Assert.True(BoundsIn(message, view).Bottom <= BoundsIn(note, view).Top + 0.5, "The message lies over the note.");
        });
    }

    [Fact]
    public void With_custom_arguments_a_scope_row_adds_itself()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenWithCodeAsync(rig);

            // With another choice of arguments the rows are only read.
            Assert.False(rig.Find<Button>("this").IsEnabled);
            Assert.False(rig.Find<TextBox>("Argument string").IsVisible);

            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
            await rig.SettleAsync();
            Assert.True(rig.Find<TextBox>("Argument string").IsVisible);

            WindowHelpers.Click(rig.Find<Button>("Add this to the argument string"));
            WindowHelpers.Click(rig.Find<Button>("Add amount to the argument string"));
            await rig.SettleAsync();

            Assert.Equal("this, a0", HookOf(rig, _hurt).ArgumentString);
            Assert.Equal("this, a0", rig.Find<TextBox>("Argument string").Text);
            Assert.Equal("Passes this, amount. Click a row of In scope here to add it.", Named(rig.Window, "Argument string help").Text);
            Assert.Equal(ArgumentBehavior.UseArgumentString, HookOf(rig, _hurt).ArgumentBehavior);
            Assert.False(editor.HasPendingEdits);
        });
    }

    [Fact]
    public void Arguments_are_pills()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync(rig, _hurt);

            var arguments = rig.Find<ListBox>("Argument behavior");
            var items = WindowHelpers.Descendants<ListBoxItem>(arguments).ToList();
            Assert.Equal(["None", "This", "Parameters", "This + parameters", "Custom"], items.Select(static item => AutomationProperties.GetName(item)));
            Assert.Same(rig.Window.FindResource("Style.ListBoxItem.Pill"), items[0].Style);
            Assert.Equal(ArgumentBehavior.All, arguments.SelectedValue);

            // Side by side, not one under the other.
            Assert.Equal(BoundsIn(items[0], arguments).Top, BoundsIn(items[1], arguments).Top, 0.5);

            // Picking one applies it at once, as one edit.
            arguments.SelectedValue = ArgumentBehavior.JustThis;
            await rig.SettleAsync();
            Assert.Equal(ArgumentBehavior.JustThis, HookOf(rig, _hurt).ArgumentBehavior);
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.Equal(ArgumentBehavior.All, arguments.SelectedValue);
            Assert.False(rig.Session.CanUndo);

            var returns = rig.Find<ListBox>("Return behavior");
            Assert.Equal(4, returns.Items.Count);
            Assert.Equal(ReturnBehavior.ExitWhenValidType, returns.SelectedValue);
        });
    }

    [Theory]
    [InlineData("Argument behavior", Key.Left)]
    [InlineData("Return behavior", Key.Up)]
    public void A_pill_cannot_be_unselected(string list, Key toAnother)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync(rig, _hurt);
            var pills = rig.Find<ListBox>(list);
            var chosen = pills.SelectedValue;
            var pill = (ListBoxItem)pills.ItemContainerGenerator.ContainerFromItem(pills.SelectedItem);
            var before = rig.Session.Project;

            // Ctrl+Space, as Ctrl+click, takes the selection off an item of a list; a screen reader can ask for the same.
            Assert.True(pill.Focus());
            _ = KeyInput.Press(pill, Key.Space, control: true);
            await rig.SettleAsync();
            Assert.Equal(chosen, pills.SelectedValue);
            Assert.True(pill.IsSelected);

            var peer = UIElementAutomationPeer.CreatePeerForElement(pills).GetChildren().Single(child => child.GetName() == AutomationProperties.GetName(pill));
            ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).RemoveFromSelection();
            await rig.SettleAsync();
            Assert.Equal(chosen, pills.SelectedValue);
            Assert.True(pill.IsSelected);
            Assert.False(Validation.GetHasError(pills));
            Assert.Same(before, rig.Session.Project);

            // A typed field is still applied.
            var category = rig.Find<TextBox>("Category");
            category.Text = "Players";
            Assert.True(KeyInput.Press(category, Key.Enter));
            Assert.Equal("Players", HookOf(rig, _hurt).Category);

            // The arrow keys still pick another pill: the one beside it, or in the row over it.
            Assert.True(pill.Focus());
            _ = KeyInput.Press(pill, toAnother);
            await rig.SettleAsync();
            Assert.NotEqual(chosen, pills.SelectedValue);
            Assert.False(Validation.GetHasError(pills));
        });
    }

    [Fact]
    public void Each_hook_keeps_its_own_return_choice_when_the_words_of_the_choices_differ()
    {
        StaRunner.RunAsync(async () =>
        {
            // The same view shows one editor after the other, and the list of a method that returns bool is another list.
            using var rig = await EditorRig.ShowAsync(static folder =>
            {
                var yes = new MethodSignature(MethodExposure.Public, "System.Boolean", "CanHurt", []);

                return new Project("Bool", folder, null,
                [
                    new Layer("main", LayerRole.Custom, false, "build-1",
                    [
                        new Manifest(
                            EditorProjects.Main,
                            [
                                EditorProjects.Simple(_hurt, EditorProjects.Main, "BasePlayer"),
                                EditorProjects.Simple("CanPlayerHurt", EditorProjects.Main, "BasePlayer", yes) with { ReturnBehavior = ReturnBehavior.ExitWhenNonNull },
                            ],
                            [],
                            []),
                    ]),
                ]);
            });
            _ = await OpenAsync(rig, _hurt);
            _ = await OpenAsync(rig, "CanPlayerHurt");
            var before = rig.Session.Project;

            foreach (var (hook, chosen, words) in new[]
            {
                (_hurt, ReturnBehavior.ExitWhenValidType, "Return its value when it has the type of the method"),
                ("CanPlayerHurt", ReturnBehavior.ExitWhenNonNull, "Return its value when it is a bool"),
                (_hurt, ReturnBehavior.ExitWhenValidType, "Return its value when it has the type of the method"),
            })
            {
                _ = await OpenAsync(rig, hook);
                await rig.SettleAsync();

                var returns = rig.Find<ListBox>("Return behavior");
                Assert.Equal(chosen, returns.SelectedValue);
                Assert.Contains(words, returns.Items.Cast<ReturnChoice>().Select(static choice => choice.Label));
            }

            Assert.Same(before, rig.Session.Project);
        });
    }

    [Fact]
    public void A_bad_date_says_so_under_the_date()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync(rig, _hurt);
            var error = Named(rig.Window, "Removal date error");
            Assert.False(error.IsVisible);

            editor.IsDeprecated = true;
            editor.RemovalDateText = "2027-13-01";
            await rig.SettleAsync();

            var view = One<SimpleHookEditorView>(rig.Window);
            var picker = rig.Find<DatePicker>("Removal date");
            Assert.True(error.IsVisible);
            Assert.StartsWith("Removal date:", error.Text, StringComparison.Ordinal);
            var under = BoundsIn(error, view);
            var date = BoundsIn(picker, view);
            Assert.True(under.Top >= date.Bottom - 0.5, $"The error is at {under.Top}, the date ends at {date.Bottom}.");
            Assert.Equal(date.Left, under.Left, 1.5);

            editor.RemovalDateText = "2027-03-02";
            await rig.SettleAsync();
            Assert.False(error.IsVisible);
        });
    }

    [Fact]
    public void The_calendar_is_not_cut_off()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync(rig, _hurt);
            editor.IsDeprecated = true;
            await rig.SettleAsync();

            var picker = rig.Find<DatePicker>("Removal date");
            picker.BringIntoView();
            picker.IsDropDownOpen = true;
            await rig.SettleAsync();

            var popup = One<Popup>(picker);
            var calendar = Assert.IsType<Calendar>(popup.Child);
            var surface = (FrameworkElement)PresentationSource.FromVisual(calendar)!.RootVisual;
            var bounds = BoundsIn(calendar, surface);
            Assert.True(calendar.ActualWidth > 0 && calendar.ActualWidth >= calendar.DesiredSize.Width - calendar.Margin.Left - calendar.Margin.Right - 0.5);
            Assert.True(bounds.Left >= -0.5 && bounds.Top >= -0.5 && bounds.Right <= surface.ActualWidth + 0.5 && bounds.Bottom <= surface.ActualHeight + 0.5, $"{bounds} in {surface.RenderSize}");
            picker.IsDropDownOpen = false;
        });
    }

    [Fact]
    public void Nothing_of_the_cards_is_cut_off_in_the_narrowest_column()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            _ = await OpenWithCodeAsync(rig);
            ((ColumnDefinition)One<HookEditorTabView>(rig.Window).FindName("ConfigColumn")).Width = new GridLength(380);
            rig.Find<ListBox>("Argument behavior").SelectedValue = ArgumentBehavior.UseArgumentString;
            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            await rig.SettleAsync();
            var view = One<SimpleHookEditorView>(rig.Window);
            Assert.Equal(380, view.ActualWidth, 0.5);

            NothingIsCutOff(view);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the IL editor

    [Fact]
    public void The_IL_editor_has_the_cards_Where_In_scope_Instructions_inserted_and_Hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenIlWithCodeAsync(rig);
            var view = One<ModifyHookEditorView>(rig.Window);

            var cards = WindowHelpers.Descendants<HeaderedContentControl>(view).OrderBy(card => BoundsIn(card, view).Top).ToList();
            Assert.Equal(["WHERE", "IN SCOPE HERE", "INSTRUCTIONS INSERTED", "HOOK"], cards.Select(static card => (string)card.Header));
            Assert.Equal(_patch, Named(view, "Name in the project").Text);
            Assert.Contains(rig.Find<TextBox>("Hook name"), WindowHelpers.Descendants<TextBox>(cards[^1]));
            Assert.Contains("Original instructions removed", WindowHelpers.Descendants<TextBlock>(cards[0]).Select(static block => block.Text));

            // What is in scope is only read: an IL hook takes no argument string.
            Assert.All(WindowHelpers.Descendants<Button>(cards[1]), static row => Assert.Null(row.Command));

            // Where: by instruction, the instruction at the index and arrows that move one instruction.
            var first = editor.OriginalIl!.Rows[0];
            Assert.Equal("0", rig.Find<TextBox>("Injection index").Text);
            Assert.Equal($"{first.OpCode} {first.ShortOperand}".TrimEnd(), Named(cards[0], "Target instruction").Text);
            Assert.False(rig.Find<Button>("Previous instruction").IsEnabled);
            WindowHelpers.Click(rig.Find<Button>("Next instruction"));
            await rig.SettleAsync();
            Assert.Equal(1, ModifyOf(rig).InjectionIndex);
            Assert.Equal("1", rig.Find<TextBox>("Injection index").Text);
            Assert.StartsWith("Before this instruction", Named(cards[0], "Where note").Text, StringComparison.Ordinal);

            // The count of removed instructions: stepped or typed.
            Assert.False(rig.Find<Button>("Remove one fewer").IsEnabled);
            WindowHelpers.Click(rig.Find<Button>("Remove one more"));
            await rig.SettleAsync();
            Assert.Equal(1, ModifyOf(rig).RemoveCount);
            Assert.Equal("1", rig.Find<TextBox>("Remove count").Text);
            Assert.StartsWith("Replaces this instruction", Named(cards[0], "Where note").Text, StringComparison.Ordinal);
            var count = rig.Find<TextBox>("Remove count");
            count.Text = "3";
            Assert.True(KeyInput.Press(count, Key.Enter));
            await rig.SettleAsync();
            Assert.Equal(3, ModifyOf(rig).RemoveCount);
            Assert.StartsWith("Replaces 3 instructions from this one", Named(cards[0], "Where note").Text, StringComparison.Ordinal);
            WindowHelpers.Click(rig.Find<Button>("Remove one fewer"));
            await rig.SettleAsync();
            Assert.Equal(2, ModifyOf(rig).RemoveCount);
        });
    }

    [Fact]
    public void Each_instruction_shows_its_index_opcode_type_and_actions_with_the_operand_below()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod);
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerInit"));
            await rig.SettleAsync();
            var view = One<ModifyHookEditorView>(rig.Window);

            var opcode = rig.Find<ComboBox>("Opcode of instruction 1");
            var type = rig.Find<ComboBox>("Operand type of instruction 1");
            var operand = rig.Find<TextBox>("Operand of instruction 1");
            var line = BoundsIn(opcode, view);
            var head = Assert.IsType<InstructionHeadPanel>(((FrameworkElement)opcode.Parent).Parent);
            var position = Assert.IsType<TextBlock>(head.Children[0]);
            Assert.Equal("1", position.Text);
            Assert.True(BoundsIn(position, view).Right <= line.Left + 0.5);
            Assert.True(BoundsIn(type, view).Left >= line.Right);

            var right = BoundsIn(type, view).Right;
            foreach (var action in new[] { "Move instruction 1 up", "Move instruction 1 down", "Duplicate instruction 1", "Remove instruction 1" })
            {
                var button = BoundsIn(rig.Find<Button>(action), view);
                Assert.True(button.Left >= right - 0.5 && button.Top < line.Bottom && button.Bottom > line.Top, $"{action} is at {button}.");
                right = button.Right;
            }

            var below = BoundsIn(operand, view);
            Assert.True(below.Top >= line.Bottom && below.Left >= line.Left - 0.5, $"The operand is at {below}.");

            // A branch operand says where it lands, under its box; a row without an operand has neither.
            var hint = Named(view, "Operand hint of instruction 1");
            Assert.True(hint.IsVisible);
            Assert.StartsWith("→", hint.Text, StringComparison.Ordinal);
            Assert.True(BoundsIn(hint, view).Top >= below.Bottom - 0.5);
            Assert.False(rig.Find<TextBox>("Operand of instruction 0").IsVisible);
            Assert.False(Named(view, "Operand hint of instruction 0").IsVisible);

            // Choosing an operand type brings the box; it goes again with the type.
            rig.Find<ComboBox>("Operand type of instruction 0").SelectedItem = OpType.Int32;
            await rig.SettleAsync();
            Assert.True(rig.Find<TextBox>("Operand of instruction 0").IsVisible);
        });
    }

    [Fact]
    public void Add_instruction_stands_under_the_list()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod);
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerInit"));
            await rig.SettleAsync();
            var view = One<ModifyHookEditorView>(rig.Window);
            var list = rig.Find<ItemsControl>("Instructions");
            var add = rig.Find<Button>("Add instruction");

            Assert.True(BoundsIn(add, view).Top >= BoundsIn(list, view).Bottom - 0.5);
            var rows = list.Items.Count;
            WindowHelpers.Click(add);
            await rig.SettleAsync();
            Assert.Equal(rows + 1, list.Items.Count);
            Assert.True(BoundsIn(add, view).Top >= BoundsIn(list, view).Bottom - 0.5);
        });
    }

    [Fact]
    public void Nothing_of_the_IL_cards_is_cut_off_in_the_narrowest_column()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenIlWithCodeAsync(rig);
            ((ColumnDefinition)One<HookEditorTabView>(rig.Window).FindName("ConfigColumn")).Width = new GridLength(380);
            WindowHelpers.Click(rig.Find<Button>("Add instruction"));
            await rig.SettleAsync();
            var row = editor.Instructions[^1];
            row.OpCode = "br";
            row.OpType = OpType.Instruction;
            row.Operand = "4";
            await rig.SettleAsync();
            var view = One<ModifyHookEditorView>(rig.Window);
            Assert.Equal(380, view.ActualWidth, 0.5);

            NothingIsCutOff(view);

            // The chosen operand type is read whole: a choice box does not scroll what it shows. There is no room for the buttons beside the boxes, so they stand over them.
            AssertReadWhole(rig, row.Index);
            Assert.True(BoundsIn(rig.Find<Button>($"Remove instruction {row.Index}"), view).Bottom <= BoundsIn(rig.Find<ComboBox>($"Opcode of instruction {row.Index}"), view).Top + 0.5);

            // At the width the column has by default they are one line, and the type is still whole.
            ((ColumnDefinition)One<HookEditorTabView>(rig.Window).FindName("ConfigColumn")).Width = new GridLength(440);
            await rig.SettleAsync();
            AssertReadWhole(rig, row.Index);
            Assert.True(BoundsIn(rig.Find<Button>($"Remove instruction {row.Index}"), view).Left >= BoundsIn(rig.Find<ComboBox>($"Operand type of instruction {row.Index}"), view).Right - 0.5);
        });
    }

    [Fact]
    public void The_IL_list_shows_a_member_in_short_with_the_full_form_in_the_tooltip_and_in_a_copy()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            var editor = await OpenIlWithCodeAsync(rig);
            var viewer = editor.OriginalIl!;
            var view = One<MethodListingView>(rig.Window);
            var list = Assert.IsType<ListBox>(view.FindName("Rows"));
            var row = viewer.Rows.First(static candidate => candidate.Operand.Contains('|', StringComparison.Ordinal) && candidate.ShortOperand.Length < candidate.Operand.Length);
            list.ScrollIntoView(row);
            await rig.SettleAsync();

            var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(row.Index);
            var operand = WindowHelpers.Descendants<TextBlock>(container).Single(block => block.Text == row.ShortOperand);
            Assert.Equal(row.Operand, operand.ToolTip);
            Assert.DoesNotContain("|", row.ShortOperand, StringComparison.Ordinal);

            string? copied = null;
            view.SetClipboardText = text => copied = text;
            list.SelectedItem = row;
            ApplicationCommands.Copy.Execute(null, list);
            Assert.Equal($"{row.Index}\t{row.OffsetText}\t{row.OpCode}\t{row.Operand}", copied);
        });
    }
}
