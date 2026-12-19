using System;
using System.Threading;

namespace SLSKDONET.Services.Downloads;

/// <summary>
/// Counts the bytes of one Soulseek download as they arrive and passes them on (#866).
/// </summary>
/// <remarks>
/// Soulseek.NET reports a transfer's state changes (queued, in progress, done) and its received
/// bytes through two different callbacks. Only the state callback used to be wired, so bytes were
/// seen once when the transfer started and never again: the engine's stall monitor counted 0 bytes
/// and dropped every download that ran longer than its window, the adapter's own idle check did the
/// same, and the Downloads row showed no progress and turned "Stalled" after 30 s. Both callbacks
/// now feed this tracker.
/// <para>
/// Bytes arrive once per network chunk, so reports are passed on at most once per
/// <c>minReportInterval</c>; activity is recorded on every chunk. Thread-safe: the transfer's read
/// loop calls in while the adapter's monitoring loop reads <see cref="LastActivity"/>.
/// </para>
/// </remarks>
internal sealed class DownloadProgressTracker
{
    private readonly long? _size;
    private readonly Action<long, double>? _report;
    private readonly long _minReportIntervalTicks;
    private readonly Func<DateTime> _utcNow;

    private long _lastBytes;
    private long _lastActivityTicks;
    private long _lastReportTicks;

    /// <param name="startOffset">Bytes already on disk when this attempt started.</param>
    /// <param name="size">The file's size, when known; without it no progress fraction is reported.</param>
    /// <param name="report">Receives (bytes transferred, fraction 0–1) at most once per interval.</param>
    /// <param name="minReportInterval">The shortest gap between two reports.</param>
    /// <param name="utcNow">The clock; tests pass their own.</param>
    public DownloadProgressTracker(
        long startOffset,
        long? size,
        Action<long, double>? report,
        TimeSpan minReportInterval,
        Func<DateTime>? utcNow = null)
    {
        _size = size;
        _report = report;
        _minReportIntervalTicks = Math.Max(0, minReportInterval.Ticks);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _lastBytes = startOffset;
        _lastActivityTicks = _utcNow().Ticks;
        _lastReportTicks = DateTime.MinValue.Ticks;
    }

    /// <summary>When bytes last arrived (or when the tracker was made, before any arrived).</summary>
    public DateTime LastActivity => new(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    /// <summary>The highest byte count seen so far.</summary>
    public long BytesTransferred => Interlocked.Read(ref _lastBytes);

    /// <summary>
    /// Records the transfer's byte count. Returns true when it grew, which counts as activity.
    /// </summary>
    public bool OnBytesTransferred(long bytesTransferred)
    {
        var now = _utcNow().Ticks;
        var grew = false;

        var previous = Interlocked.Read(ref _lastBytes);
        while (bytesTransferred > previous)
        {
            var seen = Interlocked.CompareExchange(ref _lastBytes, bytesTransferred, previous);
            if (seen == previous)
            {
                grew = true;
                Interlocked.Exchange(ref _lastActivityTicks, now);
                break;
            }
            previous = seen;
        }

        if (_report is null || _size is not > 0) return grew;

        var lastReport = Interlocked.Read(ref _lastReportTicks);
        if (now - lastReport < _minReportIntervalTicks) return grew;
        if (Interlocked.CompareExchange(ref _lastReportTicks, now, lastReport) != lastReport) return grew;

        _report(bytesTransferred, (double)bytesTransferred / _size.Value);
        return grew;
    }
}
