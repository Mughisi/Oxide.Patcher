using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.Desktop.Logging;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The safety net for unhandled exceptions, the shutdown of the host, the log file and the paths of the application's folders.
/// </summary>
public class ErrorHandlingTests
{
    private const string _logPath = @"C:\logs\oxide-patcher-2026-12-21.log";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_handler_logs_every_exception_and_shows_exactly_one_dialog_while_it_is_open()
    {
        var log = new ListLogger();
        var open = new TaskCompletionSource();
        var dialogs = new FakeDialogService { ErrorGate = open.Task };
        var handler = new UnhandledExceptionHandler(log, dialogs, () => _logPath);

        var first = handler.ReportAsync(new InvalidOperationException("first problem"), "the UI thread");
        var second = handler.ReportAsync(new IOException("second problem"), "a background task");

        // Both are logged with their full exception; one dialog is open and the second exception only went to the log.
        Assert.Equal(2, log.Entries.Count(static entry => entry.Level == LogLevel.Error));
        Assert.Contains(log.Entries, static entry => entry.Exception is InvalidOperationException { Message: "first problem" });
        Assert.Contains(log.Entries, static entry => entry.Exception is IOException { Message: "second problem" });
        var (title, message) = Assert.Single(dialogs.Errors);
        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.Contains("first problem", message, StringComparison.Ordinal);
        Assert.Contains(_logPath, message, StringComparison.Ordinal);
        Assert.True(second.IsCompleted);
        Assert.False(first.IsCompleted);

        // When the dialog is closed the next exception shows a dialog again.
        open.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5), Token);
        await handler.ReportAsync(new TimeoutException("third problem"), "the UI thread").WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(2, dialogs.Errors.Count);
        Assert.Contains("third problem", dialogs.Errors[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_dialog_of_a_fatal_error_says_the_application_has_to_close_and_one_that_is_not_says_it_goes_on()
    {
        var dialogs = new FakeDialogService();
        var handler = new UnhandledExceptionHandler(new ListLogger(), dialogs, () => _logPath);

        await handler.ReportAsync(new InvalidOperationException("a"), "the UI thread", isTerminating: false);
        await handler.ReportAsync(new InvalidOperationException("b"), "a background thread", isTerminating: true);

        Assert.Contains("keeps running", dialogs.Errors[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("has to close", dialogs.Errors[1].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_dialog_that_fails_is_logged_and_does_not_block_later_dialogs()
    {
        var log = new ListLogger();
        var dialogs = new FakeDialogService { ErrorGate = Task.FromException(new InvalidOperationException("no window")) };
        var handler = new UnhandledExceptionHandler(log, dialogs, () => _logPath);

        await handler.ReportAsync(new IOException("original"), "the UI thread");
        dialogs.ErrorGate = null;
        await handler.ReportAsync(new IOException("again"), "the UI thread");

        Assert.Contains(log.Entries, static entry => entry.Exception is InvalidOperationException { Message: "no window" });
        Assert.Equal(2, dialogs.Errors.Count);
    }

    [Fact]
    public void Disposing_the_host_runs_off_the_calling_thread_and_returns_when_it_is_done()
    {
        var log = new ListLogger();
        var host = new RecordingDisposable();

        var completed = HostShutdown.DisposeWithTimeout(host, TimeSpan.FromSeconds(5), log);

        Assert.True(completed);
        Assert.Equal(1, host.Disposed);
        Assert.NotEqual(Environment.CurrentManagedThreadId, host.ThreadId);
        Assert.DoesNotContain(log.Entries, static entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public void A_host_that_takes_too_long_to_dispose_is_logged_and_the_exit_goes_on()
    {
        var log = new ListLogger();
        using var release = new ManualResetEventSlim();
        var host = new RecordingDisposable { Block = release };

        var completed = HostShutdown.DisposeWithTimeout(host, TimeSpan.FromMilliseconds(100), log);

        Assert.False(completed);
        var warning = Assert.Single(log.Entries, static entry => entry.Level == LogLevel.Warning);
        Assert.Contains("took longer", warning.Message, StringComparison.Ordinal);
        release.Set();
    }

    [Fact]
    public void A_host_that_throws_while_disposing_is_logged()
    {
        var log = new ListLogger();
        var host = new RecordingDisposable { Throw = new IOException("locked") };

        var completed = HostShutdown.DisposeWithTimeout(host, TimeSpan.FromSeconds(5), log);

        Assert.True(completed);
        Assert.Contains(log.Entries, static entry => entry.Level == LogLevel.Error && entry.Exception is IOException { Message: "locked" });
    }

    [Fact]
    public async Task The_file_logger_writes_messages_with_the_full_exception_to_a_daily_file()
    {
        using var temp = new TempDirectory();
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 9, 30, 15, TimeSpan.Zero));
        using var provider = new RollingFileLoggerProvider(temp.Combine("logs"), clock);
        var logger = provider.CreateLogger("Test");

        var failure = new InvalidOperationException("outer", new IOException("inner"));
        logger.LogInformation("Started Oxide");
        logger.LogError(failure, "It failed");

        Assert.Equal(temp.Combine("logs", "oxide-patcher-2026-12-21.log"), provider.CurrentFilePath);
        var text = await File.ReadAllTextAsync(provider.CurrentFilePath, Token);
        Assert.Contains("INFO Test: Started Oxide", text, StringComparison.Ordinal);
        Assert.Contains("FAIL Test: It failed", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: outer", text, StringComparison.Ordinal);
        Assert.Contains("IOException: inner", text, StringComparison.Ordinal);

        // The next day writes to a new file.
        clock.Now = clock.Now.AddDays(1);
        logger.LogInformation("Next day");
        Assert.Contains("Next day", await File.ReadAllTextAsync(temp.Combine("logs", "oxide-patcher-2026-12-22.log"), Token), StringComparison.Ordinal);
    }

    [Fact]
    public void The_file_logger_keeps_only_the_newest_files_and_never_throws()
    {
        using var temp = new TempDirectory();
        var logs = temp.Combine("logs");
        Directory.CreateDirectory(logs);
        foreach (var day in new[] { "2026-12-01", "2026-12-02", "2026-12-03", "2026-12-04" })
        {
            File.WriteAllText(Path.Combine(logs, $"oxide-patcher-{day}.log"), "old");
        }

        File.WriteAllText(Path.Combine(logs, "notes.txt"), "not a log");
        var clock = new FixedClock(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));
        using var provider = new RollingFileLoggerProvider(logs, clock, retainedFiles: 3);

        provider.CreateLogger("Test").LogInformation("Hello");

        Assert.Equal(
            ["notes.txt", "oxide-patcher-2026-12-03.log", "oxide-patcher-2026-12-04.log", "oxide-patcher-2026-12-21.log"],
            Directory.GetFiles(logs).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A folder that cannot be created (a file is in the way) drops the message instead of throwing.
        var blocked = temp.Combine("blocked");
        File.WriteAllText(blocked, "a file");
        using var broken = new RollingFileLoggerProvider(Path.Combine(blocked, "logs"), clock);
        var ignored = new InvalidOperationException("ignored");
        broken.CreateLogger("Test").LogError(ignored, "dropped");
    }

    [Fact]
    public void The_paths_default_to_the_user_folders_and_the_environment_variables_replace_them()
    {
        var defaults = new WindowsAppPaths(static _ => null, static folder => folder == Environment.SpecialFolder.ApplicationData ? @"C:\Users\u\AppData\Roaming" : @"C:\Users\u\AppData\Local");
        Assert.Equal(@"C:\Users\u\AppData\Roaming\Oxide.Patcher", defaults.SettingsDirectory);
        Assert.Equal(@"C:\Users\u\AppData\Local\Oxide.Patcher\logs", defaults.LogsDirectory);

        using var temp = new TempDirectory();
        var replaced = new WindowsAppPaths(
            name => name == "OXIDE_PATCHER_SETTINGS" ? temp.Combine("s") : name == "OXIDE_PATCHER_LOGS" ? " " + temp.Combine("l") + " " : null,
            static _ => throw new InvalidOperationException("not needed"));
        Assert.Equal(temp.Combine("s"), replaced.SettingsDirectory);
        Assert.Equal(temp.Combine("l"), replaced.LogsDirectory);

        // The real constructor reads the real folders without creating anything.
        var real = new WindowsAppPaths(static _ => null, Environment.GetFolderPath);
        Assert.EndsWith("Oxide.Patcher", real.SettingsDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_while_building_the_host_is_logged_shown_in_a_message_box_and_ends_the_start()
    {
        Exception? logged = null;
        var shown = new List<(string Title, string Text)>();

        var host = HostStarter.TryStart(
            () => throw new IOException("the settings folder is not usable"),
            ex =>
            {
                logged = ex;

                return _logPath;
            },
            (title, text) => shown.Add((title, text)));

        Assert.Null(host);
        Assert.IsType<IOException>(logged);
        var (title, text) = Assert.Single(shown);
        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.Contains("the settings folder is not usable", text, StringComparison.Ordinal);
        Assert.Contains(_logPath, text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_bad_settings_folder_variable_is_a_start_failure_with_a_message_not_a_crash()
    {
        var shown = new List<string>();

        var host = HostStarter.TryStart(
            () => App.BuildHost(new WindowsAppPaths(static name => name == WindowsAppPaths.SettingsVariable ? "bad\0folder" : null, Environment.GetFolderPath)),
            static _ => null,
            (_, text) => shown.Add(text));

        Assert.Null(host);
        Assert.Single(shown);
        Assert.DoesNotContain("log file", shown[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_host_that_fails_to_start_is_disposed_and_reported()
    {
        var failing = new FailingHost();
        var shown = new List<string>();

        var host = HostStarter.TryStart(() => failing, static _ => null, (_, text) => shown.Add(text));

        Assert.Null(host);
        Assert.Equal(1, failing.Disposed);
        Assert.Contains("cannot start", Assert.Single(shown), StringComparison.Ordinal);
    }

    [Fact]
    public void A_started_host_is_returned_and_nothing_is_shown_and_a_failing_reporter_does_not_throw()
    {
        var shown = new List<string>();
        using var temp = new TempDirectory();
        var host = HostStarter.TryStart(() => Host.CreateApplicationBuilder().Build(), static _ => null, (_, text) => shown.Add(text));
        Assert.NotNull(host);
        Assert.Empty(shown);
        host.Dispose();

        // A log writer or a message box that throws must not turn the report into another crash.
        Assert.Null(HostStarter.TryStart(
            () => throw new InvalidOperationException("boom"),
            static _ => throw new IOException("log is read-only"),
            static (_, _) => throw new InvalidOperationException("no desktop")));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class RecordingDisposable : IDisposable
    {
        public int Disposed { get; private set; }

        public int ThreadId { get; private set; }

        public ManualResetEventSlim? Block { get; init; }

        public Exception? Throw { get; init; }

        public void Dispose()
        {
            ThreadId = Environment.CurrentManagedThreadId;
            Disposed++;
            Block?.Wait(TimeSpan.FromSeconds(10));
            if (Throw is not null)
            {
                throw Throw;
            }
        }
    }

    private sealed class FailingHost : IHost
    {
        public int Disposed { get; private set; }

        public IServiceProvider Services => throw new NotSupportedException();

        public Task StartAsync(CancellationToken cancellationToken) => Task.FromException(new InvalidOperationException("cannot start"));

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => Disposed++;
    }
}
