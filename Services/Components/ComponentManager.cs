using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace SLSKDONET.Services.Components;

public enum ComponentState
{
    /// <summary>Can be downloaded.</summary>
    NotInstalled,
    Installing,
    /// <summary>Downloaded (or found elsewhere on this PC).</summary>
    Installed,
    /// <summary>Ships with ORBIT and is present.</summary>
    Included,
    /// <summary>Ships with ORBIT but the file is gone.</summary>
    Missing,
    /// <summary>Not available for this platform.</summary>
    Unsupported,
}

public sealed record ComponentResult(bool Success, string Message);

/// <summary>
/// Downloads, verifies and removes components (<see cref="ComponentCatalog"/>). Every file is checked against
/// its pinned SHA-256 and size before it is used; a failed or cancelled download leaves nothing behind and
/// is reported as failed, never as installed.
/// </summary>
public sealed class ComponentManager
{
    private readonly HttpClient _http;
    private readonly ILogger<ComponentManager>? _logger;
    private readonly ConcurrentDictionary<string, bool> _installing = new();

    public ComponentManager(IReadOnlyList<ComponentDefinition> components, ILogger<ComponentManager>? logger = null, HttpMessageHandler? handler = null)
    {
        Components = components;
        _logger = logger;
        _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        _http.Timeout = Timeout.InfiniteTimeSpan; // large files; cancellation comes from the caller
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ORBIT-Components/1.0");
    }

    public IReadOnlyList<ComponentDefinition> Components { get; }

    /// <summary>Raised with the component id whenever its state may have changed.</summary>
    public event Action<string>? Changed;

    public ComponentDefinition? Find(string id) => Components.FirstOrDefault(c => c.Id == id);

    public ComponentState StateOf(ComponentDefinition component)
    {
        if (_installing.ContainsKey(component.Id)) return ComponentState.Installing;
        bool present = SafePresent(component);
        if (component.Kind == ComponentKind.Bundled)
            return present ? ComponentState.Included : ComponentState.Missing; // downloadable again when CanDownload
        if (present) return ComponentState.Installed;
        return component.CanDownload ? ComponentState.NotInstalled : ComponentState.Unsupported;
    }

    private bool SafePresent(ComponentDefinition component)
    {
        try { return component.IsPresent(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "[Components] Couldn't check {Component}", component.Id);
            return false;
        }
    }

