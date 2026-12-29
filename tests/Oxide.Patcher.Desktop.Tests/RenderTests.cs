using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Renders the windows to PNG files (in a temporary folder, never in the repository, and never a capture of the screen: WPF draws the window into a bitmap of its own) so that the
/// look can be checked by eye; the test only asserts that something was drawn. The paths are written to the test output.
/// </summary>
public class RenderTests
{
    private static readonly string _folder = Path.Combine(Path.GetTempPath(), "oxide-patcher-render");

    private static void Theme(Window window) => WindowHelpers.ApplyTheme(window);

    private static string Render(Window window, string name)
    {
        window.Show();
        window.UpdateLayout();

        // Lets bindings, templates and the Loaded handlers (the launcher loads its list) run before the picture is taken.
        window.Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();

        // The client area (the window's own visual child), without the title bar and borders that Windows draws.
        var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var width = (int)Math.Ceiling(root.ActualWidth);
        var height = (int)Math.Ceiling(root.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);

        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        var colours = new HashSet<int>();
        for (var i = 0; i < pixels.Length; i += 4)
        {
            colours.Add(BitConverter.ToInt32(pixels, i));
        }

        Assert.True(width > 100 && height > 100, $"The window is only {width}x{height}.");
        Assert.True(colours.Count > 8, $"The {name} window drew {colours.Count} different colours: it looks blank.");

        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, name + ".png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path))
        {
            encoder.Save(stream);
        }

        // A bitmap holds unmanaged memory until it is finalised. Several large ones left for later can end the test process when the STA thread exits, so they are finalised now.
        GC.Collect();
        GC.WaitForPendingFinalizers();

        TestContext.Current.TestOutputHelper?.WriteLine("Rendered " + name + ": " + path);

        return path;
    }

    [Fact]
    public void The_launcher_renders_its_cards_with_a_fixed_clock_and_size()
    {
        StaRunner.RunAsync(async () =>
        {
            // Fixed data and a fixed clock: the picture changes only when the view does. The folders of the first three exist (the Windows folder), the fourth does not.
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            using var rig = await LauncherRig.ShowAsync(
                LauncherRig.Recent(Path.Combine(windows, "rust-oxide.opproj"), "Rust (Oxide)", 3 * 60, 867),
                LauncherRig.Recent(Path.Combine(windows, "the-forest.opproj"), "The Forest", 3 * 24 * 60, 31),
                LauncherRig.Recent(Path.Combine(windows, "7dtd.opproj"), "7 Days to Die", 2, null),
                LauncherRig.Recent(@"Z:\Hooks\hurtworld\hurtworld.opproj", "Hurtworld", 40 * 24 * 60, 27));
            rig.Window.Width = 1100;
            rig.Window.Height = 680;
            await LauncherRig.SettleAsync(rig.Window);

            var png = Render(rig.Window, "launcher-cards");

            Assert.True(new FileInfo(png).Length > 5000);
            Assert.Equal(4, WindowHelpers.Descendants<Oxide.Patcher.Desktop.Views.Projects.ProjectCardView>(rig.Window).Count());
        });
    }

