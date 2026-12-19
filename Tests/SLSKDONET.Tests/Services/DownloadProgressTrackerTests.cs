using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SLSKDONET.Services.Downloads;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// #866: a download's bytes must count as activity and reach the engine while the file arrives,
/// not only when the transfer changes state.
/// </summary>
public class DownloadProgressTrackerTests
{
    private DateTime _now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<(long Bytes, double Fraction)> _reports = new();

    private DownloadProgressTracker Make(long startOffset = 0, long? size = 1000, int intervalMs = 250) =>
        new(startOffset, size, (b, f) => _reports.Add((b, f)), TimeSpan.FromMilliseconds(intervalMs), () => _now);

    [Fact]
    public void BytesArriving_CountAsActivity_AndAreReported()
    {
        var tracker = Make();
        var started = tracker.LastActivity;

        _now = _now.AddSeconds(40);
        Assert.True(tracker.OnBytesTransferred(400));

        Assert.Equal(_now, tracker.LastActivity);
        Assert.True(tracker.LastActivity > started);
        Assert.Equal(400, tracker.BytesTransferred);
        Assert.Equal((400L, 0.4), Assert.Single(_reports));
    }

    [Fact]
    public void A_LongDownload_StaysActive_ChunkAfterChunk()
    {
        // The live case: 40 MB over 40 s. Every second brought bytes, so no moment may look idle.
        var tracker = Make(size: 40_000_000);
        for (var second = 1; second <= 40; second++)
        {
            _now = _now.AddSeconds(1);
            tracker.OnBytesTransferred(second * 1_000_000L);
            Assert.True((_now - tracker.LastActivity).TotalSeconds < 1.5);
        }

        Assert.Equal(40, _reports.Count);
        Assert.Equal(1.0, _reports[^1].Fraction);
    }

    [Fact]
    public void Reports_AreThrottled_ButActivityIsNot()
    {
        var tracker = Make(intervalMs: 250);

        tracker.OnBytesTransferred(100);
        _now = _now.AddMilliseconds(100);
        tracker.OnBytesTransferred(200);
        _now = _now.AddMilliseconds(100);
        tracker.OnBytesTransferred(300);

        Assert.Single(_reports);                 // only the first; the next two were inside 250 ms
        Assert.Equal(_now, tracker.LastActivity); // but each chunk counted as activity
        Assert.Equal(300, tracker.BytesTransferred);

        _now = _now.AddMilliseconds(100);         // 300 ms after the first report
        tracker.OnBytesTransferred(350);
        Assert.Equal(2, _reports.Count);
        Assert.Equal(350, _reports[^1].Bytes);
    }

    [Fact]
    public void NoNewBytes_IsNotActivity()
    {
        var tracker = Make();
        tracker.OnBytesTransferred(500);
        var active = tracker.LastActivity;

        _now = _now.AddSeconds(50);
        Assert.False(tracker.OnBytesTransferred(500));
        Assert.False(tracker.OnBytesTransferred(300)); // a late, smaller count never goes backwards

        Assert.Equal(active, tracker.LastActivity);
        Assert.Equal(500, tracker.BytesTransferred);
    }

    [Fact]
    public void A_ResumedDownload_CountsOnlyBytesPastTheOffset()
    {
        var tracker = Make(startOffset: 600);
        var started = tracker.LastActivity;
        _now = _now.AddSeconds(5);

        Assert.False(tracker.OnBytesTransferred(600));
        Assert.Equal(started, tracker.LastActivity);

        Assert.True(tracker.OnBytesTransferred(650));
        Assert.Equal(_now, tracker.LastActivity);
    }

    [Fact]
    public void WithoutAKnownSize_ActivityIsStillCounted_ButNothingIsReported()
    {
        var tracker = Make(size: null);
        _now = _now.AddSeconds(3);

        Assert.True(tracker.OnBytesTransferred(1234));

        Assert.Equal(_now, tracker.LastActivity);
        Assert.Empty(_reports);
    }

    [Fact]
    public void ConcurrentChunks_KeepTheHighestCount()
    {
        var tracker = new DownloadProgressTracker(0, 1_000_000, null, TimeSpan.Zero);

        Parallel.For(1, 10_001, i => tracker.OnBytesTransferred(i * 100L));

        Assert.Equal(1_000_000, tracker.BytesTransferred);
    }
}
