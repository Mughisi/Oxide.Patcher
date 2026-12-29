using Microsoft.Extensions.Logging;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Disposes the generic host off the UI thread. A service can take a moment to dispose (the game assembly service waits for a read that is running), and the UI thread must not hang
/// on it when the user closes the application: the caller waits a short time, and when the host is still not disposed the exit goes on without it.
/// </summary>
internal static class HostShutdown
{
    /// <summary>
    /// Disposes <paramref name="host"/> on a thread-pool thread and waits at most <paramref name="timeout"/>.
    /// </summary>
    /// <param name="host">What to dispose.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="log">Receives a warning when the wait ran out and the error when the disposal threw.</param>
    /// <returns>True when the host was disposed in time (an exception while disposing counts as done and is logged); false when the timeout passed.</returns>
    public static bool DisposeWithTimeout(IDisposable host, TimeSpan timeout, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(log);

        var disposal = Task.Run(host.Dispose);
        try
        {
            if (disposal.Wait(timeout))
            {
                return true;
            }
        }
        catch (AggregateException ex)
        {
            log.LogError(ex.InnerException ?? ex, "Disposing the host failed.");

            return true;
        }

        log.LogWarning("Disposing the host took longer than {Timeout}; Oxide Patcher exits without waiting for it.", timeout);

        // The disposal goes on in the background; whatever it throws later is logged instead of surfacing as an unobserved task exception.
        _ = disposal.ContinueWith(
            task => log.LogError(task.Exception!.GetBaseException(), "Disposing the host failed after the exit went on."),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);

        return false;
    }
}
