using System.Windows.Threading;

namespace Oxide.Patcher.Desktop;

/// <summary>
/// Runs work on the UI thread: the services of the desktop application can be called from any thread and use this to reach the windows. An instance belongs to one
/// dispatcher; the composition root creates it on the UI thread. Code that is already on the UI thread runs inline, so a call from the UI thread does not queue behind
/// its own caller.
/// </summary>
internal sealed class MainThread(Dispatcher dispatcher)
{
    private readonly Dispatcher _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

    /// <summary>
    /// True when the caller is on the UI thread.
    /// </summary>
    public bool IsOnMainThread => _dispatcher.CheckAccess();

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread and waits for it (inline when the caller is on it).
    /// </summary>
    /// <param name="action">What to run.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
    public void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (IsOnMainThread)
        {
            action();
        }
        else
        {
            _dispatcher.Invoke(action);
        }
    }

    /// <summary>
    /// Runs <paramref name="function"/> on the UI thread, waits for it and returns its result (inline when the caller is on it).
    /// </summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="function">What to run.</param>
    /// <returns>What <paramref name="function"/> returned.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="function"/> is null.</exception>
    public T Run<T>(Func<T> function)
    {
        ArgumentNullException.ThrowIfNull(function);

        return IsOnMainThread ? function() : _dispatcher.Invoke(function);
    }

    /// <summary>
    /// Queues <paramref name="action"/> on the UI thread at Background priority, whatever thread the caller is on, and returns at once: it runs after the work that is queued now.
    /// A dispatcher that has been shut down drops it.
    /// </summary>
    /// <param name="action">What to run.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
    public void PostBackground(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread without blocking the caller; the task completes when it has run (at once when the caller is on the UI thread).
    /// </summary>
    /// <param name="action">What to run.</param>
    /// <returns>A task that completes when the action has run, or faults with its exception.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
    public ValueTask RunAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (IsOnMainThread)
        {
            action();

            return ValueTask.CompletedTask;
        }

        return new ValueTask(_dispatcher.InvokeAsync(action).Task);
    }

    /// <summary>
    /// Runs <paramref name="function"/> on the UI thread without blocking the caller and returns its result (at once when the caller is on the UI thread).
    /// </summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="function">What to run.</param>
    /// <returns>A task with what <paramref name="function"/> returned, or faulted with its exception.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="function"/> is null.</exception>
    public ValueTask<T> RunAsync<T>(Func<T> function)
    {
        ArgumentNullException.ThrowIfNull(function);

        return IsOnMainThread ? ValueTask.FromResult(function()) : new ValueTask<T>(_dispatcher.InvokeAsync(function).Task);
    }
}
