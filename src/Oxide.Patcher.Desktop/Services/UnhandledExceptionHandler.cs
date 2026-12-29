using Microsoft.Extensions.Logging;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The safety net for exceptions nobody handled (a view-model exception that escaped an async command, a crash on a background thread, a task nobody awaited): every one is
/// logged with its full exception, and the user gets <b>one</b> dialog with the message and the path of the log file. While that dialog is open further exceptions are only logged,
/// so that a failure that repeats cannot bury the user in dialogs. Never throws: a dialog that cannot be shown is logged.
/// </summary>
/// <param name="log">Where the exceptions are logged.</param>
/// <param name="dialogs">Shows the dialog (it marshals to the UI thread itself, so this can be called from any thread).</param>
/// <param name="logFilePath">The path of the log file the message points to.</param>
internal sealed class UnhandledExceptionHandler(ILogger log, IDialogService dialogs, Func<string> logFilePath)
{
    private const int _maxMessageLength = 600;

    private int _dialogOpen;

    /// <summary>
    /// Logs <paramref name="exception"/> and shows the dialog unless one is open already.
    /// </summary>
    /// <param name="exception">What was thrown.</param>
    /// <param name="source">Where it came from, for the log ("the UI thread", "a background task").</param>
    /// <param name="isTerminating">True when the runtime ends the process after this (a crash on a background thread); the dialog then says that the application has to close.</param>
    /// <returns>A task that completes when the dialog was closed, or at once when no dialog was shown.</returns>
    public Task ReportAsync(Exception exception, string source, bool isTerminating = false)
    {
        ArgumentNullException.ThrowIfNull(exception);

        log.LogError(exception, "Unhandled exception on {Source}.", source);

        if (Interlocked.CompareExchange(ref _dialogOpen, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return ShowAsync(exception, isTerminating);
    }

    private async Task ShowAsync(Exception exception, bool isTerminating)
    {
        try
        {
            await dialogs.ShowErrorAsync(
                isTerminating ? "Oxide Patcher has to close" : "Something went wrong",
                Describe(exception, isTerminating, logFilePath()));
        }
#pragma warning disable CA1031 // A failing safety net must not fail again: whatever stopped the dialog is logged.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            log.LogError(ex, "The error dialog could not be shown.");
        }
        finally
        {
            Volatile.Write(ref _dialogOpen, 0);
        }
    }

    private static string Describe(Exception exception, bool isTerminating, string logPath)
    {
        var message = exception.Message.Length > _maxMessageLength ? exception.Message[.._maxMessageLength] + "..." : exception.Message;
        var consequence = isTerminating
            ? "Oxide Patcher has to close."
            : "Oxide Patcher keeps running. If something looks wrong, save your work and restart it.";
        var where = string.IsNullOrWhiteSpace(logPath) ? string.Empty : $"{Environment.NewLine}{Environment.NewLine}The details were written to the log file:{Environment.NewLine}{logPath}";

        return $"Something unexpected happened:{Environment.NewLine}{Environment.NewLine}{message}{where}{Environment.NewLine}{Environment.NewLine}{consequence}";
    }
}
