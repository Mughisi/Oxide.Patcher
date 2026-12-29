using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// Runs a test body on a dedicated STA thread (WPF needs one; xunit's worker threads are MTA) and shuts the thread's dispatcher down afterwards, so nothing outlives the test.
/// A body that does not finish within <see cref="Timeout"/> fails the test instead of hanging the run (the thread is a background thread, so it cannot keep the process alive).
/// </summary>
internal static class StaRunner
{
    /// <summary>
    /// How long a body may take when the test does not give it longer.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs <paramref name="body"/> on a new STA thread and rethrows its exception, if any, on the caller.
    /// </summary>
    /// <param name="body">The test.</param>
    /// <param name="limit">How long the body may take; <see cref="Timeout"/> when omitted.</param>
    public static void Run(Action body, TimeSpan? limit = null)
    {
        ArgumentNullException.ThrowIfNull(body);

        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
            finally
            {
                // Drains what the body queued, then ends the dispatcher of this thread.
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
            Name = "STA test thread",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var allowed = limit ?? Timeout;
        if (!thread.Join(allowed))
        {
            throw new TimeoutException($"The STA test did not finish within {allowed.TotalSeconds:0} seconds.");
        }

        failure?.Throw();
    }

    /// <summary>
    /// Runs an asynchronous <paramref name="body"/> on a new STA thread that pumps its dispatcher until the body has finished, so that continuations resume on the UI thread
    /// like they do in the application. Rethrows the body's exception on the caller.
    /// </summary>
    /// <param name="body">The test.</param>
    /// <param name="limit">How long the body may take; <see cref="Timeout"/> when omitted.</param>
    public static void RunAsync(Func<Task> body, TimeSpan? limit = null)
    {
        ArgumentNullException.ThrowIfNull(body);

        Run(() =>
        {
            ExceptionDispatchInfo? failure = null;
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await body();
                }
                catch (Exception exception)
                {
                    failure = ExceptionDispatchInfo.Capture(exception);
                }
                finally
                {
                    frame.Continue = false;
                }
            });
            Dispatcher.PushFrame(frame);
            failure?.Throw();
        }, limit);
    }

    /// <summary>
    /// Lets the dispatcher run its queued work until <paramref name="condition"/> is true; fails after <paramref name="timeout"/> (5 seconds when omitted).
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(condition);

        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The condition did not become true in time.");
            }

            await Dispatcher.Yield(DispatcherPriority.Background);
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// Lets the dispatcher run everything that is queued at Background priority or above (work a service posted for later), then returns.
    /// </summary>
    public static async Task DrainAsync() => await Dispatcher.CurrentDispatcher.InvokeAsync(static () => { }, DispatcherPriority.ContextIdle);
}