    [Fact]
    public void The_launcher_and_the_editor_render_to_a_bitmap_that_is_not_blank()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);

            // A recent project, so that the launcher has a row to draw.
            var path = await TestApp.WriteProjectAsync(temp.Combine("p"), "Rust (Oxide)");
            await services.GetRequiredService<IRecentProjectsStore>().AddAsync(new RecentProject(path, "Rust (Oxide)", DateTimeOffset.UtcNow.AddHours(-3), 867), CancellationToken.None);

            var launcher = services.GetRequiredService<LauncherWindow>();
            Theme(launcher);
            var launcherPng = Render(launcher, "launcher");
            Assert.True(new FileInfo(launcherPng).Length > 1000);
            launcher.Close();

            var session = await TestApp.OpenSessionAsync(temp.Combine("q"), "Rust (Oxide)");
            using var editorViewModel = services.GetRequiredService<Oxide.Patcher.App.ViewModels.Shell.IEditorViewModelFactory>().Create(session);
            var editor = new EditorWindow(editorViewModel);
            Theme(editor);
            var editorPng = Render(editor, "editor");
            Assert.True(new FileInfo(editorPng).Length > 1000);
            editor.CloseWithoutAsking();
        });
    }

    [Fact]
    public void The_hook_list_renders_a_collapsed_file_and_an_expanded_one_with_a_collapsed_category()
    {
        StaRunner.RunAsync(async () =>
        {
            // The categorised project: the second file collapsed, the first one open with its Server category collapsed and a hook selected in Player.
            using var rig = await EditorRig.ShowAsync(EditorProjects.Categorised);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            var list = rig.ViewModel.HookList;
            list.Groups.Toggle(EditorProjects.Other);
            list.Groups.Toggle(HookGroupState.CategoryKey(EditorProjects.Main, "Server"));
            list.SelectedItem = list.Items.Single(row => row.Name == "OnPlayerHurt");
            list.SetFailedHooks(new HashSet<HookId> { list.Items.Single(row => row.Name == "OnPlayerKilled").Id });
            await rig.SettleAsync();

            var png = Render(rig.Window, "editor-hooklist-collapsible");
            Assert.True(new FileInfo(png).Length > 5000);
            Assert.False(list.Groups.IsCollapsed(EditorProjects.Main));
            Assert.True(list.Groups.IsCollapsed(EditorProjects.Other));
        });
    }

    [Fact]
    public void The_editor_shell_renders_the_corpus_project_with_a_fixed_size()
    {
        StaRunner.RunAsync(async () =>
        {
            // The project of the editor tests: a hook of every kind, a disabled one, two assemblies. Fixed data and a fixed size: the picture changes only when the view does.
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1280;
            rig.Window.Height = 800;

            // Two tabs open, one dirty edit, a failed hook from a run: the states the shell has.
            var list = rig.ViewModel.HookList;
            rig.ViewModel.OpenHookCommand.Execute(list.Items.Single(row => row.Name == "OnPlayerHurt").Id);
            rig.ViewModel.OpenHookCommand.Execute(list.Items.Single(row => row.Name == "OnPlayerInit").Id);
            list.SelectedItem = list.Items.Single(row => row.Name == "OnPlayerInit");
            var hurt = list.Items.Single(row => row.Name == "OnPlayerHurt").Id;
            rig.Runner.Result = new PatchRunResult(new PatchReport([new HookResult(hurt, "OnPlayerHurt", HookOutcome.Failed, "The injection point is not in the method.", EditorProjects.Main)], []), TimeSpan.FromMilliseconds(40));
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            list.SetFailedHooks(new HashSet<HookId> { hurt });
            Assert.True(rig.ViewModel.ApplyEdit("Rename", project => project with { Name = "Rust (Oxide) " }));
            await rig.SettleAsync();

            var png = Render(rig.Window, "editor-shell");
            Assert.True(new FileInfo(png).Length > 5000);
            Assert.Equal(2, rig.ViewModel.Tabs.Count);

            // The settings page, with the Oxide.Core placeholder and an error on the game folder.
            await rig.OpenSettingsAsync();
            rig.ViewModel.Settings.GameFolder = Path.Combine(rig.Temp.Path, "no-such-folder");
            rig.ViewModel.Settings.Commit();
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "editor-settings")).Length > 5000);
        });
    }

    [Fact]
    public void The_editor_shell_renders_with_the_patch_drawer_open_done_and_running()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));

            // Done: two hooks not applied (one with a long ILVerify reason that wraps and is cut), three diagnostics.
            rig.Runner.Result = PatchRunDrawerTests.TwoFailuresAndThreeDiagnostics(rig);
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            var done = Render(rig.Window, "editor-drawer-done");
            Assert.True(new FileInfo(done).Length > 5000);
            Assert.Equal(2, rig.ViewModel.PatchRun.FailedHooks.Count);

            // A method one hook breaks: the problems of a verify run, and what ILVerify found.
            rig.Runner.Result = PatchRunDrawerTests.CulpritTakenAndSkipped(rig);
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "editor-drawer-problems")).Length > 5000);
            rig.Find<RadioButton>("ILVerify tab").IsChecked = true;
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "editor-drawer-ilverify")).Length > 5000);
            rig.Find<RadioButton>("Problems tab").IsChecked = true;

            // Running: the progress bar at 12 of 54 hooks.
            IProgress<PatchProgress>? report = null;
            var gate = new TaskCompletionSource<PatchRunResult>();
            rig.Runner.OnRun = (_, progress, ct) =>
            {
                report = progress;

                return gate.Task.WaitAsync(ct);
            };
            var run = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            report!.Report(new PatchProgress("Applying hooks", 12, 54));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.ProgressDone == 12);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "editor-drawer-running")).Length > 5000);

            rig.ViewModel.PatchRun.CancelCommand.Execute(null);
            await run;
        });
    }

    [Fact]
    public void The_hook_editor_tabs_render_for_each_hook_kind_and_the_IL_viewer_with_the_injection_row()
    {
        StaRunner.RunAsync(async () =>
        {
            // Simple: a validation error under the fields, the original IL beside it with the injection row marked.
            using var assemblies = new ListingGameAssemblies(60);
            using (var rig = await EditorRig.ShowAsync(assemblies: assemblies))
            {
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                rig.ViewModel.ApplyEdit("Set the index", project => Oxide.Patcher.App.Editing.HookEdits.UpdateSimple(project, IdOf(rig, "OnPlayerHurt"), hook => hook with { InjectionIndex = 24, IndexBase = IndexBase.Original }));
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
                var simple = (SimpleHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                await StaRunner.WaitUntilAsync(() => simple.OriginalIl!.State == MethodListingState.Ready);
                simple.Description = "Called when a player takes damage.";
                simple.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
                simple.ArgumentString = "this, banana";
                await rig.SettleAsync();
                Assert.True(simple.HasErrors);
                Assert.True(new FileInfo(Render(rig.Window, "editor-simple")).Length > 5000);

                // The IL viewer on its own, the injection row far down a long method: scrolled into view and marked.
            }

            using var longMethod = new ListingGameAssemblies(400);
            using (var rig = await EditorRig.ShowAsync(assemblies: longMethod))
            {
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                rig.ViewModel.ApplyEdit("Set the index", project => Oxide.Patcher.App.Editing.HookEdits.UpdateSimple(project, IdOf(rig, "OnPlayerHurt"), hook => hook with { InjectionIndex = 260, IndexBase = IndexBase.Original }));
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
                var simple = (SimpleHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                await StaRunner.WaitUntilAsync(() => simple.OriginalIl!.State == MethodListingState.Ready);
                await rig.SettleAsync();
                Assert.Equal(260, simple.OriginalIl!.InjectionIndex);
                Assert.True(new FileInfo(Render(rig.Window, "editor-il-injection")).Length > 5000);
            }

            // Modify: rows, an error-free list with a branch, and the warning banner after an edit.
            using (var rig = await EditorRig.ShowAsync(EditorProjects.BranchingMethod, assemblies: assemblies))
            {
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerInit"));
                var modify = (ModifyHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                await StaRunner.WaitUntilAsync(() => modify.OriginalIl!.State == MethodListingState.Ready);
                modify.AddBelowCommand.Execute(modify.Instructions[1]);
                modify.Instructions[3].OpCode = "ldstr";
                modify.Instructions[3].OpType = OpType.String;
                modify.Instructions[3].Operand = "Hello from the hook";
                await rig.SettleAsync();
                Assert.NotNull(modify.BranchWarning);
                Assert.True(new FileInfo(Render(rig.Window, "editor-modify")).Length > 5000);
            }

            // Initialize Oxide, without the code of its method.
            using (var rig = await EditorRig.ShowAsync())
            {
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "InitOxide"));
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-initoxide")).Length > 5000);
            }
        });
    }

    [Theory]
    [InlineData("OnPlayerHurt", "editor-simple-code")]
    [InlineData("OnPlayerHurt [patch]", "editor-modify-code")]
    public void The_hook_editors_render_the_code_of_the_method_with_the_injection_line(string hook, string file)
    {
        StaRunner.RunAsync(async () =>
        {
            // A compiled method, really decompiled; the hook goes in front of a statement in its middle, where the code says it goes, and another line is selected.
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, hook));
            var editor = (HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
            var pane = editor.OriginalCode!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            int LineOf(string text) => Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

            var index = pane.OfferForLine(LineOf("_health -= ")).Row;
            Assert.True(index > 0);
            Assert.True(rig.ViewModel.ApplyEdit("Set the index", project => editor is SimpleHookEditorViewModel
                ? Oxide.Patcher.App.Editing.HookEdits.UpdateSimple(project, editor.Id, simple => simple with { InjectionIndex = index.Value })
                : Oxide.Patcher.App.Editing.HookEdits.UpdateModify(project, editor.Id, modify => modify with { InjectionIndex = index.Value })));
            await rig.SettleAsync();
            Assert.Equal(LineOf("_health -= "), pane.InjectionLine);
            pane.SelectLineCommand.Execute(LineOf("_armour = "));
            await rig.SettleAsync();

            Assert.True(new FileInfo(Render(rig.Window, file)).Length > 5000);
        });
    }

    [Fact]
    public void The_Where_card_renders_by_line_and_by_number()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            foreach (var (name, file) in new[] { ("OnPlayerHurt", "where-simple-mockup"), ("OnPlayerHurt [patch]", "where-il-mockup") })
            {
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
                var editor = (HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                var pane = editor.OriginalCode!;
                await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
                await rig.SettleAsync();

                // In the middle of the method: a Simple hook after a line, the IL hook with an instruction removed.
                if (editor is ModifyHookEditorViewModel modify)
                {
                    for (var step = 0; step < 12; step++)
                    {
                        editor.Where.NextCommand.Execute(null);
                    }

                    modify.IncreaseRemovedCommand.Execute(null);
                }
                else
                {
                    int LineOf(string text) => Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;
                    pane.SelectLineCommand.Execute(LineOf("_health -= "));
                    pane.HookAtSelectionCommand.Execute(null);
                    await pane.PickCommand.ExecutionTask!;
                    editor.Where.Side = InsertSide.After;

                    // Another line selected, so the picture shows the button on.
                    pane.SelectLineCommand.Execute(LineOf("_log.Add(reason)"));
                }

                await rig.SettleAsync();
                Assert.Equal(editor is SimpleHookEditorViewModel, editor.Where.ShowsLine);
                Assert.True(new FileInfo(Render(rig.Window, file)).Length > 5000);
            }
        });
    }

    [Fact]
    public void The_IL_viewer_renders_the_index_column_with_its_header()
    {
        StaRunner.RunAsync(async () =>
        {
            // A 60 instruction method, the hook injected before instruction 12 (the target of the branch at instruction 1): the marker, the index column and the header over the columns.
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.ViewModel.ApplyEdit("Set the index", project => Oxide.Patcher.App.Editing.HookEdits.UpdateSimple(project, IdOf(rig, "OnPlayerHurt"), hook => hook with { InjectionIndex = 11, IndexBase = IndexBase.Original }));
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
            var simple = (SimpleHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => simple.OriginalIl!.State == MethodListingState.Ready);
            await rig.SettleAsync();

            Assert.Equal(11, simple.OriginalIl!.InjectionIndex);
            Assert.True(new FileInfo(Render(rig.Window, "editor-il-index")).Length > 5000);
            Assert.Contains("#", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void The_simple_editor_renders_a_deprecated_hook_with_its_replacement_and_date()
    {
        StaRunner.RunAsync(async () =>
        {
            // Ticked, with a replacement name and a date; the hook list marks the hook as deprecated. The editor is scrolled down to the section.
            using var assemblies = new ListingGameAssemblies(60);
            using var rig = await EditorRig.ShowAsync(assemblies: assemblies);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
            var simple = (SimpleHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => simple.OriginalIl!.State == MethodListingState.Ready);
            simple.IsDeprecated = true;
            simple.ReplacementHook = "OnPlayerTakeDamage";
            simple.RemovalDateText = "2027-03-31";
            Assert.True(simple.Commit());
            rig.ViewModel.HookList.SelectedItem = rig.ViewModel.HookList.Items.Single(row => row.Name == "OnPlayerHurt");
            await rig.SettleAsync();
            WindowHelpers.Descendants<ScrollViewer>(WindowHelpers.Descendants<Oxide.Patcher.Desktop.Views.Hooks.SimpleHookEditorView>(rig.Window).Single()).First().ScrollToEnd();
            await rig.SettleAsync();

            Assert.True(new FileInfo(Render(rig.Window, "editor-simple-deprecated")).Length > 5000);

            // The calendar of the date picker's drop-down is a window of its own, which the picture of the editor does not have: it is drawn on its own.
            var picker = WindowHelpers.Descendants<DatePicker>(rig.Window).Single();
            picker.IsDropDownOpen = true;
            await rig.SettleAsync();
            var calendar = (Calendar)WindowHelpers.Descendants<System.Windows.Controls.Primitives.Popup>(picker).Single().Child;
            calendar.UpdateLayout();
            var shot = new RenderTargetBitmap((int)calendar.ActualWidth, (int)calendar.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            shot.Render(calendar);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(shot));
            using (var stream = File.Create(Path.Combine(_folder, "editor-simple-deprecated-calendar.png")))
            {
                encoder.Save(stream);
            }

            picker.IsDropDownOpen = false;
            Assert.True(rig.Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().Single(hook => hook.Name == "OnPlayerHurt").Deprecation is not null);
        });
    }

    [Fact]
    public void The_layer_files_card_renders()
    {
        StaRunner.RunAsync(async () =>
        {
            // Three files: one hook of the first is overridden by the last.
            static SimpleHook Hook(string name) => EditorProjects.Simple(name, EditorProjects.Main, name);
            static Layer LayerOf(string name, params string[] hooks) =>
                new(name, LayerRole.Custom, false, "build-1", [new Manifest(EditorProjects.Main, [.. hooks.Select(Hook)], [], [])]);
            using var rig = await EditorRig.ShowAsync(game => new Project("Rust (Oxide)", game, null,
            [
                LayerOf("rust", [.. Enumerable.Range(0, 11).Select(static i => "OnHook" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))]),
                LayerOf("team", "OnServerSave", "OnServerShutdown"),
                LayerOf("custom", "OnHook0", "OnTurretRetarget", "OnPlayerDeath"),
            ]));
            rig.Window.Width = 1440;
            rig.Window.Height = 900;
            await rig.OpenSettingsAsync();
            Assert.True(new FileInfo(Render(rig.Window, "layer-files")).Length > 5000);

            WindowHelpers.Click(rig.Find<Button>("Apply custom.opj earlier"));
            await rig.SettleAsync();
            WindowHelpers.Click(rig.Find<Button>("Apply custom.opj earlier"));
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "layer-files-reordered")).Length > 5000);

            rig.Window.Width = 640;
            rig.Window.Height = 600;
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "layer-files-narrow")).Length > 5000);
        });
    }

    [Fact]
    public void The_locked_layer_files_card_renders()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.Layered, beforeOpen: static project => File.Delete(Path.Combine(Path.GetDirectoryName(project)!, "custom.opj")));
            rig.Window.Width = 1100;
            rig.Window.Height = 700;
            await rig.OpenSettingsAsync();
            Assert.True(new FileInfo(Render(rig.Window, "layer-files-locked")).Length > 5000);
        });
    }

    // A part of a window that is a window of its own (a popup's child), drawn on its own.
    private static void RenderElement(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        var shot = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var area = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
            context.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, area);
        }

        shot.Render(drawing);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(shot));
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, name + ".png");
        using var stream = File.Create(path);
        encoder.Save(stream);
        TestContext.Current.TestOutputHelper?.WriteLine("Rendered " + name + ": " + path);
    }

    [Fact]
    public void The_layer_bar_and_Save_to_render()
    {
        StaRunner.RunAsync(async () =>
        {
            // Two files after the hook's own for the list, one for the button that names it.
            foreach (var (files, name) in new (string[], string)[] { (["rust", "team", "custom"], "several"), (["rust", "custom"], "one") })
            {
                var sample = EditorProjects.Simple("OnPlayerHurt", EditorProjects.Main, "BasePlayer");
                using var rig = await EditorRig.ShowAsync(game => new Project("Rust (Oxide)", game, null,
                [
                    .. files.Select((file, index) => new Layer(file, LayerRole.Custom, false, "build-1", index == 0 ? [new Manifest(EditorProjects.Main, [sample], [], [])] : [])),
                ]));
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-layer-bar-" + name)).Length > 5000);
                rig.Window.Width = 640;
                rig.Window.Height = 600;
                await rig.SettleAsync();
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-layer-bar-" + name + "-narrow")).Length > 5000);

                // A tab so low that the bars above the code need their room back.
                rig.Window.Height = 480;
                WindowHelpers.Descendants<PatchRunDrawer>(rig.Window).Single().Show(PatchDrawerTab.Log);
                await rig.SettleAsync();
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-layer-bar-" + name + "-low")).Length > 5000);
                WindowHelpers.Descendants<PatchRunDrawer>(rig.Window).Single().Close();
                rig.Window.Width = 1280;
                rig.Window.Height = 800;
                await rig.SettleAsync();

                var added = default(HookId);
                Assert.True(rig.ViewModel.ApplyEdit("add", project =>
                {
                    var (next, id) = HookEdits.AddToMethod(project, new MethodKey(EditorProjects.Main, "BasePlayer", sample.Signature), new NewHookPlace(0, IndexBase.Original), "hash=", sample, 0);
                    added = id;

                    return next;
                }));
                rig.ViewModel.OpenHookCommand.Execute(added);
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-save-to-" + name)).Length > 5000);
                rig.Window.Width = 640;
                rig.Window.Height = 600;
                await rig.SettleAsync();
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "editor-save-to-" + name + "-narrow")).Length > 5000);
            }
        });
    }

    [Fact]
    public void The_title_bar_and_the_coloured_log_render()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            rig.Window.Width = 1100;
            rig.Window.Height = 760;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "editor-titlebar")).Length > 5000);

            // A line of every kind: applied, skipped, failed, counts, a diagnostic of each severity and the totals.
            rig.Runner.Result = new PatchRunResult(
                new PatchReport(
                    [
                        new HookResult(IdOf(rig, "OnPlayerInit"), "OnPlayerInit", HookOutcome.Applied, null, EditorProjects.Main),
                        new HookResult(IdOf(rig, "OnEntitySpawned"), "OnEntitySpawned", HookOutcome.Skipped, "A clone replaces it.", EditorProjects.Other),
                        new HookResult(IdOf(rig, "OnPlayerHurt"), "OnPlayerHurt", HookOutcome.Failed, "ILVerify found 1 error: StackUnexpected at offset 0x4B.", EditorProjects.Main),
                    ],
                    [
                        new Diagnostic("OXP2201", Severity.Error, "ILVerify rejected the patched method.", IdOf(rig, "OnPlayerHurt"), EditorProjects.Main),
                        new Diagnostic("OXP0001", Severity.Warning, "Something is off."),
                        new Diagnostic("OXP0100", Severity.Info, "For information."),
                    ]),
                TimeSpan.FromSeconds(3.2));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            var drawer = (Oxide.Patcher.Desktop.Views.Patching.PatchRunDrawer)rig.Window.FindName("PatchDrawer");
            drawer.Show(Oxide.Patcher.Desktop.Commands.PatchDrawerTab.Log);
            ((RowDefinition)rig.Window.FindName("DrawerRow")).Height = new GridLength(380);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "log-colours")).Length > 5000);
        });
    }

    [Fact]
    public void The_line_button_and_a_wrapped_line_render()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            rig.Window.Width = 1100;
            rig.Window.Height = 760;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));
            var pane = ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).OriginalCode!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            await rig.SettleAsync();
            var line = Array.FindIndex(pane.Text.Split('\n'), static text => text.Contains("_armour = ", StringComparison.Ordinal)) + 1;
            var call = pane.Il!.Rows.Skip(pane.Decompiled!.StatementAtLine(line)!.InstructionStart).First(static row => row.OpCode == "call");
            pane.SelectIlRowCommand.Execute(call);
            var rows = (ListBox)WindowHelpers.Descendants<Oxide.Patcher.Desktop.Views.Code.MethodListingView>(rig.Window).Single().FindName("Rows");
            rows.SelectedIndex = call.Index;
            rows.ScrollIntoView(rows.SelectedItem);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "line-button")).Length > 5000);

            // A line that has to wrap, and no room beside its last row.
            var view = WindowHelpers.Descendants<Oxide.Patcher.Desktop.Controls.CodeView>(rig.Window).Single();
            var lines = pane.Text.Split('\n');
            lines[line - 1] = lines[line - 1].TrimEnd() + " // " + string.Join(' ', Enumerable.Repeat("a long remark that goes on", 2));
            view.Text = string.Join('\n', lines);
            view.SelectedLine = line;
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "line-wrapped")).Length > 5000);
        });
    }

    [Fact]
    public void The_patch_log_the_failed_write_and_the_docs_run_render()
    {
        StaRunner.RunAsync(async () =>
        {
            using var folder = new TempDirectory();
            var docs = new FakeDocsRunner();
            var gate = new TaskCompletionSource<DocsRunResult>();
            IProgress<PatchProgress>? report = null;
            docs.OnRun = (_, progress, ct) =>
            {
                report = progress;

                return gate.Task.WaitAsync(ct);
            };
            var clipboard = new FakeClipboardService();
            using var rig = await EditorRig.ShowAsync(docsRunner: docs, picker: new SavePathPicker(folder.Combine("docs.json")), clipboard: clipboard);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, "OnPlayerHurt"));

            // A finished patch with three hooks applied, one failed and four files written; the log tab.
            rig.Runner.Result = PatchRunDrawerLogTests.Written(rig);
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            ((Oxide.Patcher.Desktop.Views.Patching.PatchRunDrawer)rig.Window.FindName("PatchDrawer")).Show(Oxide.Patcher.Desktop.Commands.PatchDrawerTab.Log);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-patch-log")).Length > 5000);

            // A write that failed, and a copy of the log that failed too.
            rig.Runner.Result = PatchRunDrawerLogTests.FailedWrite(rig);
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            clipboard.Succeeds = false;
            rig.ViewModel.PatchRun.CopyLogCommand.Execute(null);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-write-failed")).Length > 5000);

            // The main menu, open: it is a window of its own.
            var menu = rig.Find<MenuItem>("Main menu");
            menu.IsSubmenuOpen = true;
            await rig.SettleAsync();
            var popup = WindowHelpers.Descendants<System.Windows.Controls.Primitives.Popup>(menu).Single();
            RenderElement((FrameworkElement)popup.Child, "menu-patch");
            menu.IsSubmenuOpen = false;

            // Docs being generated: the status bar, in the default window and in the narrowest one.
            var run = rig.ViewModel.GenerateDocsCommand.ExecuteAsync(null);
            await StaRunner.WaitUntilAsync(() => report is not null);
            report!.Report(new PatchProgress("Writing", 123, 867));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.DocsStage.Contains("123", StringComparison.Ordinal));
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "docs-running")).Length > 5000);

            rig.Window.Width = rig.Window.MinWidth;
            rig.Window.Height = rig.Window.MinHeight;
            rig.ViewModel.PatchRun.CopyLogCommand.Execute(null);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-narrow-docs-running")).Length > 5000);

            // The same with the drawer as small as it goes: the band scrolls, the log stays in sight.
            var row = (RowDefinition)rig.Window.FindName("DrawerRow");
            var height = row.Height;
            row.Height = new GridLength(120);
            await rig.SettleAsync();
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-min-write-failed")).Length > 5000);
            row.Height = height;

            rig.ViewModel.CancelDocsCommand.Execute(null);
            await run;
            await rig.SettleAsync();

            // The narrow window after a patch that wrote into a long folder.
            rig.Runner.Result = PatchRunDrawerLogTests.Written(rig, outputFolder: @"D:\Games\SteamLibrary\steamapps\common\rust_dedicated\RustDedicated_Data\Managed");
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-narrow-written")).Length > 5000);

            // And while a patch runs: the stage, the progress and Cancel share the strip with the tabs.
            var patching = new TaskCompletionSource<PatchRunResult>();
            IProgress<PatchProgress>? progressOfPatch = null;
            rig.Runner.OnRun = (_, progress, ct) =>
            {
                progressOfPatch = progress;

                return patching.Task.WaitAsync(ct);
            };
            var patch = rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await StaRunner.WaitUntilAsync(() => progressOfPatch is not null);
            progressOfPatch!.Report(new PatchProgress("Applying hooks", 412, 867));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.PatchRun.ProgressDone == 412);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "drawer-narrow-running")).Length > 5000);
            rig.ViewModel.PatchRun.CancelCommand.Execute(null);
            await patch;

            // The fullest status bar of the narrowest window: docs running after a verify run, and a patch refused meanwhile.
            rig.Runner.OnRun = null;
            rig.Runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1));
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            report = null;
            run = rig.ViewModel.GenerateDocsCommand.ExecuteAsync(null);
            await StaRunner.WaitUntilAsync(() => report is not null);
            report!.Report(new PatchProgress("Writing", 123, 867));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.DocsStage.Contains("123", StringComparison.Ordinal));
            await rig.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "statusbar-narrow-refused")).Length > 5000);
            rig.ViewModel.CancelDocsCommand.Execute(null);
            await run;
        });
    }

    [Fact]
    public void The_code_view_renders_its_colours_the_injection_line_and_the_hooks_in_the_gutter()
    {
        StaRunner.RunAsync(async () =>
        {
            const string code = """
                using System;
                using UnityEngine;

                public class BasePlayer : BaseCombatEntity
                {
                    #region Damage

                    /// <summary>Applies the damage of a hit.</summary>
                    public override void Hurt(HitInfo info, ref float scale)
                    {
                        if (IsDead() || (IsTransferProtected() && info.damageTypes.Total() >= 0f))
                        {
                            return;
                        }

                        // TODO: scale the damage of falls
                        BasePlayer initiator = info.InitiatorPlayer;
                        const int limit = 0x7F;
                        string message = $"{displayName} was hurt by \"{initiator?.displayName}\"";
                        for (int i = 0; i < limit; i++)
                        {
                            scale *= 0.95f;
                        }

                        try
                        {
                            base.Hurt(info);
                            Debug.Log(message + '\n');
                        }
                        catch (Exception ex) when (ex is not null)
                        {
                            throw new InvalidOperationException("Hurt failed", ex);
                        }
                        finally
                        {
                            metabolism.pending_health.Subtract(info.damageTypes.Total() * 10f);
                        }
                    }
                    #endregion
                }
                """;
            var view = new Oxide.Patcher.Desktop.Controls.CodeView
            {
                Text = code.ReplaceLineEndings("\n"),
                SelectedLine = 19,
                InjectionLine = 11,
                HighlightedLines = (20, 23),
                Markers =
                [
                    new Oxide.Patcher.Desktop.Controls.HookMarkerItem(27, "OnPlayerHurt", false),
                    new Oxide.Patcher.Desktop.Controls.HookMarkerItem(27, "OnEntityTakeDamage", false),
                    new Oxide.Patcher.Desktop.Controls.HookMarkerItem(32, "OnHurtFailed", true),
                ],
            };
            using var host = await ViewHost<Oxide.Patcher.Desktop.Controls.CodeView>.ShowAsync(view, null, 900, 760);
            await host.SettleAsync();

            Assert.Equal(40, code.ReplaceLineEndings("\n").Split('\n').Length);
            Assert.True(new FileInfo(Render(host.Window, "code-view")).Length > 5000);
        });
    }

    [Fact]
    public void The_code_page_the_method_tab_and_the_type_tab_render_over_a_compiled_game()
    {
        StaRunner.RunAsync(async () =>
        {
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(SampleGame.Create, assemblies: assemblies, code: code);
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            rig.Find<RadioButton>("Code").IsChecked = true;
            await rig.SettleAsync();
            var browser = rig.ViewModel.CodeBrowser!;
            await browser.RootsTask;
            async Task<CodeNodeViewModel> ExpandAsync(IEnumerable<CodeNodeViewModel> nodes, string name)
            {
                var node = nodes.First(candidate => candidate.Name == name);
                node.IsExpanded = true;
                await node.LoadTask;
                await rig.SettleAsync();

                return node;
            }

            var assembly = await ExpandAsync(browser.Roots, EditorProjects.Main);
            var space = await ExpandAsync(assembly.Children, "SampleGameCode");
            var type = await ExpandAsync(space.Children, "BasePlayer");
            var hurt = type.Children.First(static node => node.Name == "Hurt");
            hurt.IsSelected = true;

            rig.ViewModel.OpenMethodCommand.Execute(hurt.Method!.Value);
            var pane = (MethodCodeViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            var line = Array.FindIndex(pane.Text.Split('\n'), static text => text.Contains("_health -= ", StringComparison.Ordinal)) + 1;
            pane.SelectLineCommand.Execute(line);
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "method-tab")).Length > 5000);
            Assert.True(new FileInfo(Render(rig.Window, "code-browser")).Length > 5000);

            rig.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, "SampleGameCode.BasePlayer"));
            var info = (TypeInfoViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => !info.IsLoading && info.Declaration.Length > 0, TimeSpan.FromSeconds(30));
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "type-tab")).Length > 5000);

            browser.SearchText = "Hurt";
            await StaRunner.WaitUntilAsync(() => browser.SearchResults.Count > 0 && !browser.IsSearching, TimeSpan.FromSeconds(30));
            rig.ViewModel.SelectedTab = rig.ViewModel.Tabs[0];
            await rig.SettleAsync();
            Assert.True(new FileInfo(Render(rig.Window, "code-browser-search")).Length > 5000);
        });
    }

    [Fact]
    public void The_patch_confirmation_renders_with_a_long_folder()
    {
        StaRunner.RunAsync(async () =>
        {
            var folder = @"D:\Games\SteamLibrary\steamapps\common\rust_dedicated_server_with_a_very_long_folder_name\RustDedicated_Data\Managed";
            var dialog = new Oxide.Patcher.Desktop.Views.Dialogs.MessageDialog(new Oxide.Patcher.Desktop.ViewModels.MessageDialogViewModel(
                "Patch the game",
                $"Write the patched assemblies into {folder}? The original files are kept as *_Original.dll next to them.",
                [new Oxide.Patcher.Desktop.Models.DialogChoice("Patch", IsDefault: true), new Oxide.Patcher.Desktop.Models.DialogChoice("Cancel", IsCancel: true)]));
            Theme(dialog);
            try
            {
                Render(dialog, "confirm-long-folder");
                await LauncherRig.SettleAsync(dialog);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void The_export_details_dialog_renders()
    {
        StaRunner.RunAsync(async () =>
        {
            var dialog = new Oxide.Patcher.Desktop.Views.Dialogs.MessageDialog(new Oxide.Patcher.Desktop.ViewModels.MessageDialogViewModel(
                "Export as legacy .opj",
                "The file was written. 2 hooks were left out and 1 was written differently.",
                [new Oxide.Patcher.Desktop.Models.DialogChoice("OK", IsDefault: true, IsCancel: true)],
                [
                    "Hook 'OnPlayerHurt' is not in the exported legacy file: its injection index counts the original method body, and an earlier hook changes that body.",
                    "Hook 'OnEntityTakeDamage' is not in the exported legacy file: it builds on a hook that is left out.",
                    "Hook 'CanBeWounded' is in the exported legacy file without its link to its base hook 'OnPlayerWound', which the old patcher could not follow; both are applied where the project applies them.",
                ]));
            Theme(dialog);
            try
            {
                Render(dialog, "export-details");
                await LauncherRig.SettleAsync(dialog);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Theory]
    [InlineData(1440, 960)]
    [InlineData(1240, 800)]
    public void The_views_render_at_the_sizes_they_are_compared_with_the_design_at(int width, int height)
    {
        StaRunner.RunAsync(async () =>
        {
            // A compiled game, really decompiled, and a chain of three hooks on one method with an Initialize Oxide hook beside it.
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var rig = await EditorRig.ShowAsync(ChainedSample, assemblies: assemblies, code: code);
            rig.Window.Width = width;
            rig.Window.Height = height;
            var size = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-{width}x{height}");
            async Task TakeAsync(string name)
            {
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, "design-" + name + size)).Length > 5000);
            }

            async Task<HookEditorViewModel> OpenAsync(string name)
            {
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
                var editor = (HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
                await StaRunner.WaitUntilAsync(() => editor.OriginalCode is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
                rig.ViewModel.HookList.SelectedItem = rig.ViewModel.HookList.Items.Single(row => row.Name == name);

                return editor;
            }

            var simple = await OpenAsync("OnPlayerHurt");
            await TakeAsync("simple");

            await OpenAsync("OnPlayerHurt [patch]");
            await TakeAsync("il");

            await OpenAsync("InitOxide");
            await TakeAsync("initoxide");

            // The bar that asks about deleting the first hook of the chain.
            await OpenAsync("OnPlayerHurt");
            simple.AskToDeleteCommand.Execute(null);
            await TakeAsync("delete-bar");
            simple.KeepCommand.Execute(null);

            // A verify run in which one hook breaks the method: the problems, and the markers in the hook list.
            rig.Runner.Result = FailedChain(rig);
            await rig.ViewModel.PatchRun.VerifyCommand.ExecuteAsync(null);
            await TakeAsync("problems");
            ((Oxide.Patcher.Desktop.Views.Patching.PatchRunDrawer)rig.Window.FindName("PatchDrawer")).Close();

            // The tab of the method all three are on.
            rig.Find<RadioButton>("Code").IsChecked = true;
            await rig.SettleAsync();
            var browser = rig.ViewModel.CodeBrowser!;
            await browser.RootsTask;
            async Task<CodeNodeViewModel> ExpandAsync(IEnumerable<CodeNodeViewModel> nodes, string name)
            {
                var node = nodes.First(candidate => candidate.Name == name);
                node.IsExpanded = true;
                await node.LoadTask;
                await rig.SettleAsync();

                return node;
            }

            var assembly = await ExpandAsync(browser.Roots, EditorProjects.Main);
            var space = await ExpandAsync(assembly.Children, "SampleGameCode");
            var type = await ExpandAsync(space.Children, "BasePlayer");
            var hurt = type.Children.First(static node => node.Name == "Hurt");
            hurt.IsSelected = true;
            rig.ViewModel.OpenMethodCommand.Execute(hurt.Method!.Value);
            var pane = (MethodCodeViewModel)rig.ViewModel.SelectedTab!.Content!;
            await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, TimeSpan.FromSeconds(30));
            pane.SelectLineCommand.Execute(Array.FindIndex(pane.Text.Split('\n'), static text => text.Contains("_health -= ", StringComparison.Ordinal)) + 1);
            await TakeAsync("method-tab");

            await rig.OpenSettingsAsync();
            await TakeAsync("settings");

            // Nothing open: what the editor shows first.
            foreach (var tab in rig.ViewModel.Tabs.ToArray())
            {
                await rig.ViewModel.CloseTabCommand.ExecuteAsync(tab);
            }

            rig.Find<RadioButton>("Hooks").IsChecked = true;
            await TakeAsync("empty");
        });
    }

    // The sample game with a chain: a Simple hook, an IL hook that builds on it, a Simple hook that builds on that, and Initialize Oxide in another method.
    private static Project ChainedSample(string gameFolder)
    {
        var project = SampleGame.Create(gameFolder);
        var layer = project.Layers[0];
        var manifest = layer.Manifests[0];
        var first = manifest.Hooks[0];
        var clone = manifest.Hooks[1] with { BaseHookName = first.Name, Order = 1 };
        var third = manifest.Hooks[2] with { BaseHookName = clone.Name, Order = 2 };
        var init = EditorProjects.InitOxide("InitOxide", EditorProjects.Main, "SampleGameCode.BasePlayer", "Server") with
        {
            Signature = new MethodSignature(MethodExposure.Private, "System.Void", "Die", ["System.String"]),
            InjectionIndex = 0,
            IndexBase = IndexBase.Original,
        };

        return project with { Layers = [layer with { Manifests = [manifest with { Hooks = [first, clone, third, init] }] }] };
    }

    private static PatchRunResult FailedChain(EditorRig rig)
    {
        const string culprit = "This hook makes BasePlayer::Hurt invalid, so the method keeps its original code. At `pop` (instruction 0 of this hook): an instruction takes more values from the evaluation stack than there are.";
        const string taken = "Not applied because hook 'OnPlayerHurt [patch]' on the same method failed verification, so BasePlayer::Hurt keeps its original code.";
        var first = IdOf(rig, "OnPlayerHurt");
        var clone = IdOf(rig, "OnPlayerHurt [patch]");

        return new PatchRunResult(
            new PatchReport(
                [
                    new HookResult(first, "OnPlayerHurt", HookOutcome.Failed, taken, EditorProjects.Main) { CausedBy = clone },
                    new HookResult(IdOf(rig, "OnPlayerHurtStart"), "OnPlayerHurtStart", HookOutcome.Skipped, "it is flagged: the method changed", EditorProjects.Main),
                    new HookResult(clone, "OnPlayerHurt [patch]", HookOutcome.Failed, culprit, EditorProjects.Main) { CausedBy = clone },
                ],
                [
                    new Diagnostic(DiagnosticCodes.VerifierRejectedMethod, Severity.Error, culprit, clone, EditorProjects.Main),
                    new Diagnostic(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, "Assembly-CSharp.dll may be a newer game build than Assembly-CSharp_Original.dll."),
                ])
            { Verification = new VerificationSummary(Checked: 1, NotFullyChecked: 0, RolledBackMethodsAreClean: true) },
            TimeSpan.FromSeconds(3.2));
    }

    [Theory]
    [InlineData(1440, 960)]
    [InlineData(1240, 800)]
    public void The_chain_of_a_method_renders_with_an_earlier_hook_and_the_question_of_Replace(int width, int height)
    {
        StaRunner.RunAsync(async () =>
        {
            // A compiled game, really decompiled, with the earlier hooks really woven into it.
            using var assemblies = new GameAssemblyService();
            using var code = new GameCodeService();
            using var previews = new MethodPreviewService(code);
            using var rig = await EditorRig.ShowAsync(StackedSample, withOxideCore: false, assemblies: assemblies, code: code, previews: previews);
            rig.Window.Width = width;
            rig.Window.Height = height;
            var size = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"-{width}x{height}");
            var timeout = TimeSpan.FromSeconds(30);
            async Task<MethodCodeViewModel> ReadyAsync()
            {
                var pane = ((HookEditorViewModel)rig.ViewModel.SelectedTab!.Content!).OriginalCode!;
                await StaRunner.WaitUntilAsync(() => pane is { State: CodeViewState.Ready, Il.State: MethodListingState.Ready }, timeout);
                await pane.PreviewWork.WaitAsync(timeout);
                await pane.WeaveWork.WaitAsync(timeout);
                await rig.SettleAsync();

                return pane;
            }

            async Task<MethodCodeViewModel> OpenAsync(string name)
            {
                rig.ViewModel.OpenHookCommand.Execute(IdOf(rig, name));
                rig.ViewModel.HookList.SelectedItem = rig.ViewModel.HookList.Items.Single(row => row.Name == name);

                return await ReadyAsync();
            }

            async Task TakeAsync(string name)
            {
                await rig.SettleAsync();
                Assert.True(new FileInfo(Render(rig.Window, name + size)).Length > 5000);
            }

            async Task SelectRowAsync(MethodCodeViewModel pane, int index)
            {
                var list = WindowHelpers.Descendants<ListBox>(rig.Window).Single(static box => System.Windows.Automation.AutomationProperties.GetName(box) == "Original IL instructions");
                var row = list.Items.OfType<ListedInstructionRow>().Single(each => each.Index == index);
                pane.SelectIlRowCommand.Execute(row);
                list.SelectedItem = row;
                list.ScrollIntoView(row);
                await rig.SettleAsync();
            }

            static int LineOf(MethodCodeViewModel pane, string text) => Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

            // The second Simple hook goes in front of a statement in the middle of the method, behind the first one.
            var own = await OpenAsync("OnPlayerHurtStart");
            await own.PickCommand.ExecuteAsync(own.OfferForLine(LineOf(own, "_health -= ")));
            own = await ReadyAsync();
            own.SelectLineCommand.Execute(LineOf(own, "_log.Add(reason)"));
            await TakeAsync("chain-earlier");

            // The earlier hook it builds on flagged: it is drawn where it would go, and the bar says what that does to this one.
            var first = IdOf(rig, "OnPlayerHurt");
            Assert.True(rig.ViewModel.ApplyEdit("Flag", project => HookEdits.SetFlag(project, first, true, "the method changed")));
            own = await ReadyAsync();
            await TakeAsync("chain-flagged");
            Assert.True(rig.ViewModel.ApplyEdit("Unflag", project => HookEdits.SetFlag(project, first, false)));
            own = await ReadyAsync();

            // Before the earlier hook: offered on the first row of its code, then moved there.
            var earlier = own.Preview!.Rows.First(row => row.Hook == first).Instruction.Index;
            await SelectRowAsync(own, earlier);
            await TakeAsync("chain-before-offered");
            await own.PickCommand.ExecuteAsync(own.RowOffer);
            _ = await ReadyAsync();
            await TakeAsync("chain-before");

            // The IL hook behind both: Replace is offered on a row, and asks because the hook holds instructions already.
            var patch = await OpenAsync("OnPlayerHurt [patch]");
            var store = patch.Il.Rows.First(static row => row.OpCode == "stfld" && row.Operand.Contains("_health", StringComparison.Ordinal));
            await SelectRowAsync(patch, store.Index);
            await TakeAsync("replace-offered");
            var replacer = (ModifyHookEditorViewModel)rig.ViewModel.SelectedTab!.Content!;
            WindowHelpers.Click(WindowHelpers.Descendants<Button>(rig.Window).Single(static button => System.Windows.Automation.AutomationProperties.GetName(button) == "Replace this instruction" && button.IsVisible));
            await StaRunner.WaitUntilAsync(() => replacer.ReplaceQuestion is not null, timeout);
            await TakeAsync("replace-question");
        });
    }

    [Fact]
    public void The_game_update_review_renders_its_list_and_the_selected_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            var checks = new FoundHooksCheck("OnPlayerHurt", "OnEntitySpawned")
            {
                OtherItems = [new FlaggedItem(FlaggedItemKinds.Modifier, "BasePlayer::health", EditorProjects.Main, FlagKind.MethodRemoved, "The field is gone.")],
            };
            using var rig = await EditorRig.ShowAsync(checks: checks, reviewCode: new FixedReviewCode());
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            await rig.ViewModel.StartupCheck;
            rig.ViewModel.OpenUpdateReviewCommand.Execute(null);
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.Review.Code is not null);
            await rig.SettleAsync();

            Assert.True(new FileInfo(Render(rig.Window, "editor-update-review")).Length > 5000);

            // At the narrowest the window goes, the list is above the detail.
            rig.Window.Width = rig.Window.MinWidth;
            await rig.SettleAsync();

            Assert.True(new FileInfo(Render(rig.Window, "editor-update-review-narrow")).Length > 5000);

            // And as low as it goes, the page scrolls.
            rig.Window.Height = rig.Window.MinHeight;
            await rig.SettleAsync();

            Assert.True(new FileInfo(Render(rig.Window, "editor-update-review-narrow-short")).Length > 5000);
        });
    }

    // The sample game with hooks that can be woven: a Simple hook, a Simple hook that builds on it, and an IL hook behind both.
    private static Project StackedSample(string gameFolder)
    {
        var project = StandInOxideCore.CreateGame(gameFolder);
        var layer = project.Layers[0];
        var manifest = layer.Manifests[0];
        var first = manifest.Hooks[0] with { Order = 0 };
        var second = manifest.Hooks[2] with { BaseHookName = first.Name, Order = 1 };
        var patch = manifest.Hooks[1] with { Order = 2 };

        return project with { Layers = [layer with { Manifests = [manifest with { Hooks = [first, second, patch] }] }] };
    }

    private static HookId IdOf(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id;
}
