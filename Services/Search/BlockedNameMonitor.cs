using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Services;

/// <summary>
/// Notices names Soulseek seems to block. On 2026-12-21 every search containing "Grafix" got no reply
/// at all, while searches just before and after did; the server's list of blocked phrases didn't name
/// it. A track by such an artist was retried as if it were rare: 26 empty Grafix searches in December.
/// Silence alone proves little: 7 of the 52 recorded tracks got no reply at all, most of them by artists
/// nobody blocks. So once three different titles by one artist got no reply while another search within
/// ten minutes did, the next search for that artist is the artist's name alone (NameCheckDue). Nearly
/// any artist's name finds something; only then, if that is silent too, is the name suspected. It is
/// inferred, so the wording says "seems", it expires after a week, and a reply to any search for the
/// artist clears it. Kept in memory: a restart learns it again.
/// </summary>
public sealed class BlockedNameMonitor
{
    public const int TitlesNeeded = 3;
    public static readonly TimeSpan ControlWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan SuspicionLasts = TimeSpan.FromDays(7);
    private const int Remembered = 500;

    private sealed record Search(DateTime At, string Artist, string Title, bool Answered);

    private readonly object _gate = new();
    private readonly LinkedList<Search> _searches = new();
    private readonly Dictionary<string, DateTime> _suspectedUntil = new(StringComparer.Ordinal);
    private readonly HashSet<string> _checkDue = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _answeredUntil = new(StringComparer.Ordinal);

    /// <summary>One automatic search for a track and whether any peer answered at all.</summary>
    public void Record(string? artist, string? title, bool anyoneAnswered, DateTime utcNow)
    {
        var artistKey = Key(artist);
        if (artistKey.Length == 0) return;

        lock (_gate)
        {
            _searches.AddLast(new Search(utcNow, artistKey, Key(title), anyoneAnswered));
            while (_searches.Count > Remembered) _searches.RemoveFirst();

            if (anyoneAnswered)
            {
                _suspectedUntil.Remove(artistKey);
                _checkDue.Remove(artistKey);
                // This reply can be the control that confirms silence for other artists nearby.
                foreach (var other in _searches.Where(s => !s.Answered && s.Artist != artistKey && utcNow - s.At <= ControlWindow)
                                               .Select(s => s.Artist).Distinct().ToList())
                    Evaluate(other, utcNow);
            }
            else
            {
                Evaluate(artistKey, utcNow);
            }
        }
    }

    /// <summary>Whether the next search for this artist should be its name alone, to tell blocked from rare.</summary>
    public bool NameCheckDue(string? artist)
    {
        lock (_gate) return _checkDue.Contains(Key(artist));
    }

    /// <summary>The result of searching for the artist's name alone.</summary>
    public void RecordNameCheck(string? artist, bool anyoneAnswered, DateTime utcNow)
    {
        var artistKey = Key(artist);
        if (artistKey.Length == 0) return;
        lock (_gate)
        {
            _checkDue.Remove(artistKey);
            if (anyoneAnswered)
                _answeredUntil[artistKey] = utcNow + SuspicionLasts; // rare, not blocked: don't ask again soon
            else
                _suspectedUntil[artistKey] = utcNow + SuspicionLasts;
        }
    }

    /// <summary>Until when searches for this artist seem blocked, or null.</summary>
    public DateTime? SuspectedUntil(string? artist, DateTime utcNow)
    {
        lock (_gate)
        {
            if (!_suspectedUntil.TryGetValue(Key(artist), out var until)) return null;
            if (until > utcNow) return until;
            _suspectedUntil.Remove(Key(artist));
            return null;
        }
    }

    private void Evaluate(string artistKey, DateTime utcNow)
    {
        var silentTitles = _searches
            .Where(s => s.Artist == artistKey && !s.Answered &&
                        _searches.Any(c => c.Answered && c.Artist != artistKey && (c.At - s.At).Duration() <= ControlWindow))
            .Select(s => s.Title)
            .Distinct()
            .Count();
        if (silentTitles < TitlesNeeded || _suspectedUntil.ContainsKey(artistKey)) return;
        if (_answeredUntil.TryGetValue(artistKey, out var answeredUntil) && answeredUntil > utcNow) return;
        _answeredUntil.Remove(artistKey);
        _checkDue.Add(artistKey);
    }

    private static string Key(string? text) => (text ?? string.Empty).Trim().ToLowerInvariant();
}
