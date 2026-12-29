using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Desktop.Models;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.ViewModels;
using Oxide.Patcher.Desktop.Views.Dialogs;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Patch, Verify and Generate docs in the editor's menu, their shortcuts and texts, and the status bar while docs are generated.
/// </summary>
public class PatchMenuTests
{
    private const string _tip = "Patch the game: write the patched assemblies into the game folder (F5). Originals are kept as *_Original.dll.";
    private const string _verifyTip = "Runs everything, checks the result and writes nothing (F7)";

    private static ListBox HookList(EditorRig rig) => rig.Find<ListBox>("Hook list");

    private static List<MenuItem> MenuItems(EditorRig rig) => rig.Find<MenuItem>("Main menu").Items.OfType<MenuItem>().ToList();

    private static MenuItem MenuItemNamed(EditorRig rig, string name) => MenuItems(rig).Single(item => AutomationProperties.GetName(item) == name);

    private static void Invoke(MenuItem item) => ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();

    [Fact]
    public void F5_patches_and_F7_verifies_and_the_menu_has_both()
    {
        StaRunner.RunAsync(async () =>
        {
            var docs = new FakeDocsRunner();
            using var folder = new TempDirectory();
            using var rig = await EditorRig.ShowAsync(docsRunner: docs, picker: new SavePathPicker(folder.Combine("docs.json")));
            var list = HookList(rig);

            Assert.True(KeyInput.Press(list, Key.F5));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1);
            await rig.SettleAsync();
            Assert.Equal(PatchWriteMode.InPlace, rig.Runner.Requests[0].WriteMode);
            Assert.True(KeyInput.Press(list, Key.F7));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 2);
            await rig.SettleAsync();
            Assert.Equal(PatchWriteMode.DryRun, rig.Runner.Requests[1].WriteMode);

            // Ctrl+F5 is no shortcut any more.
            _ = KeyInput.Press(list, Key.F5, control: true);
            await rig.SettleAsync();
            Assert.Equal(2, rig.Runner.Requests.Count);

            // F7 takes the text that is typed and not committed yet, like F5.
            await rig.OpenSettingsAsync();
            var name = rig.Find<TextBox>("Project name");
            name.Text = "Typed before the verify run";
            Assert.True(KeyInput.Press(name, Key.F7));
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 3);
            Assert.Equal("Typed before the verify run", rig.Runner.Requests[2].Project.Project.Name);
            Assert.Equal("Typed before the verify run", rig.Session.Project.Name);

            var menu = rig.Find<MenuItem>("Main menu");
            menu.IsSubmenuOpen = true;
            await rig.SettleAsync();
            var patch = MenuItemNamed(rig, "Patch");
            var verify = MenuItemNamed(rig, "Verify");
            var generate = MenuItemNamed(rig, "Generate docs");
            Assert.Equal(["_Patch", "_Verify (writes nothing)", "_Generate docs…"], new[] { patch, verify, generate }.Select(static item => (string)item.Header));
            Assert.DoesNotContain("Dry run", MenuItems(rig).Select(static item => AutomationProperties.GetName(item)));

            // Each letter is one item's in the open menu.
            var keys = MenuItems(rig).Select(static item => (string)item.Header).Where(static header => header.Contains('_')).Select(static header => char.ToUpperInvariant(header[header.IndexOf('_') + 1])).ToList();
            Assert.Equal(keys.Distinct(), keys);
            Assert.Same(rig.ViewModel.PatchRun.RunCommand, patch.Command);
            Assert.Same(rig.ViewModel.PatchRun.VerifyCommand, verify.Command);
            Assert.Same(rig.ViewModel.GenerateDocsCommand, generate.Command);
            Assert.Equal("F5", patch.InputGestureText);
            Assert.Equal("F7", verify.InputGestureText);
            Assert.Equal(string.Empty, generate.InputGestureText);
            Assert.True(patch.IsEnabled && verify.IsEnabled && generate.IsEnabled);

