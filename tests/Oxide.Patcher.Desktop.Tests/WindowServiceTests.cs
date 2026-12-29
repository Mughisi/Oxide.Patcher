using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The window service (launcher and editor windows) and the editor window's behaviour.
/// </summary>
public class WindowServiceTests
{
    // Window.OnActivated is what the activation of the window calls: it raises the Activated event. A test cannot activate a window reliably (the user's foreground window decides), so it calls it.
    private static void RaiseActivated(Window window) =>
        typeof(Window).GetMethod("OnActivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [EventArgs.Empty]);

    private static EditorWindow EditorOf(IWindowService windows) => WindowHelpers.FindWindow<EditorWindow>() ?? throw new InvalidOperationException("No editor window is open: " + windows);

    // The user closes the window (X, Alt+F4): Window.Close raises Closing, which is cancelled while the editor's own close flow (unsaved-changes question) runs; a clean editor closes right after.
    private static async Task CloseDirectlyAsync(EditorWindow window)
    {
        window.Close();
        await StaRunner.WaitUntilAsync(() => !window.IsVisible);
        await StaRunner.DrainAsync();
    }

    [Fact]
    public void Window_service_opens_an_editor_for_a_session_and_closes_the_launcher()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Rust (Oxide)");

            windows.ShowLauncher();
            var launcher = WindowHelpers.FindWindow<LauncherWindow>();
            Assert.NotNull(launcher);
            windows.OpenEditor(session);

            var editor = WindowHelpers.FindWindow<EditorWindow>();
            Assert.NotNull(editor);
            var viewModel = Assert.IsType<EditorViewModel>(editor.DataContext);
            Assert.Same(session, viewModel.Session);
            Assert.Equal("Rust (Oxide)", editor.Title);
            Assert.True(editor.IsVisible);

            // The launcher is gone, and its closing did not end the application: an editor is open.
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.False(launcher.IsVisible);
            Assert.Equal(0, lifetime.ExitCount);

            // Opening the same project again brings its window to the front: no second editor.
            windows.OpenEditor(session);
            Assert.Same(editor, WindowHelpers.FindWindow<EditorWindow>());

            // A second project gets a second editor window and the title follows the project.
            var other = await TestApp.OpenSessionAsync(temp.Combine("q"), "Other");
            windows.OpenEditor(other);
            Assert.Equal(2, Application_Windows().OfType<EditorWindow>().Count());

            windows.CloseEditor(session);
            windows.CloseEditor(other);
        });
    }

    // The windows of the thread: no Application exists in the tests, so ask the presentation sources.
    private static IEnumerable<Window> Application_Windows() =>
        PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>().Select(static source => source.RootVisual).OfType<Window>().Where(static window => window.IsVisible);

    [Fact]
    public void Opening_the_same_project_file_twice_shows_one_editor_and_brings_the_first_forward()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();
            var path = await TestApp.WriteProjectAsync(temp.Combine("p"), "Same file");
            var first = await ProjectSession.OpenAsync(path, CancellationToken.None);
            var second = await ProjectSession.OpenAsync(path, CancellationToken.None);
            Assert.NotSame(first, second);

            windows.OpenEditor(first);
            var editor = EditorOf(windows);
            editor.WindowState = WindowState.Minimized;
            windows.OpenEditor(second);

            // The same file: no second window with its own undo stack; the open one comes back from the taskbar. The duplicate session is dropped (it has nothing to dispose).
            Assert.Same(editor, Assert.Single(Application_Windows().OfType<EditorWindow>()));
            Assert.Same(first, editor.ViewModel.Session);
            Assert.Equal(WindowState.Normal, editor.WindowState);

            // The path is compared the way Windows does: ignoring letter case.
            var upper = await ProjectSession.OpenAsync(path.ToUpperInvariant(), CancellationToken.None);
            windows.OpenEditor(upper);
            Assert.Same(editor, Assert.Single(Application_Windows().OfType<EditorWindow>()));

            windows.CloseEditor(first);
        });
    }

    [Fact]
    public void Different_project_files_get_their_own_editors_and_a_closed_editor_can_be_opened_again()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();
            var one = await TestApp.OpenSessionAsync(temp.Combine("a"), "One");
            var two = await TestApp.OpenSessionAsync(temp.Combine("b"), "Two");

            windows.OpenEditor(one);
            windows.OpenEditor(two);
            Assert.Equal(2, Application_Windows().OfType<EditorWindow>().Count());

            windows.CloseEditor(one);
            Assert.Single(Application_Windows().OfType<EditorWindow>());
            var again = await ProjectSession.OpenAsync(one.FilePath!, CancellationToken.None);
            windows.OpenEditor(again);

            Assert.Equal(2, Application_Windows().OfType<EditorWindow>().Count());
            Assert.Contains(Application_Windows().OfType<EditorWindow>(), window => ReferenceEquals(window.ViewModel.Session, again));
        });
    }

    [Fact]
    public void An_exception_in_the_close_flow_reaches_the_dispatchers_unhandled_exception_handler()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var dialogs = new FakeDialogService { SaveFailure = new InvalidOperationException("the question failed") };
            using var services = TestApp.Services(temp, dialogs);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Dirty");
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            session.Apply("Rename", project => project with { Name = "Renamed" });

            // What the application's DispatcherUnhandledException handler hooks into: the dispatcher's own event.
            var surfaced = new List<Exception>();
            Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
            {
                surfaced.Add(e.Exception);
                e.Handled = true;
            };

            window.Close();
            await StaRunner.WaitUntilAsync(() => surfaced.Count > 0);

            Assert.Equal("the question failed", Assert.Single(surfaced).Message);

            // The window stays open, and the flow is not stuck: the next close asks again.
            Assert.True(window.IsVisible);
            dialogs.SaveFailure = null;
            dialogs.SaveAnswer = SaveChoice.Discard;
            window.Close();
            await StaRunner.WaitUntilAsync(() => !window.IsVisible);
            Assert.Equal(2, dialogs.SaveQuestions.Count);
            WindowHelpers.FindWindow<LauncherWindow>()?.Close();
        });
    }

    [Fact]
    public void A_second_close_while_the_question_is_open_does_not_ask_again()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var answer = new TaskCompletionSource();
            var dialogs = new FakeDialogService { SaveAnswer = SaveChoice.Cancel, SaveGate = answer.Task };
            using var services = TestApp.Services(temp, dialogs);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Dirty");
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            session.Apply("Rename", project => project with { Name = "Renamed" });

            window.Close();
            await StaRunner.WaitUntilAsync(() => dialogs.SaveQuestions.Count == 1);
            window.Close();
            await Task.Delay(100);
            Assert.Single(dialogs.SaveQuestions);

            // The user answers Cancel; the window is still there and a later close asks again.
            answer.SetResult();
            await Task.Delay(100);
            Assert.True(window.IsVisible);
            dialogs.SaveGate = null;
            window.Close();
            await StaRunner.WaitUntilAsync(() => dialogs.SaveQuestions.Count == 2);
            await Task.Delay(50);
            windows.CloseEditor(session);
        });
    }

    [Fact]
    public void Closing_the_window_during_a_patch_waits_for_the_write_and_the_session_is_held_meanwhile()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var game = temp.Combine("game");
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
            var lifetime = new FakeAppLifetime();
            var writing = new TaskCompletionSource<PatchRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new FakePatchRunner { OnRun = (_, _, _) => writing.Task };
            using var services = TestApp.Services(temp, lifetime: lifetime, configure: collection => collection.AddSingleton<IPatchRunner>(runner));
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Writing", game);
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            Assert.False(windows.PrepareSessionEnd());
            var run = window.ViewModel.PatchRun.RunCommand.ExecuteAsync(null);
            Assert.Single(runner.Requests);

            // Windows asks to end the session: not now, and the patch goes on.
            Assert.True(windows.PrepareSessionEnd());
            Assert.False(window.ViewModel.PatchRun.Stage.StartsWith("Cancelling", StringComparison.Ordinal));

            // X, and X again: the window stays until the engine has returned, and the UI thread goes on working.
            window.Close();
            await StaRunner.WaitUntilAsync(() => window.ViewModel.PatchRun.Stage.StartsWith("Cancelling", StringComparison.Ordinal));
            window.Close();
            await StaRunner.DrainAsync();
            Assert.True(window.IsVisible);
            Assert.Equal(0, lifetime.ExitCount);
            Assert.True(windows.PrepareSessionEnd());

            writing.SetResult(new PatchRunResult(new PatchReport([], []) { WrittenFiles = [TestApp.AssemblyFile] }, TimeSpan.Zero, PatchWriteMode.InPlace, game));
            await StaRunner.WaitUntilAsync(() => !window.IsVisible);
            await run;
            await StaRunner.DrainAsync();
            Assert.Equal(1, lifetime.ExitCount);
            Assert.False(windows.PrepareSessionEnd());
        });
    }

    [Fact]
    public void Ending_the_session_and_closing_the_window_wait_for_a_preparation_of_new_game_files()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var game = temp.Combine("game");
            Directory.CreateDirectory(game);
            File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
            var refresher = new HeldOriginalsRefresher();
            using var services = TestApp.Services(temp, configure: collection =>
            {
                collection.AddSingleton<IUpdateCheckService>(new FakeUpdateCheck(TestApp.AssemblyFile));
                collection.AddSingleton<IOriginalsRefresher>(refresher);
            });
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            windows.OpenEditor(await TestApp.OpenSessionAsync(temp.Combine("p"), "Preparing", game));
            var window = EditorOf(windows);
            await window.ViewModel.StartupCheck;
            var preparation = window.ViewModel.Review.PrepareNewFilesCommand.ExecuteAsync(null);
            Assert.True(window.ViewModel.Review.IsPreparing);

            Assert.True(windows.PrepareSessionEnd());

            window.Close();
            await StaRunner.DrainAsync();
            Assert.True(window.IsVisible);

            refresher.Release();
            await StaRunner.WaitUntilAsync(() => !window.IsVisible);
            await preparation;
            Assert.False(windows.PrepareSessionEnd());
        });
    }

    [Fact]
    public void Ending_the_session_is_held_back_while_an_editor_has_unsaved_changes()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var clean = await TestApp.OpenSessionAsync(temp.Combine("a"), "Clean");
            var dirty = await TestApp.OpenSessionAsync(temp.Combine("b"), "Dirty");
            windows.OpenEditor(clean);
            windows.OpenEditor(dirty);
            dirty.Apply("Rename", project => project with { Name = "Renamed" });
            var dirtyWindow = Application_Windows().OfType<EditorWindow>().Single(window => ReferenceEquals(window.ViewModel.Session, dirty));
            dirtyWindow.WindowState = WindowState.Minimized;

            // Cancel the end of the session, and show the user the editor that needs them.
            Assert.True(windows.PrepareSessionEnd());
            Assert.Equal(WindowState.Normal, dirtyWindow.WindowState);

            // Nothing is dirty any more: the session may end.
            dirty.Undo();
            Assert.False(windows.PrepareSessionEnd());
            windows.CloseEditor(clean);
            windows.CloseEditor(dirty);
        });
    }

    [Fact]
    public void Ending_the_session_is_held_back_while_an_editor_has_text_that_was_typed_but_not_applied()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var typed = await TestApp.OpenSessionAsync(temp.Combine("a"), "Typed");
            var invalid = await TestApp.OpenSessionAsync(temp.Combine("b"), "Invalid");
            windows.OpenEditor(typed);
            windows.OpenEditor(invalid);
            var typedWindow = Application_Windows().OfType<EditorWindow>().Single(window => ReferenceEquals(window.ViewModel.Session, typed));
            var invalidWindow = Application_Windows().OfType<EditorWindow>().Single(window => ReferenceEquals(window.ViewModel.Session, invalid));

            // Typed into the settings page, no lost focus, no Enter: the project is clean, but it would lose the name. The text is applied, and it is unsaved work now.
            typedWindow.ViewModel.Settings.Name = "Renamed";
            Assert.False(typed.IsDirty);
            Assert.True(windows.PrepareSessionEnd());
            Assert.Equal("Renamed", typed.Project.Name);
            Assert.True(typed.IsDirty);

            // An empty name cannot be applied: it holds the end back on its own, and nothing is written into the project.
            Assert.True(typed.Undo());
            invalidWindow.ViewModel.Settings.Name = string.Empty;
            Assert.True(windows.PrepareSessionEnd());
            Assert.Equal("Invalid", invalid.Project.Name);
            Assert.False(invalid.IsDirty);

            // Nothing typed and nothing dirty: the session may end.
            invalidWindow.ViewModel.Settings.Name = "Invalid";
            Assert.False(windows.PrepareSessionEnd());
            windows.CloseEditor(typed);
            windows.CloseEditor(invalid);
        });
    }

    [Fact]
    public void Once_the_exit_has_begun_closing_the_last_editor_does_not_show_the_launcher()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("a"), "Closing down");
            windows.OpenEditor(session);

            windows.BeginExit();
            windows.CloseEditor(session);
            await StaRunner.DrainAsync();

            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
        });
    }

    [Fact]
    public void Ending_the_session_without_unsaved_work_does_not_mark_the_exit_so_a_vetoed_logoff_leaves_a_working_application()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("a"), "Vetoed");
            windows.OpenEditor(session);

            // Windows asks whether the session may end; nothing of ours is unsaved, so we do not object. Another application does: the process goes on.
            Assert.False(windows.PrepareSessionEnd());

            // The user chooses "Close project" on the last editor later: the launcher comes back (it would not if the query had marked the exit).
            windows.CloseEditor(session);
            await StaRunner.DrainAsync();
            Assert.NotNull(WindowHelpers.FindWindow<LauncherWindow>());
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();
        });
    }

    [Fact]
    public void The_launcher_after_close_project_on_the_last_editor_is_posted_not_shown_at_once()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("a"), "Posted");
            windows.OpenEditor(session);

            // The close returns before the launcher is up: during Application.Shutdown the windows close first and the exit is marked afterwards, so a window shown inside the close would be too early.
            windows.CloseEditor(session);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());

            await StaRunner.DrainAsync();
            Assert.NotNull(WindowHelpers.FindWindow<LauncherWindow>());
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();
        });
    }

    [Fact]
    public void An_editor_closed_during_a_shutdown_does_not_bring_the_launcher_back_when_the_exit_is_marked_after_the_windows_closed()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("a"), "Shutdown");
            windows.OpenEditor(session);

            // The order of Application.Shutdown: the windows close (the posted launcher is pending), then OnExit marks the exit, then the dispatcher runs the posted work or drops it.
            windows.CloseEditor(session);
            windows.BeginExit();
            await StaRunner.DrainAsync();

            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
        });
    }

    [Fact]
    public void A_launcher_that_is_pending_is_not_shown_when_an_editor_was_opened_meanwhile()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();
            var first = await TestApp.OpenSessionAsync(temp.Combine("a"), "First");
            var second = await TestApp.OpenSessionAsync(temp.Combine("b"), "Second");
            windows.OpenEditor(first);

            windows.CloseEditor(first);
            windows.OpenEditor(second);
            await StaRunner.DrainAsync();

            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Single(Application_Windows().OfType<EditorWindow>());
            windows.CloseEditor(second);
        });
    }

    [Fact]
    public void Close_project_on_the_last_editor_shows_the_launcher_and_does_not_exit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var first = await TestApp.OpenSessionAsync(temp.Combine("p"), "First");
            var second = await TestApp.OpenSessionAsync(temp.Combine("q"), "Second");
            windows.OpenEditor(first);
            windows.OpenEditor(second);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());

            // One editor still open: no launcher yet.
            windows.CloseEditor(first);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Single(Application_Windows().OfType<EditorWindow>());

            // "Close project" on the last one: the launcher comes back, and the application goes on.
            windows.CloseEditor(second);
            await StaRunner.DrainAsync();
            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            var launcher = WindowHelpers.FindWindow<LauncherWindow>();
            Assert.NotNull(launcher);
            Assert.Equal(0, lifetime.ExitCount);
            launcher.Close();
        });
    }

    [Fact]
    public void Closing_the_only_editor_window_directly_exits_the_application_and_shows_no_launcher()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Only");
            windows.OpenEditor(session);

            await CloseDirectlyAsync(EditorOf(windows));

            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(1, lifetime.ExitCount);
        });
    }

    [Fact]
    public void Closing_one_of_two_editor_windows_directly_leaves_the_other_open_and_the_last_one_exits()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var first = await TestApp.OpenSessionAsync(temp.Combine("p"), "First");
            var second = await TestApp.OpenSessionAsync(temp.Combine("q"), "Second");
            windows.OpenEditor(first);
            windows.OpenEditor(second);
            var firstWindow = Application_Windows().OfType<EditorWindow>().Single(window => ReferenceEquals(window.ViewModel.Session, first));
            var secondWindow = Application_Windows().OfType<EditorWindow>().Single(window => ReferenceEquals(window.ViewModel.Session, second));

            await CloseDirectlyAsync(firstWindow);
            Assert.Same(secondWindow, Assert.Single(Application_Windows().OfType<EditorWindow>()));
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(0, lifetime.ExitCount);

            await CloseDirectlyAsync(secondWindow);
            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(1, lifetime.ExitCount);
        });
    }

    [Fact]
    public void Closing_an_editor_window_directly_while_the_launcher_is_open_does_not_exit()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "With launcher");
            windows.OpenEditor(session);

            // A launcher next to the editor (the launcher closes itself when an editor opens, so it is shown afterwards).
            windows.ShowLauncher();
            var launcher = WindowHelpers.FindWindow<LauncherWindow>();
            Assert.NotNull(launcher);

            await CloseDirectlyAsync(EditorOf(windows));

            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            Assert.Same(launcher, WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(0, lifetime.ExitCount);

            // Closing the launcher is what ends the application now.
            launcher.Close();
            Assert.Equal(1, lifetime.ExitCount);
        });
    }

    [Fact]
    public void Cancelling_the_question_of_a_direct_close_does_not_make_a_later_close_project_exit_the_application()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            var dialogs = new FakeDialogService { SaveAnswer = SaveChoice.Cancel };
            using var services = TestApp.Services(temp, dialogs, lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Dirty");
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            session.Apply("Rename", project => project with { Name = "Renamed" });

            // The user clicks X and answers Cancel: the editor stays and nothing else happens.
            window.Close();
            await StaRunner.WaitUntilAsync(() => dialogs.SaveQuestions.Count == 1);
            await Task.Delay(50);
            await StaRunner.DrainAsync();
            Assert.True(window.IsVisible);
            Assert.Equal(0, lifetime.ExitCount);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());

            // Later the user chooses "Close project" (the same command the menu runs) and discards: that is the launcher's way, not the exit.
            dialogs.SaveAnswer = SaveChoice.Discard;
            await window.ViewModel.CloseCommand.ExecuteAsync(null);
            await StaRunner.DrainAsync();

            Assert.False(window.IsVisible);
            Assert.Equal(0, lifetime.ExitCount);
            var launcher = WindowHelpers.FindWindow<LauncherWindow>();
            Assert.NotNull(launcher);
            launcher.Close();
        });
    }

    [Fact]
    public void Close_project_from_the_view_model_on_the_last_editor_shows_the_launcher()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Clean");
            windows.OpenEditor(session);

            // The menu item "Close project" runs the view-model's close command, not Window.Close.
            await EditorOf(windows).ViewModel.CloseCommand.ExecuteAsync(null);
            await StaRunner.DrainAsync();

            Assert.Empty(Application_Windows().OfType<EditorWindow>());
            Assert.NotNull(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(0, lifetime.ExitCount);
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();
        });
    }

    [Fact]
    public void An_editor_window_that_is_closed_after_the_exit_has_begun_does_not_ask_the_lifetime_to_exit_again()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Exiting");
            windows.OpenEditor(session);

            // Our own exit marks the flag before it asks the application to shut down, and Application.Shutdown then closes the windows: they must not ask for the exit a second time.
            windows.BeginExit();
            await CloseDirectlyAsync(EditorOf(windows));

            Assert.Equal(0, lifetime.ExitCount);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
        });
    }

    [Fact]
    public void A_direct_close_during_a_shutdown_asks_for_the_exit_once_and_the_exit_that_is_marked_afterwards_adds_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = (WpfWindowService)services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Shutdown");
            windows.OpenEditor(session);

            // The order of Application.Shutdown: the windows close (the last one asks for the exit: Application.Shutdown ignores a second request), then OnExit marks the exit.
            await CloseDirectlyAsync(EditorOf(windows));
            windows.BeginExit();
            await StaRunner.DrainAsync();

            Assert.Equal(1, lifetime.ExitCount);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
        });
    }

    [Fact]
    public void Closing_the_launcher_with_no_editor_open_exits_the_application()
    {
        StaRunner.Run(() =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            using var services = TestApp.Services(temp, lifetime: lifetime);
            var windows = services.GetRequiredService<IWindowService>();

            windows.ShowLauncher();
            WindowHelpers.FindWindow<LauncherWindow>()!.Close();

            Assert.Equal(1, lifetime.ExitCount);
        });
    }

    [Fact]
    public void Showing_the_launcher_twice_keeps_a_single_launcher()
    {
        StaRunner.Run(() =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();

            windows.ShowLauncher();
            var first = WindowHelpers.FindWindow<LauncherWindow>();
            windows.ShowLauncher();

            Assert.NotNull(first);
            Assert.Same(first, WindowHelpers.FindWindow<LauncherWindow>());
            first.Close();
        });
    }

    [Fact]
    public void Activating_the_editor_window_refreshes_the_view_model()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var services = TestApp.Services(temp);
            var windows = services.GetRequiredService<IWindowService>();

            // A game folder without Oxide.Core.dll: the patch run is disabled, and says why.
            var game = temp.Combine("game");
            Directory.CreateDirectory(game);
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Refresh", game);
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            var viewModel = (EditorViewModel)window.DataContext;
            Assert.NotNull(viewModel.PatchRun.DisabledReason);

            // The user copies the file in meanwhile and comes back to the window: nothing changes until the window is activated.
            await File.WriteAllBytesAsync(Path.Combine(game, "Oxide.Core.dll"), [1, 2, 3]);
            Assert.NotNull(viewModel.PatchRun.DisabledReason);

            RaiseActivated(window);

            Assert.Null(viewModel.PatchRun.DisabledReason);
            windows.CloseEditor(session);
        });
    }

    [Fact]
    public void Closing_the_editor_window_with_unsaved_changes_asks_and_cancel_keeps_it_open()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            var dialogs = new FakeDialogService { SaveAnswer = SaveChoice.Cancel };
            using var services = TestApp.Services(temp, dialogs, lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Dirty");
            windows.OpenEditor(session);
            var window = EditorOf(windows);
            session.Apply("Rename", project => project with { Name = "Renamed" });
            Assert.True(session.IsDirty);

            // The user closes the window: Closing is cancelled while the question is asked.
            window.Close();
            Assert.True(window.IsVisible);
            await StaRunner.WaitUntilAsync(() => dialogs.SaveQuestions.Count == 1);
            await Task.Delay(50);

            // Cancel: the editor stays, nothing else happens. The same close can be tried again (the flow is not stuck).
            Assert.True(window.IsVisible);
            Assert.Equal(["Renamed"], dialogs.SaveQuestions);
            Assert.Equal(0, lifetime.ExitCount);
            dialogs.SaveAnswer = SaveChoice.Discard;
            window.Close();
            await StaRunner.WaitUntilAsync(() => !window.IsVisible);

            // Discard: the window closed, the view-model was disposed and, it being the last editor, the application exits (no launcher).
            await StaRunner.DrainAsync();
            Assert.Equal(2, dialogs.SaveQuestions.Count);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(1, lifetime.ExitCount);
        });
    }

    [Fact]
    public void Closing_a_clean_editor_window_closes_it_without_asking()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            var lifetime = new FakeAppLifetime();
            var dialogs = new FakeDialogService();
            using var services = TestApp.Services(temp, dialogs, lifetime);
            var windows = services.GetRequiredService<IWindowService>();
            var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Clean");
            windows.OpenEditor(session);
            var window = EditorOf(windows);

            window.Close();
            await StaRunner.WaitUntilAsync(() => !window.IsVisible);

            await StaRunner.DrainAsync();
            Assert.Empty(dialogs.SaveQuestions);
            Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
            Assert.Equal(1, lifetime.ExitCount);
        });
    }
}
