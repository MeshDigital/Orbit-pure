using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Library;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>What empty pages offer to begin with: connected drives, missing tracks and earlier searches.</summary>
[Collection(NonParallelCollection.Name)]
public sealed class StartOptionsTests
{
    [Fact]
    public async Task Drives_LeaveOutTheOnesHoldingTheLibraryAndTheSystem()
    {
        var home = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!;
        var library = OperatingSystem.IsWindows() ? @"X:\" : "/Volumes/Music/";
        var stick = OperatingSystem.IsWindows() ? @"Y:\" : "/Volumes/Stick/";
        var config = new AppConfig { LibraryRootPaths = new List<string> { library + "House" }, DownloadDirectory = null };
        var drives = new ConnectedDrives(config, NullLogger<ConnectedDrives>.Instance)
        {
            Source = () => new[] { home, library, stick }.Select(r => new ConnectedDrive(r, r, 1, 2)).ToList(),
        };
        Assert.Equal(new[] { stick }, (await drives.GetAsync()).Select(d => d.Root));
    }

    [Fact]
    public async Task Drives_ReadFromThisComputer_NeverThrows()
        => Assert.All(await new ConnectedDrives(new AppConfig(), NullLogger<ConnectedDrives>.Instance).GetAsync(), d => Assert.True(d.TotalBytes > 0));

    [Fact]
    public async Task WantedTracks_AreMissing_Once_NewestFirst_AndNotFromDeletedPlaylists()
    {
        var tag = "wanted-" + Guid.NewGuid().ToString("N")[..8];
        var future = DateTime.UtcNow.AddYears(5); // before anything other tests leave behind
        await using var db = new AppDbContext();
        var (kept, deleted) = (Guid.NewGuid(), Guid.NewGuid());
        db.Projects.Add(new PlaylistJobEntity { Id = kept, SourceTitle = tag, SourceType = "Manual" });
        db.Projects.Add(new PlaylistJobEntity { Id = deleted, SourceTitle = tag, SourceType = "Manual", IsDeleted = true });
        PlaylistTrackEntity Row(Guid list, string title, int minutes, TrackStatus status = TrackStatus.Missing) => new()
            { Id = Guid.NewGuid(), PlaylistId = list, Artist = tag, Title = title, TrackUniqueHash = tag + title, Status = status, ResolvedFilePath = "", AddedAt = future.AddMinutes(minutes) };
        db.PlaylistTracks.AddRange(Row(kept, "old", 1), Row(kept, "new", 5), Row(kept, "NEW", 4), Row(kept, "have", 6, TrackStatus.Downloaded), Row(deleted, "gone", 7));
        await db.SaveChangesAsync();
        try
        {
            Assert.Equal("1.1 TB free of 1.8 TB", new ConnectedDrive("", "", 1_240_000_000_000, 2_000_000_000_000).SpaceText);
            Assert.Equal(new[] { new WantedTrack(tag, "new", tag), new WantedTrack(tag, "old", tag) }, await WantedTracksQuery.GetAsync(2));
        }
        finally
        {
            db.PlaylistTracks.RemoveRange(db.PlaylistTracks.Where(t => t.Artist == tag));
            db.Projects.RemoveRange(db.Projects.Where(p => p.SourceTitle == tag));
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public void RecentSearches_SurviveARestart_AndADamagedFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-recent-{Guid.NewGuid():N}.json");
        RecentSearchStore Open() => new(path, NullLogger<RecentSearchStore>.Instance);
        try
        {
            Assert.Empty(Open().Load());
            Open().Save(new[] { "Netsky Rio", "Calibre" });
            Assert.Equal(new[] { "Netsky Rio", "Calibre" }, Open().Load());
            File.WriteAllText(path, "{oops");
            Assert.Empty(Open().Load());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
