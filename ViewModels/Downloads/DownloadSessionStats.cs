using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.ViewModels.Downloads;

/// <summary>
/// What this session's downloads added up to: how many, how much, how fast, and from that how long
/// the rest takes. Plain bookkeeping without UI or clock, so it is unit-tested directly.
/// </summary>
public sealed class DownloadSessionStats
{
    public const int SpeedSamples = 120;
    /// <summary>The pace comes from recent downloads only; the first hour says little about now.</summary>
    private static readonly TimeSpan PaceWindow = TimeSpan.FromMinutes(20);
    private const int MinimumForPace = 3;

    private readonly Dictionary<string, (DateTime At, long Bytes)> _completed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<double> _speeds = new(SpeedSamples);

    public int CompletedCount => _completed.Count;
    public int FailedCount => _failed.Count;
    public long CompletedBytes => _completed.Values.Sum(c => c.Bytes);
    public double PeakSpeed { get; private set; }

    /// <summary>One value per second, oldest first. A new list whenever it changes.</summary>
    public IReadOnlyList<double> SpeedHistory { get; private set; } = Array.Empty<double>();

    /// <summary>Share of finished downloads that worked, 0–1. Null until something finished.</summary>
    public double? SuccessRate => CompletedCount + FailedCount == 0 ? null : (double)CompletedCount / (CompletedCount + FailedCount);

    public void Completed(string id, long bytes, DateTime nowUtc)
    {
        _failed.Remove(id);
        // The engine can report one finish twice, the second time without a size.
        _completed[id] = _completed.TryGetValue(id, out var known)
            ? (known.At, Math.Max(known.Bytes, bytes))
            : (nowUtc, Math.Max(0, bytes));
    }

    public void Failed(string id)
    {
        _completed.Remove(id);
        _failed.Add(id);
    }

    /// <summary>A retry: it no longer counts as failed until it ends again.</summary>
    public void Restarted(string id) => _failed.Remove(id);

    public void SampleSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond > PeakSpeed) PeakSpeed = bytesPerSecond;
        if (bytesPerSecond <= 0 && _speeds.All(s => s <= 0)) return; // idle: nothing to draw

        if (_speeds.Count == SpeedSamples) _speeds.Dequeue();
        _speeds.Enqueue(Math.Max(0, bytesPerSecond));
        SpeedHistory = _speeds.ToArray();
    }

    /// <summary>
    /// How long <paramref name="remaining"/> tracks take at the recent pace, or null when there is
    /// no pace to go by: fewer than three downloads in the last 20 minutes.
    /// </summary>
    public TimeSpan? EstimateTimeLeft(int remaining, DateTime nowUtc)
    {
        if (remaining <= 0) return null;
        var recent = _completed.Values.Where(c => nowUtc - c.At <= PaceWindow).Select(c => c.At).ToList();
        if (recent.Count < MinimumForPace) return null;

        // From the first of them until now: an engine that has been stuck for ten minutes is slow.
        var perTrack = (nowUtc - recent.Min()) / (recent.Count - 1);
        return perTrack <= TimeSpan.Zero ? null : perTrack * remaining;
    }

    /// <summary>"under a minute", "about 25 min", "about 3 h 10 min": no false precision.</summary>
    public static string Describe(TimeSpan time)
    {
        if (time < TimeSpan.FromMinutes(1)) return "under a minute";
        if (time < TimeSpan.FromHours(1)) return $"about {(int)Math.Ceiling(time.TotalMinutes)} min";
        if (time >= TimeSpan.FromHours(24)) return "more than a day";
        var minutes = (int)(Math.Round(time.TotalMinutes / 10) * 10);
        return minutes % 60 == 0 ? $"about {minutes / 60} h" : $"about {minutes / 60} h {minutes % 60} min";
    }
}