            var runs = rig.Runner.Requests.Count;
            Invoke(verify);
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == runs + 1);
            await rig.SettleAsync();
            Invoke(generate);
            await StaRunner.WaitUntilAsync(() => docs.Requests.Count == 1);
            await rig.SettleAsync();
            Assert.Equal(folder.Combine("docs.json"), docs.Requests[0].OutputPath);
            Assert.Contains("Wrote docs.json: 5 hooks, none with errors", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void Patch_and_Verify_are_disabled_with_the_reason_while_the_run_is_not_possible()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(withOxideCore: false);
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = true;
            await rig.SettleAsync();
            var patch = MenuItemNamed(rig, "Patch");
            Assert.False(patch.IsEnabled);
            Assert.False(MenuItemNamed(rig, "Verify").IsEnabled);
            var generate = MenuItemNamed(rig, "Generate docs");
            Assert.False(generate.IsEnabled);
            var button = rig.Find<Button>("Verify");
            Assert.False(button.IsEnabled);
            foreach (var element in new FrameworkElement[] { patch, MenuItemNamed(rig, "Verify"), generate, button })
            {
                Assert.Equal(rig.ViewModel.PatchRun.DisabledReason, element.ToolTip);
                Assert.True(ToolTipService.GetShowOnDisabled(element));
            }

            _ = KeyInput.Press(HookList(rig), Key.F7);
            await rig.SettleAsync();
            Assert.Empty(rig.Runner.Requests);
        });
    }

    [Fact]
    public void The_access_keys_of_the_menu_act_only_while_the_menu_is_open()
    {
        StaRunner.RunAsync(async () =>
        {
            var docs = new FakeDocsRunner();
            using var folder = new TempDirectory();
            var picker = new SavePathPicker(folder.Combine("docs.json"));
            using var rig = await EditorRig.ShowAsync(docsRunner: docs, picker: picker);

            var button = rig.Find<Button>("Patch");
            foreach (var letter in new[] { "p", "v", "g" })
            {
                TextInput.Type(button, letter);
            }

            await rig.SettleAsync();
            Assert.Empty(rig.Runner.Requests);
            Assert.Empty(docs.Requests);

            // The same letter, typed in the open menu, does act: what is typed above reaches the access keys.
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = true;
            await rig.SettleAsync();
            TextInput.Type(MenuItemNamed(rig, "Save as"), "v");
            await StaRunner.WaitUntilAsync(() => rig.Runner.Requests.Count == 1);
            await rig.SettleAsync();
            Assert.Equal(PatchWriteMode.DryRun, rig.Runner.Requests[0].WriteMode);
        });
    }

    [Fact]
    public void The_Patch_tooltip_no_longer_says_in_memory()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var button = rig.Find<Button>("Patch");
            Assert.Equal(_tip, button.ToolTip);
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = true;
            await rig.SettleAsync();
            Assert.Equal(_tip, MenuItemNamed(rig, "Patch").ToolTip);
            Assert.Equal(_verifyTip, MenuItemNamed(rig, "Verify").ToolTip);
        });
    }

    [Fact]
    public void While_docs_are_generated_the_status_bar_shows_the_stage_and_a_Cancel_button()
    {
        StaRunner.RunAsync(async () =>
        {
            using var folder = new TempDirectory();
            var docs = new FakeDocsRunner();
            IProgress<PatchProgress>? report = null;
            var gate = new TaskCompletionSource<DocsRunResult>();
            docs.OnRun = (_, progress, ct) =>
            {
                report = progress;

                return gate.Task.WaitAsync(ct);
            };
            using var rig = await EditorRig.ShowAsync(docsRunner: docs, picker: new SavePathPicker(folder.Combine("docs.json")));
            var cancel = rig.Find<Button>("Cancel generating docs");
            Assert.False(cancel.IsVisible);
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            var patchStatus = (TextBlock)rig.Window.FindName("PatchStatus");
            Assert.True(patchStatus.IsVisible);
            rig.Runner.Requests.Clear();
            rig.Window.Width = rig.Window.MinWidth;

            var run = rig.ViewModel.GenerateDocsCommand.ExecuteAsync(null);
            await StaRunner.WaitUntilAsync(() => report is not null);
            report!.Report(new PatchProgress("Writing", 12, 54));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.DocsStage.Contains("12", StringComparison.Ordinal));
            await rig.SettleAsync();
            Assert.Contains("Generating docs... (12/54)", WindowHelpers.VisibleTexts(rig.Window));
            Assert.True(cancel.IsVisible && cancel.IsEnabled);
            Assert.True(rig.Find<ProgressBar>("Working").IsVisible);
            Assert.Same(rig.ViewModel.CancelDocsCommand, cancel.Command);
            Assert.False(rig.ViewModel.GenerateDocsCommand.CanExecute(null));

            // A patch is refused while the docs are generated, and the status bar says so.
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.Empty(rig.Runner.Requests);
            Assert.Contains("Docs are being generated.", WindowHelpers.VisibleTexts(rig.Window));

            // In the narrowest window the refusal is read whole: the last patch's status gives way while the docs run.
            Assert.False(patchStatus.IsVisible);
            var error = (TextBlock)rig.Window.FindName("StatusError");
            var whole = new TextBlock { Text = error.Text, FontFamily = error.FontFamily, FontSize = error.FontSize };
            whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(error.ActualWidth >= whole.DesiredSize.Width - 0.5, $"{error.ActualWidth} of {whole.DesiredSize.Width}");

            WindowHelpers.Click(cancel);
            await run;
            await rig.SettleAsync();
            Assert.False(cancel.IsVisible);
            Assert.False(rig.Find<ProgressBar>("Working").IsVisible);
            Assert.DoesNotContain(WindowHelpers.VisibleTexts(rig.Window), static text => text.StartsWith("Generating docs", StringComparison.Ordinal));
            Assert.Contains("Docs generation was cancelled.", WindowHelpers.VisibleTexts(rig.Window));
            Assert.True(patchStatus.IsVisible);

            // A notice on its own sits right before what follows it: the gap between error and notice is not left over.
            var notice = (TextBlock)rig.Window.FindName("StatusNotice");
            Assert.Equal(12, patchStatus.TransformToAncestor(rig.Window).Transform(new Point()).X - notice.TransformToAncestor(rig.Window).Transform(new Point(notice.ActualWidth, 0)).X, 0.5);
        });
    }

    [Fact]
    public void A_docs_error_is_shown_in_the_status_bar_in_full_in_its_tooltip_and_cut_with_an_ellipsis()
    {
        StaRunner.RunAsync(async () =>
        {
            using var folder = new TempDirectory();
            var message = "Access to the path is denied: " + new string('p', 400) + @"\docs.json.";
            var docs = new FakeDocsRunner { OnRun = (_, _, _) => throw new UnauthorizedAccessException(message) };
            using var rig = await EditorRig.ShowAsync(docsRunner: docs, picker: new SavePathPicker(folder.Combine("docs.json")));
            rig.Window.Width = rig.Window.MinWidth;

            await rig.ViewModel.GenerateDocsCommand.ExecuteAsync(null);
            await rig.SettleAsync();

            var error = (TextBlock)rig.Window.FindName("StatusError");
            Assert.True(error.IsVisible);
            Assert.Equal(message, error.Text);
            Assert.Equal(TextTrimming.CharacterEllipsis, error.TextTrimming);
            Assert.True(error.ActualWidth < rig.Window.ActualWidth, $"The message is {error.ActualWidth} wide: it is not cut.");
            Assert.NotNull(error.ToolTip);
        });
    }

    [Fact]
    public void The_confirmation_shows_a_long_folder_path_without_clipping()
    {
        StaRunner.RunAsync(async () =>
        {
            var folder = @"D:\Games\SteamLibrary\steamapps\common\" + string.Join('\\', Enumerable.Repeat("a_very_long_folder_name_without_any_space", 5)) + @"\Managed";
            var message = $"Write the patched assemblies into {folder}? The original files are kept as *_Original.dll next to them.";
            var dialog = new MessageDialog(new MessageDialogViewModel("Patch the game", message, [new DialogChoice("Patch", IsDefault: true), new DialogChoice("Cancel", IsCancel: true)]));
            WindowHelpers.ApplyTheme(dialog);
            dialog.Show();
            try
            {
                await LauncherRig.SettleAsync(dialog);
                var block = WindowHelpers.Descendants<TextBlock>(dialog).Single(text => text.Text == message);
                Assert.True(block.ActualWidth <= dialog.ActualWidth, $"{block.ActualWidth} of {dialog.ActualWidth}");
                Assert.True(block.ActualHeight < block.MaxHeight, "The message is cut at its largest height.");
                Assert.True(block.ActualHeight > block.FontSize * 4, "The path is not wrapped.");

                // Everything the text needs is what it got.
                var needed = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontFamily = block.FontFamily, FontSize = block.FontSize };
                needed.Measure(new Size(block.ActualWidth, double.PositiveInfinity));
                Assert.True(block.ActualHeight >= needed.DesiredSize.Height - 1, $"{block.ActualHeight} of {needed.DesiredSize.Height}");
                Assert.True(WindowHelpers.ButtonLabelled(dialog, "Patch").IsVisible);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void The_new_menu_items_and_the_docs_cancel_button_are_themed_not_Aero2()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Find<MenuItem>("Main menu").IsSubmenuOpen = true;
            await rig.SettleAsync();
            var save = MenuItemNamed(rig, "Save");
            foreach (var name in new[] { "Patch", "Verify", "Generate docs" })
            {
                var item = MenuItemNamed(rig, name);
                Assert.Same(save.Template, item.Template);
                Assert.Same(save.Style, item.Style);
            }

            var cancel = rig.Find<Button>("Cancel generating docs");
            Assert.Same(rig.Window.FindResource("Style.Button.Ghost"), cancel.Style);
        });
    }
}
