using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Services.Update;

/// <summary>Downloads an update and hands it over only when it is the file that was published.</summary>
public static class UpdateDownloader
{
    private const string Sha256Prefix = "sha256:";

    /// <summary>Without a checksum there is nothing to check the file against, so it is never started.</summary>
    public static bool CanVerify(GitHubAsset asset) => ExpectedHash(asset) is not null;

    /// <summary>
    /// The path of the checked file, in a new folder of its own so nothing else in the temp folder sits beside the
    /// installer. A file that doesn't match is deleted and <see cref="InvalidDataException"/> thrown.
    /// </summary>
    public static async Task<string> DownloadVerifiedAsync(HttpClient http, GitHubAsset asset, CancellationToken ct = default)
    {
        var expected = ExpectedHash(asset)
            ?? throw new InvalidDataException("This release has no checksum, so the download can't be checked.");

        var folder = Directory.CreateTempSubdirectory("orbit-update-").FullName;
        try
        {
            var path = Path.Combine(folder, Path.GetFileName(new Uri(asset.BrowserDownloadUrl).AbsolutePath));
            using (var response = await http.GetAsync(asset.BrowserDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = File.Create(path);
                await source.CopyToAsync(target, ct).ConfigureAwait(false);
            }

            byte[] actual;
            await using (var file = File.OpenRead(path))
                actual = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);

            if (!actual.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("The downloaded file is not the one that was published. It was deleted and not started.");
            return path;
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
    }

    private static byte[]? ExpectedHash(GitHubAsset asset)
    {
        if (asset.Digest?.StartsWith(Sha256Prefix, StringComparison.OrdinalIgnoreCase) != true)
            return null;
        try
        {
            var hash = Convert.FromHexString(asset.Digest.AsSpan(Sha256Prefix.Length));
            return hash.Length == SHA256.HashSizeInBytes ? hash : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
