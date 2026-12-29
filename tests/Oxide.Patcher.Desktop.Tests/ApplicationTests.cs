using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Starts the application the way <c>Main</c> does, on an STA thread, without the user's machine state. It creates the process' only <see cref="Application"/> and shuts it down,
/// after which no window can be created in this process: it runs after all other tests (<see cref="ApplicationLastOrderer"/>).
/// </summary>
public class ApplicationTests
{
    [Fact]
    public void The_application_starts_and_shows_a_window_on_an_STA_thread()
    {
        // The application starts itself on the first message the dispatcher pumps (OnStartup runs with the real services, like in production), so the folders it uses are the
        // environment variables of the process: set before the Application exists, restored after.
        using var temp = new TempDirectory();
        var settings = Environment.GetEnvironmentVariable(WindowsAppPaths.SettingsVariable);
        var logs = Environment.GetEnvironmentVariable(WindowsAppPaths.LogsVariable);
        Environment.SetEnvironmentVariable(WindowsAppPaths.SettingsVariable, temp.Combine("settings"));
        Environment.SetEnvironmentVariable(WindowsAppPaths.LogsVariable, temp.Combine("logs"));
        try
        {
            // Longer than the other tests: it starts the whole application, which is slow on a machine that also builds.
            StaRunner.RunAsync(() => RunApplicationAsync(temp), TimeSpan.FromSeconds(90));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WindowsAppPaths.SettingsVariable, settings);
            Environment.SetEnvironmentVariable(WindowsAppPaths.LogsVariable, logs);
        }
    }

    private static async Task RunApplicationAsync(TempDirectory temp)
    {
        Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());

        // One Application per process: this is the only test that creates it.
        var app = new App();
        app.InitializeComponent();

        // OnStartup runs from the dispatcher: the host of the application exists once it has.
        var hostField = typeof(App).GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await StaRunner.WaitUntilAsync(() => hostField.GetValue(app) is not null);
        var host = (IHost)hostField.GetValue(app)!;

        // The test runner's own command-line arguments are the "project path" of this start: opening it fails, which shows the launcher and an error dialog naming the file.
        // A runner without arguments shows no dialog. Either way the user's answer is OK.
        try
        {
            await StaRunner.WaitUntilAsync(static () => WindowHelpers.FindWindow<Oxide.Patcher.Desktop.Views.Dialogs.MessageDialog>() is not null, TimeSpan.FromSeconds(2));
            WindowHelpers.Click(WindowHelpers.ButtonLabelled(WindowHelpers.FindWindow<Oxide.Patcher.Desktop.Views.Dialogs.MessageDialog>()!, "OK"));
        }
        catch (TimeoutException)
        {
        }

        // The click is only queued (UI Automation posts it at input priority), so the test waits until the dialog is gone. The steps below close the launcher that owns the dialog, and
        // WPF does not end the modal loop of a dialog that goes with its owner: the loop stays on the stack of this thread and the test can never finish.
        await StaRunner.WaitUntilAsync(static () => WindowHelpers.FindWindow<Oxide.Patcher.Desktop.Views.Dialogs.MessageDialog>() is null);

        var window = host.Services.GetRequiredService<LauncherWindow>();
        Assert.IsAssignableFrom<Window>(window);
        Assert.False(string.IsNullOrWhiteSpace(window.Title));
        window.Show();
        Assert.True(window.IsVisible);

        // The built-in Fluent theme in dark mode is in effect (the window itself is drawn over a system backdrop,
        // so its Background is transparent; the theme's application background brush is what is dark).
#pragma warning disable WPF0001 // ThemeMode is experimental in .NET 10; this test pins the use of it.
        Assert.Equal(ThemeMode.Dark, app.ThemeMode);
#pragma warning restore WPF0001
        var background = Assert.IsType<SolidColorBrush>(window.TryFindResource("ApplicationBackgroundBrush")).Color;
        Assert.True(background.R + background.G + background.B < 3 * 128, $"Application background {background} is not dark.");

        // The application's own dictionary is merged next to it: the views find its keys through the application.
        Assert.IsType<SolidColorBrush>(window.TryFindResource("Brush.Surface"));
        Assert.IsType<FontFamily>(window.TryFindResource("Font.Mono"));

        // The windows end the application explicitly (the launcher closes when an editor opens).
        Assert.Equal(ShutdownMode.OnExplicitShutdown, app.ShutdownMode);
        window.Close();

        // The end of the Windows session (logoff, shutdown): held back while an editor has unsaved changes, allowed otherwise. The application's own SessionEnding override runs
        // against the window service of its host.
        var windows = host.Services.GetRequiredService<IWindowService>();
        var session = await TestApp.OpenSessionAsync(temp.Combine("p"), "Unsaved work");
        windows.OpenEditor(session);
        session.Apply("Rename", project => project with { Name = "Renamed" });
        Assert.True(SessionEndingCancelled(app), "A session end with unsaved changes must be cancelled.");
        session.Undo();
        Assert.False(SessionEndingCancelled(app), "A session end with nothing unsaved must go ahead.");

        // What Application.Shutdown() does to windows whose Closing is cancelled (the editor window cancels it to ask first): it closes them anyway, which is why our own code only
        // calls Shutdown when no editor is open, and why the exit flag stops the launcher from being shown again while the editors go.
        var events = new List<string>();
        var probe = new Window { Width = 200, Height = 100 };
        probe.Closing += (_, e) =>
        {
            events.Add("closing");
            e.Cancel = true;
        };
        probe.Closed += (_, _) => events.Add("closed");
        probe.Show();
        var surfaced = new List<Exception>();
        Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
        {
            surfaced.Add(e.Exception);
            e.Handled = true;
        };
        app.Shutdown();

        // The shutdown completes on the dispatcher; until it has, Application.Current stays set and would disturb the tests that follow (they run in this process).
        await StaRunner.WaitUntilAsync(static () => Application.Current is null);

        TestContext.Current.TestOutputHelper?.WriteLine("Shutdown order: " + string.Join(", ", events));
        Assert.Contains("closed", events);
        Assert.Empty(surfaced);
        Assert.Null(WindowHelpers.FindWindow<LauncherWindow>());
    }

    // Raises the protected Application.SessionEnding the way Windows does (the event arguments have no public constructor).
    private static bool SessionEndingCancelled(App app)
    {
        var args = (SessionEndingCancelEventArgs)Activator.CreateInstance(typeof(SessionEndingCancelEventArgs), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [ReasonSessionEnding.Logoff], null)!;
        typeof(Application).GetMethod("OnSessionEnding", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, [args]);

        return args.Cancel;
    }
}
