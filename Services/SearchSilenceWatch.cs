using System;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

/// <summary>
/// Notices that Soulseek stopped passing on our searches. It never says so: searches simply get no
/// reply, exactly like a search for something nobody shares. So after a few silent searches in a row,
/// one that many peers answered earlier is sent again. Silence there too means the searches are held
/// back; a reply means the silent ones were rare tracks or names Soulseek blocks.
/// Only peers that answered count. What ORBIT's own quality filter threw away says nothing about Soulseek.
/// </summary>
public sealed class SearchSilenceWatch
{
    /// <summary>Silent searches in a row before the known search is repeated.</summary>
    public int SilentBeforeCheck { get; init; } = 5;
    /// <summary>Silent searches in a row that are suspicious when nothing has been answered yet to repeat.</summary>
    public int SilentWithoutKnownSearch { get; init; } = 10;
    /// <summary>A search needs this many peers to be a fair test later: one peer may have gone offline.</summary>
    public int PeersForKnownSearch { get; init; } = 3;

    public TimeSpan CheckAgainAfter { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan RetryUnsentCheckAfter { get; init; } = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Func<DateTime> _utcNow;
    private int _silent;
    private int _knownPeers;
    private DateTime? _checkAt;
    private DateTime? _bannedUntil;

    public SearchSilenceWatch(Func<DateTime>? utcNow = null) => _utcNow = utcNow ?? (() => DateTime.UtcNow);

    public ThrottleStatus Status { get; private set; }

    /// <summary>The search to repeat as a test, or null while no search was answered by enough peers.</summary>
    public string? KnownSearch { get; private set; }

    /// <summary>When the next test is due; null when none is needed.</summary>
    public DateTime? CheckAt { get { lock (_gate) return _checkAt; } }

    /// <summary>Automatic searches wait: they would be reported as "not found" one after the other.</summary>
    public bool HoldsSearches => Status == ThrottleStatus.Confirmed;

    /// <summary>A search ended after being sent. Returns whether <see cref="Status"/> changed.</summary>
    public bool Searched(string query, int peersAnswered)
    {
        lock (_gate)
        {
            if (peersAnswered > 0)
            {
                if (peersAnswered >= PeersForKnownSearch && peersAnswered >= _knownPeers) (KnownSearch, _knownPeers) = (query, peersAnswered);
                return Answered();
            }

            _silent++;
            if (Status == ThrottleStatus.Confirmed) return false;
            if (KnownSearch != null)
            {
                if (_silent >= SilentBeforeCheck) _checkAt ??= _utcNow();
                return false;
            }
            return _silent >= SilentWithoutKnownSearch && Become(ThrottleStatus.Suspected);
        }
    }

    /// <summary>The test ended: true answered, false silent, null when it could not be sent.</summary>
    public bool Checked(bool? answered)
    {
        lock (_gate)
        {
            switch (answered)
            {
                case true:
                    return Answered();
                case false:
                    _checkAt = _utcNow() + CheckAgainAfter;
                    return Become(ThrottleStatus.Confirmed);
                default:
                    _checkAt = _utcNow() + RetryUnsentCheckAfter;
                    return false;
            }
        }
    }

    /// <summary>Soulseek said it: searches are off until <paramref name="untilUtc"/>.</summary>
    public bool Banned(DateTime untilUtc)
    {
        lock (_gate)
        {
            _bannedUntil = _checkAt = untilUtc;
            return Become(ThrottleStatus.Confirmed);
        }
    }

    /// <summary>A ban ran out with no known search to test with: let searches go again and see.</summary>
    public bool BanEndedWithoutTest()
    {
        lock (_gate) return _bannedUntil <= _utcNow() && Answered();
    }

    private bool Answered()
    {
        // A search sent just before the ban may still be answered.
        if (_bannedUntil > _utcNow()) return false;
        _silent = 0;
        _bannedUntil = _checkAt = null;
        return Become(ThrottleStatus.None);
    }

    private bool Become(ThrottleStatus status)
    {
        if (Status == status) return false;
        Status = status;
        return true;
    }
}
