using System.Collections.Concurrent;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// Runs a test the way the application runs view-models: on one thread, where every await of theirs and of the test resumes. Without it a load that
/// finishes on a pool thread runs beside the test (a dispose, for example), which cannot happen in the application.
/// </summary>
internal static class UiThread
{
    public static Task RunAsync(Func<Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var loop = new Loop();
            SynchronizationContext.SetSynchronizationContext(loop);
            loop.Post(
                async _ =>
                {
                    try
                    {
                        await test();
                        done.SetResult();
                    }
                    catch (Exception ex)
                    {
                        done.SetException(ex);
                    }
                    finally
                    {
                        loop.Stop();
                    }
                },
                null);
            loop.Run();
        })
        {
            IsBackground = true,
        };
        thread.Start();

        return done.Task;
    }

    private sealed class Loop : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Lock _gate = new();
        private bool _stopped;

        // What arrives after the test has ended (a load nobody waited for) is dropped.
        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate)
            {
                if (!_stopped)
                {
                    _queue.Add((d, state));
                }
            }
        }

        public void Run()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                _queue.CompleteAdding();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _stopped = true;
                _queue.Dispose();
            }
        }
    }
}
