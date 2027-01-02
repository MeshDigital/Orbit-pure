using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using SLSKDONET.Models;

namespace SLSKDONET.Services.Ranking;

/// <summary>
/// Demotes search results that are probably not the recording the search asked for (#868).
/// </summary>
/// <remarks>
/// The match score is mostly file quality and peer availability, so a lossless remix, a DJ-mix rip
/// or a different track from the same release used to rank above the original. Two signals, both
/// read from the whole result set rather than one file:
/// <list type="bullet">
/// <item>Version words the search does not contain (remix, VIP, mixed, dub, bootleg, ...).</item>
/// <item>Length: when many plain copies agree on one length, a file that differs by more than a few
/// seconds is a different recording, a cut from a DJ mix or another track.</item>
/// </list>
/// The result is a factor (1.0 = no change) and a short reason, kept apart from the base score so
/// recalculating that score never compounds it.
/// </remarks>
public static class RecordingRelevance
{
    /// <summary>Factor for a version word the search does not contain.</summary>
    public const double VersionFactor = 0.85;

    /// <summary>Factor for a length that differs from what most plain copies agree on.</summary>
    public const double LengthFactor = 0.85;

    /// <summary>Lengths this close (seconds) count as the same recording.</summary>
    public const int SameLengthSeconds = 3;

    // Words that name another version of a track. "Original Mix" and "Extended Mix" are not here:
    // they are the track itself, and DJs often want the extended one.
    private static readonly HashSet<string> VersionWords = new(StringComparer.Ordinal)
    {
        "remix", "remixes", "rmx", "vip", "edit", "re-edit", "bootleg", "mashup", "mash-up", "mixed",
        "dub", "flip", "instrumental", "acapella", "acappella", "acoustic", "rework", "refix",
        "remake", "cover", "live", "megamix",
    };

    // A match timeout measures wall-clock time, so on a busy computer it fires on ordinary file
    // names, and an exception here stops the live search. NonBacktracking is linear: no timeout needed.
    private static readonly Regex Word = new(
        @"[\w-]+", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Regex.InfiniteMatchTimeout);

    /// <summary>Sets <see cref="Track.RelevanceFactor"/> and <see cref="Track.RelevanceNote"/> on every result.</summary>
    public static void Apply(string? query, IReadOnlyList<Track> results)
    {
        var asked = AskedVersionWords(query);
        var versions = results.Select(r => UnaskedVersionWord(asked, r)).ToArray();

        // The length most plain copies share. Version-marked files don't vote: a remix pack must
        // not out-vote the original.
        var consensus = ConsensusLength(results.Where((r, i) => versions[i] is null).Select(r => r.Length));

        for (var i = 0; i < results.Count; i++)
        {
            var factor = 1.0;
            var notes = new List<string>(2);

            if (versions[i] is { } word)
            {
                factor *= VersionFactor;
                notes.Add($"\"{word}\" is not in your search");
            }

            if (consensus is { } length && results[i].Length is > 0 and var own
                && Math.Abs(own - length) > SameLengthSeconds)
            {
                factor *= LengthFactor;
                notes.Add($"length {Clock(own)}; most copies are {Clock(length)}");
            }

            results[i].RelevanceFactor = factor;
            results[i].RelevanceNote = notes.Count == 0 ? null : "Ranked lower: " + string.Join(", ", notes);
        }
    }

    /// <summary>The first version word in the result's title or filename that the query lacks.</summary>
    internal static string? UnaskedVersionWord(IReadOnlySet<string> asked, Track result)
    {
        var stem = Path.GetFileNameWithoutExtension((result.Filename ?? string.Empty).Split('\\', '/')[^1]);
        return VersionWordsIn($"{result.Title} {stem}").FirstOrDefault(word => !asked.Contains(word));
    }

    /// <summary>The version words the search itself contains: those are what the user asked for.</summary>
    internal static IReadOnlySet<string> AskedVersionWords(string? query) =>
        VersionWordsIn(query ?? string.Empty).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The length (seconds) shared by the largest group of results within
    /// <see cref="SameLengthSeconds"/> of each other, when that group is at least 3 files and a
    /// quarter of those with a length. Otherwise null: results that don't agree say nothing.
    /// </summary>
    internal static int? ConsensusLength(IEnumerable<int?> lengths)
    {
        var known = lengths.Where(l => l is > 0).Select(l => l!.Value).OrderBy(l => l).ToArray();
        if (known.Length < 3) return null;

        // Sorted, so the files within SameLengthSeconds of known[i] are one window [lo, hi]. Linear:
        // this runs on every result batch while a search streams in.
        int bestLo = 0, bestCount = 0, lo = 0, hi = 0;
        for (var i = 0; i < known.Length; i++)
        {
            while (known[i] - known[lo] > SameLengthSeconds) lo++;
            if (hi < i) hi = i;
            while (hi + 1 < known.Length && known[hi + 1] - known[i] <= SameLengthSeconds) hi++;
            if (hi - lo + 1 > bestCount)
            {
                bestCount = hi - lo + 1;
                bestLo = lo;
            }
        }

        if (bestCount < 3 || bestCount * 4 < known.Length) return null;
        return known[bestLo + bestCount / 2];
    }

    // Whole words only ("dubstep" is not "dub"); "_" separates words in scene-style names.
    private static IEnumerable<string> VersionWordsIn(string text) =>
        Word.Matches(text.Replace('_', ' '))
            .Select(m => m.Value.ToLowerInvariant())
            .Where(VersionWords.Contains);

    private static string Clock(int seconds) => $"{seconds / 60}:{seconds % 60:00}";
}
