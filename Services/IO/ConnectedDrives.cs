using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Utils;

namespace SLSKDONET.Services.IO;

/// <summary>A drive the user can pick: "Samsung T7 (E:)", "1.2 TB free of 2.0 TB".</summary>
public sealed record ConnectedDrive(string Root, string Name, long FreeBytes, long TotalBytes)
{
    public string SpaceText => $"{Size(FreeBytes)} free of {Size(TotalBytes)}";

    private const double Terabyte = 1024d * 1024 * 1024 * 1024;
    private static string Size(long bytes) => bytes >= Terabyte ? NumFormat.F(bytes / Terabyte) + " TB" : NumFormat.Size(bytes);
}

/// <summary>
/// The USB sticks, external disks and extra disks connected now, so Intake and Backup can offer them by name.
/// Left out: the system disk, disks holding the library (taking those in finds only duplicates, and a backup
/// there is lost with the original), network drives (asking one that is away can hang) and CD drives.
/// "Choose drive or folder…" still reaches all of them.
/// </summary>
public sealed class ConnectedDrives
{
    private readonly AppConfig _config;
    private readonly ILogger<ConnectedDrives> _logger;

    public ConnectedDrives(AppConfig config, ILogger<ConnectedDrives> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>What the computer reports; replaceable so tests and pictures don't depend on this one's drives.</summary>
    public Func<IReadOnlyList<ConnectedDrive>>? Source { get; set; }

    public Task<IReadOnlyList<ConnectedDrive>> GetAsync() => Task.Run(() =>
    {
        var used = _config.LibraryRootPaths.Append(_config.DownloadDirectory ?? string.Empty)
            .Append(Environment.GetFolderPath(Environment.SpecialFolder.System))
            .Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return Outside((Source ?? Read)(), used);
    });

    /// <summary>The drives none of <paramref name="paths"/> is on.</summary>
    internal static IReadOnlyList<ConnectedDrive> Outside(IEnumerable<ConnectedDrive> drives, IEnumerable<string> paths)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var used = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return drives.Where(d => !used.Any(p => p.StartsWith(d.Root, comparison))).OrderBy(d => d.Root, StringComparer.Ordinal).ToList();
    }

    private IReadOnlyList<ConnectedDrive> Read()
    {
        var found = new List<ConnectedDrive>();
        DriveInfo[] all;
        try
        {
            all = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Listing the connected drives failed");
            return found;
        }

        foreach (var drive in all)
        {
            try
            {
                if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed) || !drive.IsReady || drive.TotalSize == 0) continue;
                // Outside Windows every mounted system volume is a "drive"; the user's own are mounted under these.
                if (!OperatingSystem.IsWindows() && !new[] { "/Volumes/", "/media/", "/run/media/", "/mnt/" }.Any(drive.Name.StartsWith)) continue;
                found.Add(new ConnectedDrive(drive.Name, NameOf(drive), drive.AvailableFreeSpace, drive.TotalSize));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Drive {Drive} could not be read", drive.Name); // pulled out, or locked by BitLocker
            }
        }
        return found;
    }

    private static string NameOf(DriveInfo drive)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFileName(drive.Name.TrimEnd('/'));
        var letter = drive.Name.TrimEnd('\\');
        return string.IsNullOrWhiteSpace(drive.VolumeLabel) ? $"Drive {letter}" : $"{drive.VolumeLabel} ({letter})";
    }
}