    /// <summary>Downloads and verifies every file of <paramref name="component"/>. Progress is 0..1 over all its files.</summary>
    public async Task<ComponentResult> InstallAsync(ComponentDefinition component, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!component.CanDownload)
            return new ComponentResult(false, component.ManualHint ?? $"{component.Name} can't be downloaded on this PC.");
        if (!_installing.TryAdd(component.Id, true))
            return new ComponentResult(false, $"{component.Name} is already downloading.");
        Changed?.Invoke(component.Id);
        try
        {
            if (component.CustomInstall is { } custom)
            {
                var (ok, message) = await custom(progress, ct).ConfigureAwait(false);
                return new ComponentResult(ok, message);
            }
            return await DownloadAllAsync(component, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ComponentResult(false, $"{component.Name}: download cancelled. Nothing was installed.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or ComponentVerificationException)
        {
            _logger?.LogError(ex, "[Components] Installing {Component} failed", component.Id);
            return new ComponentResult(false, $"{component.Name} couldn't be installed: {ex.Message}");
        }
        finally
        {
            _installing.TryRemove(component.Id, out _);
            Changed?.Invoke(component.Id);
        }
    }

    private async Task<ComponentResult> DownloadAllAsync(ComponentDefinition component, IProgress<double>? progress, CancellationToken ct)
    {
        var dir = component.InstallDirectory ?? throw new InvalidOperationException($"{component.Id} has no install folder.");
        Directory.CreateDirectory(dir);

        // Files already there and correct (an earlier, partly finished download) aren't fetched again.
        var todo = component.Downloads.Where(d => !IsVerified(Path.Combine(dir, d.TargetFileName), d)).ToList();
        long total = Math.Max(1, todo.Sum(d => d.SizeBytes));
        EnsureFreeSpace(dir, todo.Sum(d => d.SizeBytes) * 2); // archive + extracted copy at worst

        long done = 0;
        foreach (var file in todo)
        {
            long before = done;
            var fileProgress = new Progress<long>(bytes => progress?.Report(Math.Min(1.0, (before + bytes) / (double)total)));
            await DownloadOneAsync(dir, file, fileProgress, ct).ConfigureAwait(false);
            done += file.SizeBytes;
            progress?.Report(Math.Min(1.0, done / (double)total));
        }
        progress?.Report(1.0);
        _logger?.LogInformation("[Components] Installed {Component} into {Dir}", component.Id, dir);
        return new ComponentResult(true, component.RestartToUse ? $"{component.Name} installed. Restart ORBIT to use it." : $"{component.Name} installed.");
    }

    private async Task DownloadOneAsync(string dir, ComponentDownload file, IProgress<long> progress, CancellationToken ct)
    {
        var target = Path.Combine(dir, file.TargetFileName);
        var partial = target + ".partial";
        var extracted = target + ".extracting";
        try
        {
            using (var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 20];
                long read = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    read += n;
                    progress.Report(read);
                }
                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (read != file.SizeBytes || !string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ComponentVerificationException($"the download from {new Uri(file.Url).Host} isn't the expected file (size {SLSKDONET.Utils.CountFormat.N(read)} bytes, checksum {actual[..12]}…). It was deleted.");
            }

            if (file.ArchiveEntry is { } entry)
            {
                ExtractEntry(partial, file.Url, entry, extracted);
                File.Move(extracted, target, overwrite: true);
                File.Delete(partial);
            }
            else
            {
                File.Move(partial, target, overwrite: true);
            }

            if (file.Executable && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        finally
        {
            TryDelete(partial);
            TryDelete(extracted);
        }
    }

    /// <summary>Takes one named file out of a .zip or .tar.gz.</summary>
    internal static void ExtractEntry(string archive, string url, string entryName, string destination)
    {
        if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archive);
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/') == entryName)
                ?? throw new InvalidDataException($"{entryName} isn't in the downloaded archive.");
            entry.ExtractToFile(destination, overwrite: true);
            return;
        }
        if (url.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || url.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            using var tar = new TarReader(gz);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.Name.TrimStart('.', '/') != entryName || entry.DataStream is null) continue;
                using var output = File.Create(destination);
                entry.DataStream.CopyTo(output);
                return;
            }
            throw new InvalidDataException($"{entryName} isn't in the downloaded archive.");
        }
        throw new InvalidDataException($"Unknown archive type: {url}");
    }

    /// <summary>Deletes the files ORBIT downloaded for <paramref name="component"/>.</summary>
    public ComponentResult Remove(ComponentDefinition component)
    {
        if (!component.CanRemove || component.InstallDirectory is not { } dir)
            return new ComponentResult(false, $"{component.Name} wasn't downloaded by ORBIT, so there's nothing to remove here.");
        try
        {
            foreach (var file in component.Downloads)
                TryDeleteOrThrow(Path.Combine(dir, file.TargetFileName));
            _logger?.LogInformation("[Components] Removed {Component}", component.Id);
            return new ComponentResult(true, $"{component.Name} removed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "[Components] Removing {Component} failed", component.Id);
            return new ComponentResult(false, $"{component.Name} couldn't be removed (is it in use?): {ex.Message}");
        }
        finally
        {
            Changed?.Invoke(component.Id);
        }
    }

    private static bool IsVerified(string path, ComponentDownload file)
    {
        if (!File.Exists(path)) return false;
        if (file.ArchiveEntry != null) return true; // the archive's hash was checked when it was extracted
        if (new FileInfo(path).Length != file.SizeBytes) return false;
        using var stream = File.OpenRead(path);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), file.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureFreeSpace(string dir, long bytes)
    {
        if (bytes <= 0) return;
        var root = Path.GetPathRoot(Path.GetFullPath(dir));
        if (string.IsNullOrEmpty(root)) return;
        var free = new DriveInfo(root).AvailableFreeSpace;
        if (free < bytes)
            throw new IOException($"not enough free space on {root} ({SLSKDONET.Utils.CountFormat.N(free / 1_048_576)} MB free, {SLSKDONET.Utils.CountFormat.N(bytes / 1_048_576)} MB needed).");
    }

    private void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "[Components] Couldn't delete the leftover {Path}", path);
        }
    }

    private static void TryDeleteOrThrow(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

/// <summary>A download didn't match its pinned size or checksum.</summary>
public sealed class ComponentVerificationException : Exception
{
    public ComponentVerificationException(string message) : base(message) { }
}
