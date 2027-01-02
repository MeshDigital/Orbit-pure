using System;
using System.Diagnostics;
using System.Threading;

namespace SLSKDONET.Services;

/// <summary>
/// A time limit that only runs while a search is on the network. Outgoing searches are rationed to one
/// every 9 s or more, so with several tracks queued a search waits far longer for its turn than it takes to run.
/// A plain <c>CancelAfter</c> counted that wait: 9 in 10 automatic searches gave up before they were
/// sent and were reported as "no results" (measured in three runs, 2026-12-08).
/// </summary>
public sealed class SearchTimeBudget : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly object _gate = new();
    private TimeSpan _left;
    private long _startedAt;
    private int _running;
    private bool _disposed;

    /// <summary>Starts paused; see <see cref="Resume"/>.</summary>
    public SearchTimeBudget(TimeSpan limit, CancellationToken cancellationToken)
    {
        _left = limit;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Token = _cts.Token;
    }

    /// <summary>Cancelled when the limit is used up or the caller cancels.</summary>
    public CancellationToken Token { get; }

    /// <summary>A search was sent: the clock runs. Parallel searches may overlap; each needs its own <see cref="Pause"/>.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            if (_disposed || _running++ > 0) return;
            _startedAt = Stopwatch.GetTimestamp();
            _cts.CancelAfter(_left);
        }
    }

    /// <summary>A sent search ended: the clock stops once none are running.</summary>
    public void Pause()
    {
        lock (_gate)
        {
            if (_disposed || _running == 0 || --_running > 0) return;
            var left = _left - Stopwatch.GetElapsedTime(_startedAt);
            _left = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            _cts.CancelAfter(_left > TimeSpan.Zero ? Timeout.InfiniteTimeSpan : TimeSpan.Zero);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Dispose();
        }
    }
}
