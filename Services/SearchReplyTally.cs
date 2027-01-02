using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace SLSKDONET.Services;

/// <summary>What a search's replies amount to, for telling the user why nothing was usable.</summary>
public enum SearchReplyOutcome
{
    /// <summary>No search was sent, so there is nothing to say.</summary>
    NotSearched,
    NoReplies,
    UsableFiles,
    /// <summary>The right kind of file is there, but only at peers without a free slot and over the queue limit.</summary>
    OnlyBusyPeers,
    /// <summary>The right kind of file is there, but only shared with the peer's own list of people.</summary>
    OnlyLockedFiles,
    WrongFormat,
    QualityTooLow,
    BlockedPhrase
}

/// <summary>The counts of one or more searches. Files are per copy, so ten peers with one file is ten.</summary>
public sealed record SearchReplySummary(
    int Searches,
    int PeersAnswered,
    int FilesOffered,
    int LockedFiles,
    int UsableFiles,
    int UsableLockedFiles,
    int RejectedByFormat,
    int RejectedByBitrate,
    int RejectedBySampleRate,
    int RejectedByPhrase,
    int RejectedByQueue)
{
    public static readonly SearchReplySummary Empty = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public static SearchReplySummary operator +(SearchReplySummary a, SearchReplySummary b) => new(
        a.Searches + b.Searches,
        a.PeersAnswered + b.PeersAnswered,
        a.FilesOffered + b.FilesOffered,
        a.LockedFiles + b.LockedFiles,
        a.UsableFiles + b.UsableFiles,
        a.UsableLockedFiles + b.UsableLockedFiles,
        a.RejectedByFormat + b.RejectedByFormat,
        a.RejectedByBitrate + b.RejectedByBitrate,
        a.RejectedBySampleRate + b.RejectedBySampleRate,
        a.RejectedByPhrase + b.RejectedByPhrase,
        a.RejectedByQueue + b.RejectedByQueue);

    /// <summary>The closest thing to a usable file decides: a busy peer beats a locked file, which beats another format.</summary>
    public SearchReplyOutcome Outcome
    {
        get
        {
            if (Searches == 0) return SearchReplyOutcome.NotSearched;
            if (UsableFiles > 0) return SearchReplyOutcome.UsableFiles;
            if (PeersAnswered == 0) return SearchReplyOutcome.NoReplies;
            if (RejectedByQueue > 0) return SearchReplyOutcome.OnlyBusyPeers;
            if (UsableLockedFiles > 0) return SearchReplyOutcome.OnlyLockedFiles;
            if (RejectedByBitrate + RejectedBySampleRate > 0) return SearchReplyOutcome.QualityTooLow;
            return RejectedByFormat > 0 ? SearchReplyOutcome.WrongFormat : SearchReplyOutcome.BlockedPhrase;
        }
    }

    /// <summary>One sentence for the track's log, e.g. "12 peers answered, but only with other formats (31 files)."</summary>
    public string Describe()
    {
        var peers = SLSKDONET.Utils.CountFormat.Of(PeersAnswered, "peer");
        string Files(int count) => SLSKDONET.Utils.CountFormat.Of(count, "file");
        return Outcome switch
        {
            SearchReplyOutcome.NotSearched => "No search was sent.",
            SearchReplyOutcome.NoReplies => "Nobody answered this search.",
            SearchReplyOutcome.UsableFiles => $"{peers} answered with {Files(UsableFiles)} in the right format and quality.",
            SearchReplyOutcome.OnlyBusyPeers => $"{peers} answered, but {Files(RejectedByQueue)} in the right format are at peers with no free slot and too long a queue.",
            SearchReplyOutcome.OnlyLockedFiles => $"{peers} answered, but {Files(UsableLockedFiles)} in the right format are locked by their owner.",
            SearchReplyOutcome.QualityTooLow => $"{peers} answered, but the quality is outside your settings ({Files(RejectedByBitrate + RejectedBySampleRate)}).",
            SearchReplyOutcome.WrongFormat => $"{peers} answered, but only with other formats ({Files(RejectedByFormat)}).",
            _ => $"{peers} answered, but every file has a phrase Soulseek blocks."
        };
    }
}

/// <summary>
/// Counts a search's replies before anything is filtered out. Soulseek.NET drops a reply as soon as
/// ORBIT's filters reject its files, so counting later logged "0 peers responded" for searches that
/// peers had answered: 26 of the 33 such tracks in the test of 2026-12-21.
/// </summary>
public sealed class SearchReplyTally
{
    private const int MaxSamplesPerReason = 5;

    private int _peers, _offered, _locked, _usable, _usableLocked;
    private readonly int[] _rejected = new int[Enum.GetValues<SearchRejectionReason>().Length];
    private readonly ConcurrentDictionary<SearchRejectionReason, ConcurrentQueue<string>> _samples = new();

    /// <summary>
    /// Counts one peer's whole reply. The queue is looked at last, so <see cref="SearchRejectionReason.Queue"/>
    /// counts only files that were otherwise fine. Replies arrive on several threads.
    /// </summary>
    public void Record(Soulseek.SearchResponse response, bool withinQueueLimit, Func<Soulseek.File, SearchFilterDecision> evaluate)
    {
        Interlocked.Increment(ref _peers);

        foreach (var file in response.Files)
        {
            Interlocked.Increment(ref _offered);
            var decision = evaluate(file);
            var reason = decision.IsAccepted && !withinQueueLimit ? SearchRejectionReason.Queue : decision.Reason;
            if (reason == SearchRejectionReason.None)
            {
                Interlocked.Increment(ref _usable);
                continue;
            }

            Interlocked.Increment(ref _rejected[(int)reason]);
            var samples = _samples.GetOrAdd(reason, _ => new ConcurrentQueue<string>());
            if (samples.Count < MaxSamplesPerReason)
                samples.Enqueue(file.Filename);
        }

        foreach (var file in response.LockedFiles)
        {
            Interlocked.Increment(ref _locked);
            if (evaluate(file).IsAccepted)
                Interlocked.Increment(ref _usableLocked);
        }
    }

    public int Rejected(SearchRejectionReason reason) => Volatile.Read(ref _rejected[(int)reason]);

    /// <summary>A few file names per reason, for the log.</summary>
    public IReadOnlyList<string> Samples(SearchRejectionReason reason)
        => _samples.TryGetValue(reason, out var samples) ? samples.Take(MaxSamplesPerReason).ToList() : [];

    public IEnumerable<SearchRejectionReason> RejectionReasons => _samples.Keys.OrderBy(reason => reason);

    public SearchReplySummary Summarize() => new(
        1,
        Volatile.Read(ref _peers),
        Volatile.Read(ref _offered),
        Volatile.Read(ref _locked),
        Volatile.Read(ref _usable),
        Volatile.Read(ref _usableLocked),
        Rejected(SearchRejectionReason.Format),
        Rejected(SearchRejectionReason.Bitrate),
        Rejected(SearchRejectionReason.SampleRate),
        Rejected(SearchRejectionReason.ExcludedPhrase),
        Rejected(SearchRejectionReason.Queue));
}
