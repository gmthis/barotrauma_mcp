using System.Collections.Concurrent;
using System.Diagnostics;

namespace BarotraumaMcp.Core.Dispatch;

/// <summary>
/// Lock-free queue dispatcher drained from Barotrauma's main loop.
/// </summary>
public sealed class MainThreadDispatcher : IMainThreadDispatcher
{
    private sealed record WorkItem(Action Execute, Action<Exception> Fail);

    private readonly ConcurrentQueue<WorkItem> _queue = new();
    private readonly TimeSpan _defaultTimeout;
    private int _mainThreadId = -1;
    private volatile bool _disposed;

    public MainThreadDispatcher(TimeSpan? defaultTimeout = null)
    {
        _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>
    /// Binds the current thread as the main game thread so re-entrant calls run inline.
    /// </summary>
    public void BindCurrentThreadAsMain()
    {
        Interlocked.Exchange(ref _mainThreadId, Environment.CurrentManagedThreadId);
    }

    public bool IsOnMainThread =>
        Volatile.Read(ref _mainThreadId) == Environment.CurrentManagedThreadId;

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_disposed)
        {
            return Task.FromException<T>(new ObjectDisposedException(nameof(MainThreadDispatcher)));
        }

        if (IsOnMainThread)
        {
            try
            {
                return Task.FromResult(action());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(_defaultTimeout);

        var registration = linkedCts.Token.Register(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
            else
            {
                tcs.TrySetException(new TimeoutException(
                    $"Main thread did not execute queued MCP action within {_defaultTimeout.TotalMilliseconds:F0} ms."));
            }
        });

        var item = new WorkItem(
            Execute: () =>
            {
                try
                {
                    if (tcs.Task.IsCompleted)
                    {
                        return;
                    }

                    var result = action();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            },
            Fail: ex => tcs.TrySetException(ex));

        _queue.Enqueue(item);

        if (_disposed)
        {
            item.Fail(new ObjectDisposedException(nameof(MainThreadDispatcher)));
        }

        return WaitAndDisposeAsync(tcs.Task, linkedCts, registration);
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(() =>
        {
            action();
            return true;
        }, cancellationToken);
    }

    public int DrainPending(int maxActionsPerTick = 64) =>
        DrainPending(maxActionsPerTick, maxBudgetMs: 12.0);

    public int DrainPending(int maxActionsPerTick, double maxBudgetMs)
    {
        if (_disposed)
        {
            return 0;
        }

        if (Volatile.Read(ref _mainThreadId) == -1)
        {
            BindCurrentThreadAsMain();
        }

        var executed = 0;
        var budgetTicks = maxBudgetMs > 0
            ? (long)(maxBudgetMs * Stopwatch.Frequency / 1000.0)
            : long.MaxValue;
        var startTick = Stopwatch.GetTimestamp();

        while (executed < maxActionsPerTick && _queue.TryDequeue(out var work))
        {
            work.Execute();
            executed++;

            if (executed < maxActionsPerTick &&
                !_queue.IsEmpty &&
                Stopwatch.GetTimestamp() - startTick >= budgetTicks)
            {
                break;
            }
        }

        return executed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var disposedEx = new ObjectDisposedException(nameof(MainThreadDispatcher));
        while (_queue.TryDequeue(out var item))
        {
            item.Fail(disposedEx);
        }
    }

    private static async Task<T> WaitAndDisposeAsync<T>(
        Task<T> task,
        CancellationTokenSource linkedCts,
        CancellationTokenRegistration registration)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            registration.Dispose();
            linkedCts.Dispose();
        }
    }
}
