using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The instruction-index column and its header in the IL viewer, and the deprecation controls of the Simple hook editor with their mark in the hook list.
/// </summary>
public class IlIndexAndDeprecationViewTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _init = "OnPlayerInit";
    private const string _initOxide = "InitOxide";

    // ------------------------------------------------------------------------------------------------------------------------ helpers

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;

    private static async Task<T> OpenAsync<T>(EditorRig rig, string name)
        where T : HookEditorViewModel
    {
        rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
        await rig.SettleAsync();

        return Assert.IsType<T>(rig.ViewModel.SelectedTab!.Content);
    }

    private static SimpleHook HookOf(EditorRig rig, string name) =>
        rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == name);

    private static bool IsShown(DependencyObject element) => element is UIElement { IsVisible: true };

    private static IEnumerable<string> Texts(DependencyObject root) => WindowHelpers.VisibleTexts(root);

    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static TextBlock NamedBlock(DependencyObject root, string name) => WindowHelpers.Descendants<TextBlock>(root).Single(block => AutomationProperties.GetName(block) == name);

    private static ListBoxItem Container(ListBox list, int index) => (ListBoxItem)(list.ItemContainerGenerator.ContainerFromIndex(index) ?? throw new InvalidOperationException($"Row {index} is not realised."));

    private static Color BrushColor(FrameworkElement scope, string key) => ((SolidColorBrush)scope.FindResource(key)).Color;

    private static async Task<(ViewHost<MethodListingView> Host, MethodListingViewModel Viewer, ListingGameAssemblies Assemblies, EditorRig Rig)> ShowViewerAsync(int instructions, double width = 480)
    {
        var assemblies = new ListingGameAssemblies(instructions);
        var rig = await EditorRig.ShowAsync(assemblies: assemblies);
        var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
        var host = await ViewHost<MethodListingView>.ShowAsync(new MethodListingView(), viewer, width, 520);
        viewer.LoadCommand.Execute(null);
        await StaRunner.WaitUntilAsync(() => viewer.State == MethodListingState.Ready);
        await host.SettleAsync();

        return (host, viewer, assemblies, rig);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the index column

    [Fact]
    public void Every_row_shows_its_instruction_index_in_a_muted_monospace_column_and_a_branch_target_shows_the_number_of_the_branch()
    {
        StaRunner.RunAsync(async () =>
        {
            var (host, viewer, assemblies, rig) = await ShowViewerAsync(40);
            using (assemblies)
            using (rig)
            using (host)
            using (viewer)
            {
                var list = host.Find<ListBox>("Original IL instructions");
                var muted = BrushColor(host.Window, "Brush.TextMuted");

                for (var i = 0; i < 6; i++)
                {
                    var cell = NamedBlock(Container(list, i), "Instruction index");
                    Assert.Equal(i.ToString(System.Globalization.CultureInfo.InvariantCulture), cell.Text);
                    Assert.True(cell.IsVisible);
                    Assert.Equal(HorizontalAlignment.Right, cell.HorizontalAlignment);
                    Assert.Equal(muted, ((SolidColorBrush)cell.Foreground).Color);
                    Assert.StartsWith("Consolas", cell.FontFamily.Source, StringComparison.Ordinal);
                }

                // The listing has a branch from instruction 1 to instruction 11: the row it jumps to shows the number the branch operand has.
                var branch = viewer.Rows[1];
                Assert.Equal("br", branch.OpCode);
                var target = viewer.Rows.Single(static row => row.IsBranchTarget);
                Assert.Equal(branch.Operand, target.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(branch.Operand, NamedBlock(Container(list, target.Index), "Instruction index").Text);

                // The text of a row keeps its order: index, offset, opcode, operand.
                Assert.Equal(["0", "IL_0000", "nop"], Texts(Container(list, 0)).Take(3));
            }
        });
    }

    [Theory]
    [InlineData(420)]
    [InlineData(560)]
    [InlineData(900)]
    public void The_column_header_stays_above_the_rows_and_lines_up_with_the_columns_at_every_width(double width)
    {
        StaRunner.RunAsync(async () =>
        {
            var (host, viewer, assemblies, rig) = await ShowViewerAsync(120, width);
            using (assemblies)
            using (rig)
            using (host)
            using (viewer)
            {
                var list = host.Find<ListBox>("Original IL instructions");
                var window = host.Window;

                // The four named columns are there, with their header words and the explaining tooltip on the index.
                var index = NamedBlock(host.View, "Index column header");
                var offset = NamedBlock(host.View, "Offset column header");
                var opcode = NamedBlock(host.View, "Opcode column header");
                var operand = NamedBlock(host.View, "Operand column header");
                Assert.Equal(["#", "Offset", "Opcode", "Operand"], new[] { index, offset, opcode, operand }.Select(static block => block.Text));
                Assert.All(new[] { index, offset, opcode, operand }, block => Assert.True(block.IsVisible));
                var tip = Assert.IsType<string>(index.ToolTip);
                Assert.Contains("Instruction index", tip, StringComparison.Ordinal);
                Assert.Contains("injection index", tip, StringComparison.Ordinal);
                Assert.Contains("branch targets", tip, StringComparison.Ordinal);

                // Aligned: the right-aligned index cells end where the header's cell ends, the left-aligned columns begin where their header begins.
                var row = Container(list, 3);
                Assert.Equal(BoundsIn(index, window).Right, BoundsIn(NamedBlock(row, "Instruction index"), window).Right, 0.5);
                var rowCells = WindowHelpers.Descendants<TextBlock>(row).Where(static block => AutomationProperties.GetName(block).Length == 0).ToList();
                var rowOffset = rowCells.Single(static block => block.Text.StartsWith("IL_", StringComparison.Ordinal));
                var rowOpcode = rowCells.Single(block => block.Text == viewer.Rows[3].OpCode);
                Assert.Equal(BoundsIn(offset, window).Left, BoundsIn(rowOffset, window).Left, 0.5);
                Assert.Equal(BoundsIn(opcode, window).Left, BoundsIn(rowOpcode, window).Left, 0.5);
                var rowOperand = WindowHelpers.Descendants<TextBlock>(Container(list, 1)).Single(block => block.Text == viewer.Rows[1].Operand && block.ToolTip is not null);
                Assert.Equal(BoundsIn(operand, window).Left, BoundsIn(rowOperand, window).Left, 0.5);

                // The header is above the first row and is not part of the scrolling list.
                var headerBottom = BoundsIn(index, window).Bottom;
                Assert.True(headerBottom <= BoundsIn(row, window).Top);
                Assert.DoesNotContain(WindowHelpers.Descendants<ListBoxItem>(list), item => WindowHelpers.Descendants<TextBlock>(item).Any(block => ReferenceEquals(block, index)));

                // Scrolling the rows moves the rows and leaves the header where it is.
                var before = BoundsIn(index, window);
                var scroll = WindowHelpers.Descendants<ScrollViewer>(list).First();
                scroll.ScrollToVerticalOffset(70);
                await host.SettleAsync();
                Assert.True(scroll.VerticalOffset > 0);
                Assert.Equal(before, BoundsIn(index, window));
                Assert.True(index.IsVisible);
            }
        });
    }

    [Fact]
    public void The_header_is_themed_and_a_long_method_stays_virtualized_with_the_column()
    {
        StaRunner.RunAsync(async () =>
        {
            var (host, viewer, assemblies, rig) = await ShowViewerAsync(3000);
            using (assemblies)
            using (rig)
            using (host)
            using (viewer)
            {
                var list = host.Find<ListBox>("Original IL instructions");
                Assert.Equal(3000, list.Items.Count);
                Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 120);
                Assert.True(VirtualizingPanel.GetIsVirtualizing(list));

                // The header has the section style of the theme (muted, small, semi-bold), not the default text of the framework.
                var muted = BrushColor(host.Window, "Brush.TextMuted");
                foreach (var name in new[] { "Index column header", "Offset column header", "Opcode column header", "Operand column header" })
                {
                    var block = NamedBlock(host.View, name);
                    Assert.Same(host.Window.FindResource("Style.Text.Section"), block.Style);
                    Assert.Equal(muted, ((SolidColorBrush)block.Foreground).Color);
                    Assert.Equal(11, block.FontSize);
                    Assert.Equal(FontWeights.SemiBold, block.FontWeight);
                }

                // The last row, scrolled to, has its index: 2999.
                list.ScrollIntoView(list.Items[2999]);
                await host.SettleAsync();
                Assert.Equal("2999", NamedBlock(Container(list, 2999), "Instruction index").Text);
                Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 120);
            }
        });
    }

    [Fact]
    public void Copying_rows_puts_the_index_first_on_every_line()
    {
        StaRunner.RunAsync(async () =>
        {
            var assemblies = new ListingGameAssemblies(40);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            using var viewer = new MethodListingViewModel(IdOf(rig, _hurt), rig.Session, assemblies);
            var view = new MethodListingView();
            string? copied = null;
            view.SetClipboardText = text => copied = text;
            using var host = await ViewHost<MethodListingView>.ShowAsync(view, viewer, 480, 520);
            viewer.LoadCommand.Execute(null);
            await StaRunner.WaitUntilAsync(() => viewer.State == MethodListingState.Ready);
            await host.SettleAsync();
            var list = host.Find<ListBox>("Original IL instructions");

            list.SelectedItems.Add(viewer.Rows[11]);
            list.SelectedItems.Add(viewer.Rows[1]);
            ApplicationCommands.Copy.Execute(null, list);

            // In list order, tab separated, the index first; an instruction without an operand has no trailing tab.
            static string Line(ListedInstructionRow row) => $"{row.Index}\t{row.OffsetText}\t{row.OpCode}\t{row.Operand}".TrimEnd('\t');
            Assert.Equal(string.Join(Environment.NewLine, Line(viewer.Rows[1]), Line(viewer.Rows[11])), copied);
            Assert.StartsWith("1\tIL_", copied, StringComparison.Ordinal);
            Assert.Contains(Environment.NewLine + "11\tIL_", copied, StringComparison.Ordinal);
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ the deprecation controls

    [Fact]
    public void The_deprecation_section_is_for_Simple_hooks_only()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            Assert.True(IsShown(rig.Find<CheckBox>("Deprecated")));
            Assert.True(IsShown(rig.Find<TextBox>("Replacement hook")));
            Assert.True(IsShown(rig.Find<DatePicker>("Removal date")));
            Assert.Contains("DEPRECATION", Texts(rig.Window));

            _ = await OpenAsync<ModifyHookEditorViewModel>(rig, _init);
            Assert.DoesNotContain(WindowHelpers.Descendants<CheckBox>(rig.Window), static box => AutomationProperties.GetName(box) == "Deprecated");
            Assert.DoesNotContain("DEPRECATION", Texts(rig.Window));

            _ = await OpenAsync<InitOxideHookViewModel>(rig, _initOxide);
            Assert.DoesNotContain(WindowHelpers.Descendants<CheckBox>(rig.Window), static box => AutomationProperties.GetName(box) == "Deprecated");
            Assert.DoesNotContain("DEPRECATION", Texts(rig.Window));
        });
    }

    [Fact]
    public void The_replacement_and_the_date_are_enabled_only_while_the_hook_is_deprecated_and_every_edit_is_one_undo_step()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(clock: new FixedClock(LauncherRig.Now));
            var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            var tick = rig.Find<CheckBox>("Deprecated");
            var replacement = rig.Find<TextBox>("Replacement hook");
            var date = rig.Find<DatePicker>("Removal date");

            // Where an argument counts instructions, the number is not the one of the IL panel: the field says so.
            Assert.Contains("rN counts from 1", (string)rig.Find<TextBlock>("Argument string hint").ToolTip, StringComparison.Ordinal);

            // Not deprecated: the switch is off, the boxes are disabled.
            Assert.False(tick.IsChecked);
            Assert.False(replacement.IsEnabled);
            Assert.False(date.IsEnabled);
            Assert.Null(HookOf(rig, _hurt).Deprecation);

            // Ticking applies at once: an empty replacement and a date 60 days ahead, and the boxes are enabled.
            tick.IsChecked = true;
            await rig.SettleAsync();
            Assert.True(replacement.IsEnabled);
            Assert.True(date.IsEnabled);
            var notice = HookOf(rig, _hurt).Deprecation;
            Assert.NotNull(notice);
            Assert.Equal(string.Empty, notice.ReplacementHook);
            Assert.Equal(new DateTime(2027, 2, 19), notice.RemovalDate.Date);
            Assert.Equal(notice.RemovalDate.Date, date.SelectedDate);
            Assert.True(IsShown(rig.Find<TextBlock>("Replacement hook hint")));

            // The replacement applies on Enter, trimmed; the hint goes.
            replacement.Text = "  OnPlayerHurtV2 ";
            Assert.True(KeyInput.Press(replacement, Key.Enter));
            await rig.SettleAsync();
            Assert.Equal("OnPlayerHurtV2", HookOf(rig, _hurt).Deprecation!.ReplacementHook);
            Assert.False(IsShown(rig.Find<TextBlock>("Replacement hook hint")));

            // A day picked or typed (and taken by the picker) applies at once.
            date.SelectedDate = new DateTime(2031, 12, 24);
            await rig.SettleAsync();
            Assert.Equal(new DateTime(2031, 12, 24), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);

            // Three edits, three undo steps; the last two restore what was typed.
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.Equal(notice.RemovalDate.Date, date.SelectedDate);
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.Equal(string.Empty, replacement.Text);
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.False(tick.IsChecked);
            Assert.False(replacement.IsEnabled);
            Assert.Null(HookOf(rig, _hurt).Deprecation);
            Assert.False(rig.Session.CanUndo);

            // Unticking again removes the notice, and nothing else changes.
            tick.IsChecked = true;
            await rig.SettleAsync();
            tick.IsChecked = false;
            await rig.SettleAsync();
            Assert.Null(HookOf(rig, _hurt).Deprecation);
            Assert.False(replacement.IsEnabled);
            Assert.False(editor.HasPendingEdits);
        });
    }

    [Fact]
    public void A_date_that_is_not_a_date_shows_in_red_with_its_message_and_does_not_reach_the_project()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            await rig.SettleAsync();
            var date = rig.Find<DatePicker>("Removal date");
            var frame = Assert.IsType<Border>(VisualTreeHelper.GetParent(date) is Border ? VisualTreeHelper.GetParent(date) : null);
            var danger = BrushColor(rig.Window, "Brush.Danger");
            Assert.NotEqual(danger, ((SolidColorBrush)frame.BorderBrush).Color);
            var before = rig.Session.Project;

            // Typed into the picker's box and taken by it: not a date, so it reaches the editor as text.
            date.Text = "2031-02-30";
            await rig.SettleAsync();

            Assert.True(editor.HasErrors);
            Assert.Equal(danger, ((SolidColorBrush)frame.BorderBrush).Color);
            Assert.Contains(Texts(rig.Window), static text => text.StartsWith("Removal date:", StringComparison.Ordinal) && text.Contains("yyyy-MM-dd", StringComparison.Ordinal));
            Assert.Same(before, rig.Session.Project);
            Assert.Equal("2031-02-30", editor.RemovalDateText);

            date.SelectedDate = new DateTime(2031, 2, 28);
            await rig.SettleAsync();
            Assert.False(editor.HasErrors);
            Assert.NotEqual(danger, ((SolidColorBrush)frame.BorderBrush).Color);
            Assert.Equal(new DateTime(2031, 2, 28), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);
        });
    }

    private static TextBox BoxOf(DatePicker picker) => WindowHelpers.Descendants<TextBox>(picker).Single();

    private static async Task<(EditorRig Rig, SimpleHookEditorViewModel Editor, DatePicker Date)> DeprecatedAsync()
    {
        var rig = await EditorRig.ShowAsync(clock: new FixedClock(LauncherRig.Now));
        var editor = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
        rig.Find<CheckBox>("Deprecated").IsChecked = true;
        await rig.SettleAsync();

        return (rig, editor, rig.Find<DatePicker>("Removal date"));
    }

    [Fact]
    public void The_date_picker_shows_and_reads_dates_in_the_regional_settings_on_both_commit_paths()
    {
        StaRunner.RunAsync(async () =>
        {
            var german = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            System.Globalization.CultureInfo.CurrentCulture = german;
            var (rig, _, date) = await DeprecatedAsync();
            using (rig)
            {
                // The picker follows the regional settings (WPF would use en-US): the default day 2027-02-19 is shown day first.
                Assert.Equal("de-DE", date.Language.IetfLanguageTag, ignoreCase: true);
                Assert.Equal("19.02.2027", BoxOf(date).Text);

                // Typed in that format and taken when the box loses the focus: 3 April.
                var box = BoxOf(date);
                Assert.True(box.Focus());
                box.Text = "03.04.2027";
                Assert.True(rig.Find<TextBox>("Replacement hook").Focus());
                await rig.SettleAsync();
                Assert.Equal(new DateTime(2027, 4, 3), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);

                // Typed in that format and taken by Ctrl+S while the box still has the focus: the same reading, 4 May.
                Assert.True(box.Focus());
                box.Text = "04.05.2027";
                Assert.True(KeyInput.Press(box, Key.S, control: true));
                await rig.SettleAsync();
                Assert.Equal(new DateTime(2027, 5, 4), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);
            }
        });
    }

    [Fact]
    public void A_date_typed_into_the_box_is_applied_by_Ctrl_S_before_the_box_loses_the_focus()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, date) = await DeprecatedAsync();
            using (rig)
            {
                date.Language = System.Windows.Markup.XmlLanguage.GetLanguage("en-US");
                var box = BoxOf(date);
                Assert.True(box.Focus());
                box.Text = "12/24/2031";
                Assert.Equal(new DateTime(2027, 2, 19), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);

                Assert.True(KeyInput.Press(box, Key.S, control: true));
                await rig.SettleAsync();

                Assert.Equal(new DateTime(2031, 12, 24), HookOf(rig, _hurt).Deprecation!.RemovalDate.Date);
                Assert.False(editor.HasErrors);
            }
        });
    }

    [Fact]
    public void Junk_typed_into_the_date_box_and_saved_with_Ctrl_S_shows_the_error_and_applies_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, date) = await DeprecatedAsync();
            using (rig)
            {
                var before = rig.Session.Project;
                var box = BoxOf(date);
                Assert.True(box.Focus());
                box.Text = "banana";

                _ = KeyInput.Press(box, Key.S, control: true);
                await rig.SettleAsync();

                Assert.True(editor.HasErrors);
                Assert.Equal("banana", editor.RemovalDateText);
                Assert.Contains(Texts(rig.Window), static text => text.StartsWith("Removal date:", StringComparison.Ordinal));
                Assert.Same(before, rig.Session.Project);
            }
        });
    }

    [Fact]
    public void The_box_shows_the_date_again_when_the_editor_loads_the_date_it_already_had()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, editor, date) = await DeprecatedAsync();
            using (rig)
            {
                var shown = BoxOf(date).Text;
                var tick = rig.Find<CheckBox>("Deprecated");

                // Junk in the box, then the switch off and on again: the editor starts from the same default day, which the picker already has, and the box must not keep the junk.
                date.Text = "banana";
                await rig.SettleAsync();
                Assert.True(editor.HasErrors);
                Assert.Equal("banana", BoxOf(date).Text);
                tick.IsChecked = false;
                await rig.SettleAsync();
                tick.IsChecked = true;
                await rig.SettleAsync();
                Assert.False(editor.HasErrors);
                Assert.Equal(shown, BoxOf(date).Text);

                // The same after an undo: junk, then the undo of the tick brings back the saved day through a reload.
                Assert.True(rig.Session.Undo());
                await rig.SettleAsync();
                Assert.True(rig.Session.Redo());
                await rig.SettleAsync();
                date.Text = "banana";
                await rig.SettleAsync();
                Assert.Equal("banana", BoxOf(date).Text);
                Assert.True(rig.Session.Undo());
                await rig.SettleAsync();
                Assert.True(rig.Session.Redo());
                await rig.SettleAsync();
                Assert.False(editor.HasErrors);
                Assert.Equal(shown, BoxOf(date).Text);
            }
        });
    }

    [Fact]
    public void The_deprecation_controls_use_the_theme_and_not_the_light_default_and_are_read_only_in_a_read_only_layer()
    {
        StaRunner.RunAsync(async () =>
        {
            using (var rig = await EditorRig.ShowAsync())
            {
                _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);

                // No style of their own that would replace the theme's: the very style and template of their plain counterparts of the same window.
                var plainCheck = rig.Find<CheckBox>("Disabled");
                var check = rig.Find<CheckBox>("Deprecated");
                Assert.Equal(DependencyProperty.UnsetValue, check.ReadLocalValue(FrameworkElement.StyleProperty));
                Assert.NotNull(check.Template);
                Assert.Same(plainCheck.Style, check.Style);
                Assert.Same(plainCheck.Template, check.Template);
                var plainBox = rig.Find<TextBox>("Hook name");
                var replacement = rig.Find<TextBox>("Replacement hook");
                Assert.Equal(DependencyProperty.UnsetValue, replacement.ReadLocalValue(FrameworkElement.StyleProperty));
                Assert.Same(plainBox.Style, replacement.Style);
                Assert.Same(plainBox.Template, replacement.Template);
                Assert.StartsWith("Consolas", replacement.FontFamily.Source, StringComparison.Ordinal);

                // The date picker is the theme's (Fluent's) own, and so is the calendar of its drop-down: no style of ours, no light default.
                var picker = rig.Find<DatePicker>("Removal date");
                Assert.Equal(DependencyProperty.UnsetValue, picker.ReadLocalValue(FrameworkElement.StyleProperty));
                Assert.Same(rig.Window.FindResource(typeof(DatePicker)), picker.Style);
                Assert.NotNull(picker.Template);
                rig.Find<CheckBox>("Deprecated").IsChecked = true;
                await rig.SettleAsync();
                picker.IsDropDownOpen = true;
                await rig.SettleAsync();
                var popup = WindowHelpers.Descendants<System.Windows.Controls.Primitives.Popup>(picker).Single();
                var calendar = Assert.IsType<Calendar>(popup.Child);
                Assert.NotNull(calendar.Style.BasedOn);
                calendar.UpdateLayout();
                var shot = new System.Windows.Media.Imaging.RenderTargetBitmap((int)calendar.ActualWidth, (int)calendar.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                shot.Render(calendar);
                var pixel = new byte[4];
                shot.CopyPixels(new Int32Rect(6, 6, 1, 1), pixel, 4, 0);
                Assert.True(pixel[0] + pixel[1] + pixel[2] < 3 * 64, $"The calendar of the drop-down is light: BGR {pixel[0]},{pixel[1]},{pixel[2]}.");
                picker.IsDropDownOpen = false;

                Assert.Same(rig.Window.FindResource("Style.Text.CardTitle"), NamedBlockByText(rig.Window, "DEPRECATION").Style);
            }

            using var readOnly = await EditorRig.ShowAsync(EditorProjects.ReadOnlyCorpus);
            _ = await OpenAsync<SimpleHookEditorViewModel>(readOnly, _hurt);
            Assert.False(readOnly.Find<CheckBox>("Deprecated").IsEnabled);
            Assert.True(readOnly.Find<TextBox>("Replacement hook").IsReadOnly);
            Assert.False(readOnly.Find<DatePicker>("Removal date").IsEnabled);
        });
    }

    private static TextBlock NamedBlockByText(DependencyObject root, string text) => WindowHelpers.Descendants<TextBlock>(root).First(block => block.Text == text && block.IsVisible);

    // ------------------------------------------------------------------------------------------------------------------------ the mark in the hook list

    [Fact]
    public void A_deprecated_hook_has_a_mark_in_the_hook_list_that_follows_the_edits()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            static IEnumerable<Border> Marks(EditorRig rig) =>
                WindowHelpers.Descendants<Border>(rig.Window).Where(static border => AutomationProperties.GetName(border) == "Deprecated" && border.IsVisible);

            Assert.Empty(Marks(rig));
            Assert.DoesNotContain("deprecated", Texts(rig.Window));

            _ = await OpenAsync<SimpleHookEditorViewModel>(rig, _hurt);
            rig.Find<CheckBox>("Deprecated").IsChecked = true;
            await rig.SettleAsync();

            var mark = Assert.Single(Marks(rig));
            Assert.Contains("deprecated", Texts(mark));
            Assert.Equal(BrushColor(rig.Window, "Brush.Warning"), ((SolidColorBrush)mark.BorderBrush).Color);
            Assert.Contains("CallDeprecatedHook", Assert.IsType<string>(mark.ToolTip), StringComparison.Ordinal);

            // It is in the row of that hook only, and an undo takes it away again.
            var row = WindowHelpers.Descendants<ListBoxItem>(rig.Window).Single(item => item.DataContext is HookListItemViewModel { Name: _hurt });
            Assert.Contains(mark, WindowHelpers.Descendants<Border>(row));
            Assert.True(rig.Session.Undo());
            await rig.SettleAsync();
            Assert.Empty(Marks(rig));
        });
    }
}
