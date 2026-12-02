using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace OdtTelemetry.Core;

internal sealed class MainThreadQueue
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private volatile int _mainThreadId = -1;

    internal void BindMainThread()
    {
        _mainThreadId = Thread.CurrentThread.ManagedThreadId;
    }

    internal bool IsMainThread => _mainThreadId >= 0 && Thread.CurrentThread.ManagedThreadId == _mainThreadId;

    internal void Post(Action work)
    {
        if (work == null) return;
        _queue.Enqueue(work);
    }

    internal Task<T> RunAsync<T>(Func<T> work, int timeoutMs = 15000)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        if (IsMainThread)
        {
            try
            {
                return Task.FromResult(work());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(() =>
        {
            if (tcs.Task.IsCompleted) return;
            try
            {
                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (timeoutMs <= 0) return tcs.Task;

        return WithTimeout(tcs, timeoutMs);
    }

    private static async Task<T> WithTimeout<T>(TaskCompletionSource<T> tcs, int timeoutMs)
    {
        using var cts = new CancellationTokenSource();
        var task = tcs.Task;
        var delay = Task.Delay(timeoutMs, cts.Token);
        var winner = await Task.WhenAny(task, delay).ConfigureAwait(false);
        if (winner == task)
        {
            cts.Cancel();
            return await task.ConfigureAwait(false);
        }

        var timeoutEx = new TimeoutException($"Main-thread operation timed out after {timeoutMs} ms.");
        if (tcs.TrySetException(timeoutEx))
        {
            // Observe the faulted task so UnobservedTaskException is never raised.
            _ = task.Exception;
            throw timeoutEx;
        }

        // Completed concurrently right as timeout fired; propagate actual outcome.
        return await task.ConfigureAwait(false);
    }

    internal void Drain(int maxItems = 64)
    {
        int processed = 0;
        while (processed < maxItems && _queue.TryDequeue(out var action))
        {
            processed++;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] MainThreadQueue unhandled exception: {ex}");
            }
        }
    }
}
