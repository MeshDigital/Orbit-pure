using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SLSKDONET.Services.Downloads;

/// <summary>
/// LF3 (#345): where a download's <c>.part</c> lives while it is in flight. Downloads write into a
/// hidden staging folder under the download directory and are only moved to their final template path
/// (via <c>MoveAtomicAsync</c>) after the transfer and verification succeed, so a failed download never
/// leaves a file inside the library tree.
/// </summary>
public static class DownloadStagingPath
{
    public const string StagingFolderName = ".orbit-staging";

    /// <summary>The hidden staging directory under the download directory.</summary>
    public static string GetStagingDirectory(string downloadDir)
    {
        if (string.IsNullOrWhiteSpace(downloadDir))
            throw new ArgumentException("A download directory is required.", nameof(downloadDir));
        return Path.Combine(downloadDir, StagingFolderName);
    }

    /// <summary>The one true <c>.part</c> path for a track hash, inside the staging directory.</summary>
    public static string GetPartPath(string downloadDir, string hash) =>
        Path.Combine(GetStagingDirectory(downloadDir), FileName(hash) + PartFileGuard.PartSuffix);

    /// <summary>Not allowed in a Windows file name, on every system: a music folder can be on a shared drive.</summary>
    private static readonly SearchValues<char> Forbidden = SearchValues.Create(Enumerable.Range(0, 32).Select(i => (char)i).Concat("<>:\"/\\|?*").ToArray());

    private const int LongestName = 150;

    /// <summary>
    /// A track hash is its artist and title, so it can hold a "?" or "*" ("*NSYNC"), and no such file can be made.
    /// Those names, and very long ones, get a safe spelling that is the same every time and different for every track.
    /// All others stay as they are, so a half-finished download is still found.
    /// </summary>
    private static string FileName(string hash)
    {
        if (hash.Length <= LongestName && hash.AsSpan().IndexOfAny(Forbidden) < 0) return hash;
        var safe = string.Concat(hash.Select(c => Forbidden.Contains(c) ? '_' : c));
        int length = Math.Min(safe.Length, LongestName - 17);
        if (length < safe.Length && char.IsHighSurrogate(safe[length - 1])) length--;
        return $"{safe[..length]}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash)), 0, 8).ToLowerInvariant()}";
    }
}
