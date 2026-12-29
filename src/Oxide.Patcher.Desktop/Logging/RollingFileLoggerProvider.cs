using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Oxide.Patcher.Desktop.Logging;

/// <summary>
/// Writes log messages to a text file in a folder, one file per day (<c>oxide-patcher-2026-12-21.log</c>), and keeps the newest few. A message that cannot be written (the disk is
/// full, the folder is read-only, another process holds the file) is dropped: logging must never be the reason the application fails. Thread-safe.
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private const string _prefix = "oxide-patcher-";
    private const string _extension = ".log";

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly int _retainedFiles;
    private readonly Lock _gate = new();
    private bool _disposed;
    private bool _pruned;

    /// <summary>
    /// Creates the provider; the folder and the file are created when the first message is written.
    /// </summary>
    /// <param name="directory">The folder of the log files.</param>
    /// <param name="time">The clock that decides the file of a message.</param>
    /// <param name="retainedFiles">How many daily files are kept (the oldest are deleted when the first message of a run is written).</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retainedFiles"/> is less than 1.</exception>
    public RollingFileLoggerProvider(string directory, TimeProvider time, int retainedFiles = 7)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(retainedFiles, 1);

        _directory = directory;
        _time = time;
        _retainedFiles = retainedFiles;
    }

    /// <summary>
    /// The file a message written now goes to. It may not exist yet.
    /// </summary>
    public string CurrentFilePath => Path.Combine(_directory, FileNameFor(_time.GetLocalNow()));

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        ArgumentNullException.ThrowIfNull(categoryName);

        return new FileLogger(this, categoryName);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private static string FileNameFor(DateTimeOffset local) => _prefix + local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + _extension;

    private void Write(string line)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_directory);
                File.AppendAllText(CurrentFilePath, line, Encoding.UTF8);
                if (!_pruned)
                {
                    _pruned = true;
                    Prune();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Dropped on purpose: see the type's remarks.
            }
        }
    }

    // The names sort by date, so the oldest are the first ones.
    private void Prune()
    {
        var files = Directory.GetFiles(_directory, _prefix + "*" + _extension).Order(StringComparer.Ordinal).ToList();
        foreach (var old in files.Take(Math.Max(0, files.Count - _retainedFiles)))
        {
            try
            {
                File.Delete(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file in use stays; the next run tries again.
            }
        }
    }

    private sealed class FileLogger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (!IsEnabled(logLevel))
            {
                return;
            }

            var builder = new StringBuilder();
            builder.Append(owner._time.GetLocalNow().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(' ').Append(Short(logLevel)).Append(' ').Append(category).Append(": ").AppendLine(formatter(state, exception));
            if (exception is not null)
            {
                builder.AppendLine(exception.ToString());
            }

            owner.Write(builder.ToString());
        }

        private static string Short(LogLevel level) => level switch
        {
            LogLevel.Trace => "TRCE",
            LogLevel.Debug => "DBUG",
            LogLevel.Information => "INFO",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "FAIL",
            LogLevel.Critical => "CRIT",
            _ => "????",
        };
    }
}
