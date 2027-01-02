using System;
using System.Collections.Generic;
using ReactiveUI;
using SLSKDONET.Utils;

namespace SLSKDONET.ViewModels.Downloads;

/// <summary>The four figures above the Download Center's list: speed, running now, waiting, this session.</summary>
public sealed class DownloadOverviewViewModel : ReactiveObject
{
    public DownloadSessionStats Session { get; } = new();

    private string _speed = NumFormat.Speed(0);
    public string Speed { get => _speed; private set => this.RaiseAndSetIfChanged(ref _speed, value); }

    private string _peak = string.Empty;
    public string Peak { get => _peak; private set => this.RaiseAndSetIfChanged(ref _peak, value); }

    private IReadOnlyList<double> _speedHistory = Array.Empty<double>();
    public IReadOnlyList<double> SpeedHistory { get => _speedHistory; private set => this.RaiseAndSetIfChanged(ref _speedHistory, value); }

    private string _slots = "0 of 0";
    public string Slots { get => _slots; private set => this.RaiseAndSetIfChanged(ref _slots, value); }

    private double _slotsUsed;
    public double SlotsUsed { get => _slotsUsed; private set => this.RaiseAndSetIfChanged(ref _slotsUsed, value); }

    private string _activity = string.Empty;
    public string Activity { get => _activity; private set => this.RaiseAndSetIfChanged(ref _activity, value); }

    private string _waiting = "0";
    public string Waiting { get => _waiting; private set => this.RaiseAndSetIfChanged(ref _waiting, value); }

    private string _timeLeft = string.Empty;
    public string TimeLeft { get => _timeLeft; private set => this.RaiseAndSetIfChanged(ref _timeLeft, value); }

    private string _downloaded = "0";
    public string Downloaded { get => _downloaded; private set => this.RaiseAndSetIfChanged(ref _downloaded, value); }

    private string _outcome = string.Empty;
    public string Outcome { get => _outcome; private set => this.RaiseAndSetIfChanged(ref _outcome, value); }

    private double _successRate;
    public double SuccessRate { get => _successRate; private set => this.RaiseAndSetIfChanged(ref _successRate, value); }

    private bool _hasOutcome;
    public bool HasOutcome { get => _hasOutcome; private set => this.RaiseAndSetIfChanged(ref _hasOutcome, value); }

    public void Tick(double bytesPerSecond)
    {
        Session.SampleSpeed(bytesPerSecond);
        Speed = NumFormat.Speed(bytesPerSecond);
        Peak = Session.PeakSpeed > 0 ? $"peak {NumFormat.Speed(Session.PeakSpeed)}" : string.Empty;
        SpeedHistory = Session.SpeedHistory;
    }

    /// <param name="searching">Tracks in their search step.</param>
    /// <param name="searchesSent">Those of them whose search has gone out. The rest wait their turn.</param>
    /// <param name="waiting">Tracks that will start by themselves (not paused).</param>
    /// <param name="engineRuns">Running, not paused, and connected.</param>
    /// <param name="needsAttention">Rows in the list's "Needs attention" group: failed, stalled or
    /// cancelled and not cleared. A stall is not a failure the session counted, so without this the
    /// card said "none failed" next to three stalled rows (#867).</param>
    public void Update(int downloading, int slots, int searching, int searchesSent, int atPeers, int waiting, bool engineRuns, DateTime nowUtc, int needsAttention = 0)
    {
        Slots = $"{downloading} of {slots}";
        SlotsUsed = slots <= 0 ? 0 : Math.Clamp((double)downloading / slots, 0, 1);

        var sent = Math.Clamp(searchesSent, 0, Math.Max(0, searching));
        var parts = new List<string>(3);
        if (sent > 0) parts.Add($"{CountFormat.N(sent)} searching");
        if (searching > sent) parts.Add($"{CountFormat.N(searching - sent)} waiting to search");
        if (atPeers > 0) parts.Add($"{CountFormat.N(atPeers)} in a peer's queue");
        Activity = parts.Count > 0 ? string.Join(" · ", parts) : downloading > 0 ? "No searches running" : "Nothing running";

        Waiting = CountFormat.N(waiting);
        TimeLeft = waiting + downloading + searching == 0 ? "The queue is empty"
            : !engineRuns ? "Waiting for the engine"
            : Session.EstimateTimeLeft(waiting + downloading + searching, nowUtc) is { } left ? $"{DownloadSessionStats.Describe(left)} left at this pace"
            : "Time left appears after a few downloads";

        Downloaded = CountFormat.N(Session.CompletedCount);
        HasOutcome = Session.SuccessRate is not null;
        SuccessRate = Session.SuccessRate ?? 0;
        var size = Session.CompletedBytes > 0 ? $"{NumFormat.Size(Session.CompletedBytes)} · " : string.Empty;
        Outcome = needsAttention > 0 ? $"{size}{CountFormat.N(needsAttention)} {(needsAttention == 1 ? "needs" : "need")} attention"
            : !HasOutcome ? "Nothing finished yet"
            : Session.FailedCount == 0 ? $"{size}none failed"
            : $"{size}{CountFormat.N(Session.FailedCount)} failed";
    }
}
