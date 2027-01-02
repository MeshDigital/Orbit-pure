using System;

namespace SLSKDONET.Services.Downloads;

/// <summary>
/// We left a peer's queue without getting the file. Unlike other timeouts the same peer isn't asked
/// again: joining its queue a second time would only wait once more from the back.
/// </summary>
public sealed class PeerQueueAbandonedException(string message) : TimeoutException(message);

/// <summary>
/// Decides how long to stay in one peer's upload queue. A place that doesn't move is no reason to leave:
/// in the test of 2026-12-21 uploads started from place 5,569 and after a place stood still for 90
/// minutes. We leave only when the peer is offline, stops answering, or the longest wait has passed.
/// </summary>
public sealed class RemoteQueueWatch(TimeSpan maxWait)
{
    /// <summary>Most uploads start within seconds, so the place is asked for only after this long.</summary>
    public TimeSpan FirstAskAfter { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan AskEvery { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan LeaveWhenSilentFor { get; init; } = TimeSpan.FromMinutes(15);

    private readonly object _gate = new();
    private DateTime _joinedAt;
    private DateTime _lastAnswerAt;
    private DateTime _nextAskAt;
    private bool _joined;
    private bool _offline;
    private int _place;

    /// <summary>The last place the peer reported, or 0 when it hasn't.</summary>
    public int Place { get { lock (_gate) return _place; } }

    /// <summary>The peer put us in its queue. Later calls are ignored.</summary>
    public void Join(DateTime now)
    {
        lock (_gate)
        {
            if (_joined) return;
            _joined = true;
            _joinedAt = _lastAnswerAt = now;
            _nextAskAt = now + FirstAskAfter;
        }
    }

    /// <summary>True when it is time to ask for our place. Moves the clock on, so each due moment asks once.</summary>
    public bool TryStartAsking(DateTime now)
    {
        lock (_gate)
        {
            if (!_joined || now < _nextAskAt) return false;
            _nextAskAt = now + AskEvery;
            return true;
        }
    }

    /// <summary>The peer answered. Returns true when the place is new and worth showing.</summary>
    public bool RecordPlace(int place, DateTime now)
    {
        lock (_gate)
        {
            _lastAnswerAt = now;
            if (place <= 0 || place == _place) return false;
            _place = place;
            return true;
        }
    }

    public void RecordOffline()
    {
        lock (_gate) _offline = true;
    }

    /// <summary>Why to stop waiting, or null to stay.</summary>
    public string? ReasonToLeave(DateTime now)
    {
        lock (_gate)
        {
            if (!_joined) return null;
            if (_offline) return "The peer went offline while we were in its queue.";
            if (now - _joinedAt > maxWait)
                return $"Still queued after {(maxWait.TotalMinutes >= 120 ? $"{maxWait.TotalHours:0.#} hours" : $"{maxWait.TotalMinutes:0} minutes")}, the longest wait.";
            if (now - _lastAnswerAt > LeaveWhenSilentFor)
                return $"The peer hasn't answered for {LeaveWhenSilentFor.TotalMinutes:0} minutes.";
            return null;
        }
    }
}
