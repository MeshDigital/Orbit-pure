using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SLSKDONET.Services.Matching;

/// <summary>
/// Whether a shared file's name says it is the requested song. The points for artist, length and
/// format add up to an acceptable score without the title, so another song by the same artist could
/// be downloaded ("Melt" for "Let the Light In"). This looks only at the song's own name: version
/// words, featured artists and punctuation are left out, because people write those differently.
/// The right version is checked separately (<see cref="VersionTag"/>).
/// </summary>
public static class TitleGate
{
    private static readonly Regex Bracket = new(@"[\(\[\{]([^\)\]\}]*)([\)\]\}]|$)", RegexOptions.Compiled);
    // "(Part 2)" names a different song, unlike "(Extended Mix)".
    private static readonly Regex PartWord = new(@"\b(part|pt|vol|volume|chapter)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Featuring = new(@"\s(feat\.?|ft\.?|featuring)\s.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GluedTrackNumber = new(@"^\d{1,3}(?=\p{L})", RegexOptions.Compiled);
    // " - 47" or " - Part 2" is part of the name; " - Original Mix", " - 2020" and " - Bassrush 4.0" are not.
    private static readonly Regex NumberedSuffix = new(@"^\s-\s+\d{1,3}\b", RegexOptions.Compiled);
    private static readonly Regex TrailingVersion = new(
        @"\s+(vip|remix|rmx|bootleg|(original|extended|radio|club)\s+(mix|edit|version))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "Artist - Release - 04 - Title": only the part after the track number names the song.
    private static readonly Regex ReleasePrefix = new(@"^.*\s-\s\d{1,3}\s-\s", RegexOptions.Compiled);

    public static bool NamesTheSong(string? requestedTitle, string? candidateFilename)
    {
        var title = Words(CoreTitle(requestedTitle));
        if (title.Count == 0) return true; // nothing to compare ("(Intro)", symbols only)
        string file = (candidateFilename ?? string.Empty).Replace('\\', '/');
        string name = ReleasePrefix.Replace(Path.GetFileNameWithoutExtension(file).Replace('_', ' '), string.Empty);
        // "01Bang That.flac": the track number is stuck to the title.
        return Contains(Words(name), title) || Contains(Words(GluedTrackNumber.Replace(name, string.Empty)), title);
    }

    private static bool Contains(List<string> words, List<string> title)
    {
        for (int i = 0; i + title.Count <= words.Count; i++)
            if (title.SequenceEqual(words.Skip(i).Take(title.Count))) return true;
        // Written as one word on one side: "Over Load" / "Overload". Not for very short titles,
        // which turn up inside other words.
        string joined = string.Concat(title);
        if (joined.Length < 6) return false;
        for (int i = 0; i < words.Count; i++)
        {
            string run = string.Empty;
            for (int j = i; j < words.Count && run.Length < joined.Length; j++) run += words[j];
            if (run == joined) return true;
        }
        return false;
    }

    /// <summary>The song's own name: "Hot Right Now - Camo &amp; Krooked Remix" → "Hot Right Now".</summary>
    internal static string CoreTitle(string? title)
    {
        string s = " " + ReleasePrefix.Replace((title ?? string.Empty).Replace('_', ' ').Replace('–', '-').Replace('—', '-'), string.Empty);
        s = Bracket.Replace(s, m => PartWord.IsMatch(m.Groups[1].Value) ? " " + m.Groups[1].Value : " ");
        int dash = s.LastIndexOf(" - ", StringComparison.Ordinal);
        while (dash > 0 && !PartWord.IsMatch(s[dash..]) && !NumberedSuffix.IsMatch(s[dash..]))
        {
            s = s[..dash];
            dash = s.LastIndexOf(" - ", StringComparison.Ordinal);
        }
        s = Featuring.Replace(s, string.Empty);
        string shorter = TrailingVersion.Replace(s, string.Empty);
        return (string.IsNullOrWhiteSpace(shorter) ? s : shorter).Trim();
    }

    private static List<string> Words(string text) =>
        SearchResultMatcher.NormalizeFuzzy(text ?? string.Empty)
            .Replace("'", string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w != "and") // "&" is already dropped as punctuation
            .ToList();
}
