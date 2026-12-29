using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.Desktop.Logging;
using Oxide.Patcher.Desktop.Services;

namespace Oxide.Patcher.Desktop;

/// <summary>
/// The WPF application and composition root. <see cref="OnStartup"/> builds and starts the generic host (the container lives as long as this instance), installs the handlers
/// of unhandled exceptions and shows the launcher, or opens the project whose path is the first command-line argument. <see cref="OnExit"/> disposes the host without
/// blocking the UI thread for long.
/// </summary>
public partial class App
{
    private static readonly TimeSpan _hostDisposeTimeout = TimeSpan.FromSeconds(3);

    // How long a crash on another thread waits for the user to read the dialog before the runtime goes on and ends the process.
    private static readonly TimeSpan _fatalDialogWait = TimeSpan.FromSeconds(60);

    private IHost? _host;
    private UnhandledExceptionHandler? _unhandled;
    private ILogger? _log;

    /// <summary>
    /// Builds the generic host with every service the desktop application needs, without starting it. Call it on the UI thread.
    /// </summary>
    /// <param name="paths">Where the settings and the logs go; null uses the user's folders (or the environment variables that replace them).</param>
    /// <param name="dispatcher">The UI thread's dispatcher; null uses the current thread's.</param>
    /// <returns>The built host.</returns>
    internal static IHost BuildHost(WindowsAppPaths? paths = null, Dispatcher? dispatcher = null)
    {
        paths ??= new WindowsAppPaths();

        // No arguments for the host: they are not host settings (the first one is a project path, handled by the StartupCoordinator).
        var builder = Host.CreateApplicationBuilder();
        var fileLog = new RollingFileLoggerProvider(paths.LogsDirectory, TimeProvider.System);
        builder.Logging.ClearProviders();
        builder.Logging.AddDebug();
        builder.Logging.AddProvider(fileLog);
        builder.Services.AddSingleton(fileLog);
        builder.Services.AddSingleton<IAppPaths>(paths);
        // Before AddPatcherApp, which registers a clipboard that cannot copy only when the host has none (TryAdd).
        builder.Services.AddSingleton<IClipboardService, WpfClipboardService>();
        builder.Services.AddPatcherApp();
        builder.Services.AddDesktopShell(dispatcher ?? Dispatcher.CurrentDispatcher);

        return builder.Build();
    }

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Subscribed first, so that later failures reach them; they do nothing until the handler exists, and HostStarter reports a failure of the start itself.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        _host = HostStarter.TryStart(
            static () => BuildHost(),
            LogStartupFailure,
            static (title, text) => MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Error));
        if (_host is null)
        {
            Shutdown(1);

            return;
        }

        _log = _host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<App>();
        _unhandled = _host.Services.GetRequiredService<UnhandledExceptionHandler>();
        _log.LogInformation("Oxide Patcher started.");
        _ = StartAsync(_host.Services, e.Args);
    }

    /// <summary>
    /// Cancels the end of the Windows session while an editor has unsaved changes or is patching, and brings that editor to the front.
    /// WPF would otherwise close the windows whatever their <c>Closing</c> says.
    /// </summary>
    /// <param name="e">The event arguments; <see cref="CancelEventArgs.Cancel"/> is set when an editor has unsaved changes or is patching.</param>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        base.OnSessionEnding(e);
        if (_host?.Services.GetService<IWindowService>() is WpfWindowService windows && windows.PrepareSessionEnd())
        {
            e.Cancel = true;
        }
    }

    // From now on a launcher that is waiting to be shown is dropped. Needs the host: call it before OnExit lets go of it.
    private void BeginExit() => (_host?.Services.GetService<IWindowService>() as WpfWindowService)?.BeginExit();

    // Writes the failure of the start to the log, best effort; the settings folder may be what failed, so the logs folder is worked out again and falls back to the temp folder.
    private static string? LogStartupFailure(Exception exception)
    {
        string directory;
        try
        {
            directory = new WindowsAppPaths().LogsDirectory;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            directory = Path.Combine(Path.GetTempPath(), "Oxide.Patcher", "logs");
        }

        using var provider = new RollingFileLoggerProvider(directory, TimeProvider.System);
        provider.CreateLogger("Oxide.Patcher.Startup").LogCritical(exception, "Oxide Patcher could not start.");

        return File.Exists(provider.CurrentFilePath) ? provider.CurrentFilePath : null;
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        // Marked first, while the host still exists: a launcher that a closing editor has already posted re-checks this flag and is dropped.
        BeginExit();

        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (_host is { } host && _log is { } log)
        {
            log.LogInformation("Oxide Patcher is exiting.");
            _ = HostShutdown.DisposeWithTimeout(host, _hostDisposeTimeout, log);
        }

        _host = null;
        base.OnExit(e);
    }

    private async Task StartAsync(IServiceProvider services, string[] args)
    {
        try
        {
            await services.GetRequiredService<StartupCoordinator>().RunAsync(args);
        }
#pragma warning disable CA1031 // The safety net of the start: whatever went wrong is shown once and the application ends instead of running without a window.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await _unhandled!.ReportAsync(ex, "startup", isTerminating: true);
            Shutdown(1);
        }
    }

    // A view-model exception that escaped an async command: shown once, logged, and the application keeps running.
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_unhandled is null)
        {
            return;
        }

        e.Handled = true;
        _ = _unhandled?.ReportAsync(e.Exception, "the UI thread");
    }

    // A crash on another thread cannot be cancelled: log it, and give the user a chance to read the dialog before the runtime ends the process.
    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var exception = e.ExceptionObject as Exception ?? new InvalidOperationException("An unhandled exception of unknown type: " + e.ExceptionObject);
        var shown = _unhandled?.ReportAsync(exception, "a background thread", e.IsTerminating);
        if (e.IsTerminating && shown is not null)
        {
            _ = shown.Wait(_fatalDialogWait);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        var flat = e.Exception.Flatten();
        _ = _unhandled?.ReportAsync(flat.InnerExceptions.Count == 1 ? flat.InnerExceptions[0] : flat, "a background task");
    }
}
