using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SLSKDONET.Engine.Analysis;

/// <summary>
/// Turns timed lyrics into the stretches where somebody sings, for tracks whose vocals haven't been measured.
/// Lyrics only say when a line starts. Its end is estimated from the song's own pace, and the last line before a
/// rest gets <see cref="SustainSeconds"/> more, because singers hold that note: on "Believe Again (I Found U)" the
/// words end at 2:55.8 by pace, but the last word rings on to 3:00 (measured on the vocal stem, 2026-12-21).
/// </summary>
public static class LyricTiming
{
    /// <summary>Extra time for the held last word of a line that isn't followed by another one straight away.</summary>
    public const double SustainSeconds = 4.0;

    private const double MinLineSeconds = 1.0;
    private const double MaxLineSeconds = 8.0;
    /// <summary>Used when a song has too few consecutive lines to tell its pace.</summary>
    private const double DefaultSecondsPerCharacter = 0.09;

    /// <summary>One section per sung line, in time order. Lines without text mark a break and end the line before.</summary>
    public static IReadOnlyList<VocalSection> SungLines(IEnumerable<(double Seconds, string Text)> lines)
    {
        var ordered = lines.OrderBy(l => l.Seconds).ToList();
        double pace = SecondsPerCharacter(ordered);
        var sung = new List<VocalSection>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var (start, text) = ordered[i];
            if (string.IsNullOrWhiteSpace(text)) continue;
            double end = start + Math.Clamp(text.Trim().Length * pace, MinLineSeconds, MaxLineSeconds) + SustainSeconds;
            if (i + 1 < ordered.Count) end = Math.Min(end, ordered[i + 1].Seconds);
            if (end > start) sung.Add(new VocalSection(start, end));
        }
        return sung;
    }

    /// <summary>Fewer words than this say nothing: a shout, a sample or a placeholder such as "Instrumental". The
    /// shortest untimed lyrics in the library that were checked against the measured vocal had 36 words, and all 11
    /// of those tracks sang for 14 to 80 % of their length (2026-12-21).</summary>
    public const int MinSungWords = 20;

    /// <summary>True when lyrics hold enough words that somebody must be singing them. Section names like [Chorus] don't count.</summary>
    public static bool HasSungText(string? lyrics) =>
        !string.IsNullOrWhiteSpace(lyrics)
        && Regex.Count(Regex.Replace(lyrics, @"\[[^\]\n]*\]", " "), @"\p{L}[\p{L}\p{M}'’]*") >= MinSungWords;

    private static double SecondsPerCharacter(IReadOnlyList<(double Seconds, string Text)> lines)
    {
        var paces = new List<double>();
        for (int i = 0; i + 1 < lines.Count; i++)
        {
            double gap = lines[i + 1].Seconds - lines[i].Seconds;
            int length = lines[i].Text.Trim().Length;
            if (length >= 8 && gap is > 0.8 and < 6) paces.Add(gap / length);
        }
        if (paces.Count < 4) return DefaultSecondsPerCharacter;
        paces.Sort();
        return paces[paces.Count / 2];
    }
}
