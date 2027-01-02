using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Vault;
using SLSKDONET.ViewModels.Vault;
using Xunit;

namespace SLSKDONET.Tests.Vault;

/// <summary>"Selected playlists" on the Backup page (#727): copy chosen playlists to a drive.</summary>
public sealed class DriveCopyServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-drivecopy-" + Guid.NewGuid().ToString("N"));
    private readonly string _music;
    private readonly string _drive;

    public DriveCopyServiceTests()
    {
        _music = Directory.CreateDirectory(Path.Combine(_dir, "music")).FullName;
        _drive = Directory.CreateDirectory(Path.Combine(_dir, "usb")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static DriveCopyService Service() =>
        new(new Mock<ILibraryService>().Object, NullLogger<DriveCopyService>.Instance);

    private PlaylistTrack Track(string artist, string title, int bytes = 1000, bool downloaded = true, int sort = 0)
    {
        var hash = Guid.NewGuid().ToString("N");
        string path = string.Empty;
        if (downloaded)
        {
            path = Path.Combine(_music, $"{artist} - {title}.mp3");
            File.WriteAllBytes(path, Enumerable.Repeat((byte)7, bytes).ToArray());
        }
        return new PlaylistTrack
        {
            Id = Guid.NewGuid(), TrackUniqueHash = hash, Artist = artist, Title = title,
            ResolvedFilePath = path, CanonicalDuration = 125_000, SortOrder = sort,
            Status = downloaded ? TrackStatus.Downloaded : TrackStatus.Missing,
        };
    }

    [Fact]
    public async Task Copy_PutsEachPlaylistInItsOwnFolder_WithAPlaylistFileThatWorksAnywhere()
    {
        var a = Track("Artist A", "First", sort: 0);
        var b = Track("Artist B", "Second", sort: 1);
        var missing = Track("Artist C", "Not Yet", downloaded: false, sort: 2);
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "Friday: Warm-up", new[] { b, missing, a });

        var result = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);

        Assert.Equal(2, result.Copied);
        Assert.Equal(1, result.NotDownloaded);
        Assert.True(result.IsHealthy);
        var folder = DriveCopyService.PlaylistFolder(_drive, playlist.Title);
        Assert.Equal(Path.Combine(_drive, "OrbitAudio", "Friday_ Warm-up"), folder);
        Assert.True(File.Exists(DriveCopyService.TrackPath(_drive, playlist.Title, a)));
        Assert.True(File.Exists(DriveCopyService.TrackPath(_drive, playlist.Title, b)));

        var m3u = DriveCopyService.PlaylistFile(_drive, playlist.Title);
        var bytes = File.ReadAllBytes(m3u);
        Assert.Equal((byte)'#', bytes[0]); // no byte-order mark: some players read it as part of the first line
        var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("#EXTM3U", lines[0]);
        Assert.Equal("#PLAYLIST:Friday: Warm-up", lines[1]);
        // Playlist order, file names only (the playlist file sits next to the songs), not-downloaded left out.
        Assert.Equal("#EXTINF:125,Artist B - Second", lines[2]);
        Assert.Equal(Path.GetFileName(DriveCopyService.TrackPath(_drive, playlist.Title, b)), lines[3]);
        Assert.Equal(Path.GetFileName(DriveCopyService.TrackPath(_drive, playlist.Title, a)), lines[5]);
        Assert.Equal(6, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains(_music, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CopyAgain_CopiesOnlyWhatChanged()
    {
        var a = Track("A", "One");
        var b = Track("B", "Two");
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "Set", new[] { a, b });
        await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);

        var again = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);
        Assert.Equal(0, again.Copied);
        Assert.Equal(2, again.AlreadyThere);

        File.WriteAllBytes(b.ResolvedFilePath, new byte[2000]); // a tag edit rewrote the file
        File.SetLastWriteTimeUtc(b.ResolvedFilePath, DateTime.UtcNow.AddMinutes(1));
        var plan = DriveCopyService.Plan(_drive, new[] { playlist });
        Assert.Equal(1, plan.ToCopy);
        Assert.Equal(2000, plan.BytesToCopy);

        var third = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);
        Assert.Equal(1, third.Copied);
        Assert.Equal(1, third.AlreadyThere);
        Assert.Equal(2000, new FileInfo(DriveCopyService.TrackPath(_drive, "Set", b)).Length);
    }

    [Fact]
    public void Plan_CountsSongsSizeAndWhatIsNotDownloaded()
    {
        var a = Track("A", "One", bytes: 300);
        var b = Track("B", "Two", bytes: 500);
        var c = Track("C", "Three", downloaded: false);
        var one = new DriveCopyPlaylist(Guid.NewGuid(), "One", new[] { a, c });
        var two = new DriveCopyPlaylist(Guid.NewGuid(), "Two", new[] { a, b, a }); // the same song twice goes on once

        var plan = DriveCopyService.Plan(_drive, new[] { one, two });

        Assert.Equal(2, plan.Playlists);
        Assert.Equal(5, plan.Tracks);
        Assert.Equal(1, plan.NotDownloaded);
        Assert.Equal(3, plan.ToCopy); // a in One, a and b in Two (each playlist folder has its own copy)
        Assert.Equal(1100, plan.BytesToCopy);
        Assert.Equal(1100, plan.BytesOnDrive);
    }

    [Fact]
    public async Task SameSongTwice_IsCopiedOnce_AndListedTwice()
    {
        var a = Track("A", "Replay");
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "Twice", new[] { a, a });

        var result = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);

        Assert.Equal(1, result.Copied);
        var lines = File.ReadAllLines(DriveCopyService.PlaylistFile(_drive, "Twice"));
        Assert.Equal(2, lines.Count(l => l.EndsWith(".mp3", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheDrive_RemembersItsPlaylists()
    {
        var one = new DriveCopyPlaylist(Guid.NewGuid(), "One", new[] { Track("A", "One") });
        var two = new DriveCopyPlaylist(Guid.NewGuid(), "Two", new[] { Track("B", "Two") });
        Assert.Empty(DriveCopyService.LoadRemembered(_drive));

        await Service().CopyAsync(_drive, new[] { one, two }, rekordboxFile: false);

        Assert.Equal(new[] { one.Id, two.Id }, DriveCopyService.LoadRemembered(_drive));
    }

    [Fact]
    public async Task TheBackupVault_IsRefusedAsADestination()
    {
        var vault = Directory.CreateDirectory(Path.Combine(_dir, "backup", VaultService.VaultFolderName)).FullName;
        File.WriteAllText(Path.Combine(vault, VaultService.ManifestFile), "{}");
        var inside = Directory.CreateDirectory(Path.Combine(vault, "Music")).FullName;

        Assert.NotNull(DriveCopyService.CheckDestination(vault));
        Assert.NotNull(DriveCopyService.CheckDestination(inside));
        Assert.Null(DriveCopyService.CheckDestination(_drive));
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "Set", new[] { Track("A", "One") });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().CopyAsync(inside, new[] { playlist }, rekordboxFile: false));
        Assert.False(Directory.Exists(Path.Combine(inside, DriveCopyService.MusicFolder)));
    }

    [Fact]
    public async Task RekordboxFile_WithoutTheExporter_IsReported_NotSilentlySkipped()
    {
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "Set", new[] { Track("A", "One") });

        var result = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: true);

        Assert.Equal(1, result.Copied);
        Assert.NotNull(result.RekordboxProblem);
        Assert.False(result.IsHealthy);
        Assert.Contains("Rekordbox file wasn't written", result.Summary);
    }

    [Fact]
    public async Task ListPlaylists_LeavesOutDeletedAndSmartPlaylists()
    {
        var library = new Mock<ILibraryService>();
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob>
        {
            new() { SourceTitle = "b set" },
            new() { SourceTitle = "Deleted", IsDeleted = true },
            new() { SourceTitle = "Smart", IsSmartPlaylist = true },
            new() { SourceTitle = "A set" },
        });
        var service = new DriveCopyService(library.Object, NullLogger<DriveCopyService>.Instance);

        var list = await service.ListPlaylistsAsync();

        Assert.Equal(new[] { "A set", "b set" }, list.Select(p => p.SourceTitle));
    }

    private string SongList(string folder) =>
        File.ReadAllText(Path.Combine(_drive, DriveCopyService.MusicFolder, folder, folder + ".m3u8"));

    [Fact]
    public async Task TwoPlaylistsWithOneName_EachKeepTheirOwnFolderAndSongList_AlsoWhenCopiedAloneLater()
    {
        var first = new DriveCopyPlaylist(Guid.NewGuid(), "House", new[] { Track("X", "One") });
        var second = new DriveCopyPlaylist(Guid.NewGuid(), "House", new[] { Track("X", "Two") });
        Assert.Equal(2, DriveCopyService.Plan(_drive, new[] { first, second }).ToCopy);

        await Service().CopyAsync(_drive, new[] { first, second }, rekordboxFile: false);

        Assert.Contains("X - One", SongList("House"));
        Assert.DoesNotContain("X - Two", SongList("House"));
        Assert.Contains("X - Two", SongList("House (2)"));

        // Alone, or in another order, each still goes to its own folder: nothing copied twice or overwritten.
        Assert.Equal(1, (await Service().CopyAsync(_drive, new[] { second }, rekordboxFile: false)).AlreadyThere);
        Assert.Equal(2, (await Service().CopyAsync(_drive, new[] { second, first }, rekordboxFile: false)).AlreadyThere);
        Assert.Contains("X - One", SongList("House"));
        Assert.Contains("X - Two", SongList("House (2)"));
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_drive, DriveCopyService.MusicFolder)).Length);
    }

    [Fact]
    public async Task ADriveFromBeforeFoldersWereRemembered_IsReused()
    {
        var playlist = new DriveCopyPlaylist(Guid.NewGuid(), "House", new[] { Track("X", "One") });
        await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);
        File.WriteAllText(Path.Combine(_drive, DriveCopyService.RememberFile), $"{{\"FormatVersion\":1,\"Playlists\":[\"{playlist.Id}\"]}}");

        var again = await Service().CopyAsync(_drive, new[] { playlist }, rekordboxFile: false);

        Assert.Equal((0, 1), (again.Copied, again.AlreadyThere));
    }

    [Fact]
    public async Task BackupPage_SelectedPlaylists_ChooseDriveTickCopy()
    {
        var one = new PlaylistJob { SourceTitle = "Warm-up", TotalTracks = 2 };
        var two = new PlaylistJob { SourceTitle = "Peak", TotalTracks = 1 };
        var tracks = new Dictionary<Guid, List<PlaylistTrack>>
        {
            [one.Id] = new() { Track("A", "One", sort: 0), Track("B", "Two", downloaded: false, sort: 1) },
            [two.Id] = new() { Track("C", "Three") },
        };
        var library = new Mock<ILibraryService>();
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob> { one, two });
        library.Setup(l => l.LoadPlaylistTracksAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => tracks[id]);
        var dialogs = new Mock<IDialogService>();
        dialogs.Setup(d => d.OpenFolderDialogAsync(It.IsAny<string>())).ReturnsAsync(_drive);
        var local = new VaultLocalState(Path.Combine(_dir, "vault-device.json"), NullLogger<VaultLocalState>.Instance);
        var vault = new VaultService(new Mock<Microsoft.EntityFrameworkCore.IDbContextFactory<SLSKDONET.Data.AppDbContext>>().Object,
            local, NullLogger<VaultService>.Instance);
        using var page = new VaultViewModel(vault, local, dialogs.Object, NullLogger<VaultViewModel>.Instance, null,
            new DriveCopyService(library.Object, NullLogger<DriveCopyService>.Instance));
        await page.LoadAsync();

        // Everything (the Vault) first; Selected playlists hides the Vault's cards and its "choose a backup drive" start.
        Assert.True(page.IsEverything);
        Assert.True(page.ShowNoVault);
        page.IsPlaylists = true;
        Assert.False(page.ShowNoVault);
        Assert.False(page.ShowVault);
        var vm = page.DriveCopy!;
        await vm.LoadAsync();
        Assert.Equal(new[] { "Peak", "Warm-up" }, vm.Rows.Select(r => r.Title));
        Assert.False(vm.CopyCommand.CanExecute(null)); // no drive, nothing ticked

        await vm.ChooseDriveCommand.ExecuteAsync(null);
        vm.Rows.Single(r => r.Title == "Warm-up").IsChecked = true;
        await WaitFor(() => vm.HasPlan);
        Assert.Contains("1 not downloaded yet", vm.PlanText);
        Assert.True(vm.CopyCommand.CanExecute(null));

        await vm.CopyCommand.ExecuteAsync(null);
        Assert.True(vm.HasHealthyResult, vm.ResultText ?? vm.ErrorText);
        Assert.StartsWith("Copied 1 song in 1 playlist", vm.ResultText);
        Assert.True(File.Exists(DriveCopyService.PlaylistFile(_drive, "Warm-up")));

        // Picking the same drive later starts with its playlists ticked.
        foreach (var row in vm.Rows) row.IsChecked = false;
        await vm.ChooseDriveCommand.ExecuteAsync(null);
        Assert.Equal(new[] { "Warm-up" }, vm.Rows.Where(r => r.IsChecked).Select(r => r.Title));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
