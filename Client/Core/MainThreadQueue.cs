using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace OdtTelemetry.Core;

internal sealed class MainThreadQueue
{
    private const int MaxQueueDepth = 256;

    private readonly struct QueueItem
    {
        public readonly Action Run;
        public readonly Action Cancel;

        public QueueItem(Action run, Action cancel)
        {
            Run = run;
            Cancel = cancel;
        }
    }

    private readonly ConcurrentQueue<QueueItem> _queue = new();
    private volatile int _mainThreadId = -1;
    private volatile bool _disposed;
    private int _queuedCount;

    internal void BindMainThread()
    {
        _mainThreadId = Thread.CurrentThread.ManagedThreadId;
    }

    internal bool IsMainThread => _mainThreadId >= 0 && Thread.CurrentThread.ManagedThreadId == _mainThreadId;

    internal void Post(Action work)
    {
        if (work == null || _disposed) return;

        int depth = Interlocked.Increment(ref _queuedCount);
        if (depth > MaxQueueDepth)
        {
            Interlocked.Decrement(ref _queuedCount);
            throw new InvalidOperationException($"MainThreadQueue depth limit ({MaxQueueDepth}) exceeded.");
        }

        _queue.Enqueue(new QueueItem(work, null));
        if (_disposed)
        {
            CancelAllQueued();
        }
    }

    internal Task<T> RunAsync<T>(Func<T> work, int timeoutMs = 15000)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        if (_disposed)
        {
            return Task.FromCanceled<T>(new CancellationToken(canceled: true));
        }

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

        int depth = Interlocked.Increment(ref _queuedCount);
        if (depth > MaxQueueDepth)
        {
            Interlocked.Decrement(ref _queuedCount);
            return Task.FromException<T>(
                new InvalidOperationException($"MainThreadQueue depth limit ({MaxQueueDepth}) exceeded."));
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Enqueue(new QueueItem(
            run: () =>
            {
                if (tcs.Task.IsCompleted) return;
                if (_disposed)
                {
                    tcs.TrySetCanceled();
                    return;
                }
                try
                {
                    tcs.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            },
            cancel: () => tcs.TrySetCanceled()));

        if (_disposed)
        {
            CancelAllQueued();
        }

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
        if (_disposed)
        {
            CancelAllQueued();
            return;
        }

        int processed = 0;
        while (processed < maxItems && _queue.TryDequeue(out var item))
        {
            Interlocked.Decrement(ref _queuedCount);
            processed++;
            if (_disposed)
            {
                try { item.Cancel?.Invoke(); } catch { }
                continue;
            }
            try
            {
                item.Run?.Invoke();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] MainThreadQueue unhandled exception: {ex}");
            }
        }
    }

    internal void Shutdown()
    {
        _disposed = true;
        CancelAllQueued();
    }

    private void CancelAllQueued()
    {
        while (_queue.TryDequeue(out var item))
        {
            Interlocked.Decrement(ref _queuedCount);
            try
            {
                item.Cancel?.Invoke();
            }
            catch { }
        }
    }
}
