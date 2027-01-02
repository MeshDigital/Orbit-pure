using System;
using System.Text.RegularExpressions;

namespace SLSKDONET.Utils;

/// <summary>
/// Library identity is "artist-title" (<see cref="TrackHashUtil"/>), which can't hold a radio edit and an
/// extended version tagged with the same title. The second version gets its length in front:
/// <c>480s~artist-title</c>. In front, because the names of files copied to a USB drive carry only the
/// first characters of the hash, and two versions must not get one file name.
/// </summary>
public static partial class TrackVersionHash
{
    /// <summary>Lengths this close are the same recording in another encoding.</summary>
    public const int ToleranceSeconds = 2;

    [GeneratedRegex(@"^\d+s~", RegexOptions.CultureInvariant)]
    private static partial Regex Prefix();

    public static string ForVersion(string identity, int seconds) => $"{seconds}s~{IdentityOf(identity)}";

    /// <summary>The "artist-title" part, whichever version the hash names.</summary>
    public static string IdentityOf(string hash) => Prefix().Replace(hash, string.Empty, 1);

    /// <summary>An unknown length can't tell two versions apart, so it counts as the same.</summary>
    public static bool SameLength(int? a, int? b) =>
        a is not > 0 || b is not > 0 || Math.Abs(a.Value - b.Value) <= ToleranceSeconds;
}
