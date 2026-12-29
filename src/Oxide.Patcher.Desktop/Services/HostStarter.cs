using Microsoft.Extensions.Hosting;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Builds and starts the generic host, and when that fails tells the user instead of letting the application die silently. At this point the application's own dialog service does not
/// exist (it lives in the host that failed), so the report is a plain message box supplied by the caller.
/// </summary>
internal static class HostStarter
{
    /// <summary>
    /// Builds and starts the host. A failure (a bad settings folder, a missing service, a host that cannot start) is written to the log, shown with <paramref name="showMessage"/> and
    /// ends in null; a host that was built but did not start is disposed. Never throws: a failing log writer or message box is ignored.
    /// </summary>
    /// <param name="build">Builds the host (it may throw).</param>
    /// <param name="logFailure">Writes the exception to a log, best effort; returns the path of the log file, or null when there is none.</param>
    /// <param name="showMessage">Shows a title and a text to the user (a message box).</param>
    /// <returns>The started host; null when the start failed (the caller ends the application).</returns>
    public static IHost? TryStart(Func<IHost> build, Func<Exception, string?> logFailure, Action<string, string> showMessage)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(logFailure);
        ArgumentNullException.ThrowIfNull(showMessage);

        IHost? host = null;
        try
        {
            host = build();
            host.Start();

            return host;
        }
#pragma warning disable CA1031 // The last safety net of the start: whatever failed is reported, and the caller ends the application.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Dispose(host);
            Report(ex, logFailure, showMessage);

            return null;
        }
    }

    private static void Dispose(IHost? host)
    {
        try
        {
            host?.Dispose();
        }
#pragma warning disable CA1031 // Disposing a host that failed to start must not hide the failure that matters.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static void Report(Exception exception, Func<Exception, string?> logFailure, Action<string, string> showMessage)
    {
        string? logPath = null;
        try
        {
            logPath = logFailure(exception);
        }
#pragma warning disable CA1031 // A log that cannot be written is no reason to stay silent.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        var where = string.IsNullOrWhiteSpace(logPath) ? string.Empty : $"{Environment.NewLine}{Environment.NewLine}The details were written to the log file:{Environment.NewLine}{logPath}";
        try
        {
            showMessage("Oxide Patcher cannot start", $"Oxide Patcher could not start:{Environment.NewLine}{Environment.NewLine}{exception.Message}{where}");
        }
#pragma warning disable CA1031 // Nothing is left to tell the user with.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
