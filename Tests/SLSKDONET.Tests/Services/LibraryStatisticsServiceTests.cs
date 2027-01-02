using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services;
using SLSKDONET.Services.Statistics;
using SLSKDONET.ViewModels.Statistics;
using Xunit;

namespace SLSKDONET.Tests.Services;

public sealed class LibraryStatisticsServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("orbit-stats-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void TempoBars_HaveNoGaps_AndOutliersJoinTheLastBar()
    {
        var bars = LibraryStatisticsService.TempoBars(new[] { 174.0, 174.9, 160.0, 400.0 });
        Assert.Equal("160", bars[0].Label);
        Assert.Equal(new[] { 1, 0, 2, 0, 0, 0, 0, 1 }, bars.Select(b => b.Count));
        Assert.Empty(LibraryStatisticsService.TempoBars(Array.Empty<double>()));
    }

    [Fact]
    public void Months_AreTheLastTwelve_AcrossTheYearEnd_AndLeaveOlderOnesOut()
    {
        var now = new DateTime(2026, 2, 10);
        var bars = LibraryStatisticsService.Months(new[] { now, new DateTime(2025, 12, 31), new DateTime(2025, 3, 1), new DateTime(2025, 2, 28) }, now);
        Assert.Equal(12, bars.Count);
        Assert.Equal(("Mar", 1), (bars[0].Label, bars[0].Count));
        Assert.Equal(("Dec", 1), (bars[9].Label, bars[9].Count));
        Assert.Equal(("Feb", 1), (bars[11].Label, bars[11].Count));
    }

    [Theory]
    [InlineData("flac", 987, "FLAC")]
    [InlineData(".mp3", 320, "MP3 320")]
    [InlineData("mp3", 192, "MP3 below 320")]
    [InlineData("mp3", 0, "MP3")]
    [InlineData("", 320, "Unknown")]
    public void Formats_SayWhatPeopleCompare(string format, int bitrate, string expected) =>
        Assert.Equal(expected, LibraryStatisticsService.FormatName(format, bitrate));

    [Fact]
    public void Database_CountsRowsPerTable_LargestFirst_AndFindsBackups()
    {
        var path = Path.Combine(_dir, "library.db");
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE Small(a); CREATE TABLE \"Big\"(a); CREATE TABLE __EFMigrationsHistory(a); CREATE TABLE Tracks_fts_data(a); INSERT INTO Small VALUES(1); INSERT INTO Big VALUES(1),(2),(3);";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(0, LibraryStatisticsService.ReadDatabase(path).BackupCount);
        Directory.CreateDirectory(Path.Combine(_dir, "Backups"));
        File.WriteAllBytes(Path.Combine(_dir, "Backups", "library.manual.1.db"), new byte[10]);

        var stats = LibraryStatisticsService.ReadDatabase(path);
        Assert.Equal(new[] { ("Big", 3L), ("Small", 1L) }, stats.Tables);
        Assert.Equal((1, 10L), (stats.BackupCount, stats.BackupBytes));
        Assert.NotNull(stats.LastBackupUtc);
        Assert.Null(stats.LastCleanUpUtc);
        Assert.True(stats.FileBytes > 0);
    }

    private sealed class Broken : LibraryStatisticsService
    {
        public bool Fail = true;
        public override Task<TrackStatistics> LoadTracksAsync() => Fail
            ? Task.FromException<TrackStatistics>(new IOException("locked"))
            : Task.FromResult(new TrackStatistics(0, 0, 0, 0, 0, None, None, None, None, None, None, None, None, None));
        public override Task<DatabaseStatistics> LoadDatabaseAsync() =>
            Task.FromResult(new DatabaseStatistics("x.db", 1, 0, 0, 0, 0, null, null, Array.Empty<(string, long)>()));
        private static readonly StatCount[] None = Array.Empty<StatCount>();
    }

    [Fact]
    public async Task AFailure_IsShownAsAFailure_AndTryAgainRecovers()
    {
        var service = new Broken();
        var vm = new StatisticsViewModel(service, NullLogger<StatisticsViewModel>.Instance);
        await vm.LoadAsync();
        Assert.True(vm.HasError);
        Assert.False(vm.ShowEmpty || vm.ShowTracks || vm.ShowDatabase || vm.IsLoading);

        service.Fail = false;
        await vm.LoadAsync();
        Assert.False(vm.HasError);
        Assert.True(vm.ShowEmpty && vm.ShowDatabase);
    }

    [Fact]
    public void Words_AreReadable()
    {
        Assert.Equal("Tracks in playlists", StatisticsViewModel.FriendlyTable("PlaylistTracks"));
        Assert.Equal("Audio features", StatisticsViewModel.FriendlyTable("audio_features"));
        Assert.Equal("Cue points", StatisticsViewModel.FriendlyTable("CuePoints"));
        Assert.Equal("5 h 59 min", StatisticsViewModel.PlayingTime(21599));
        Assert.Equal("2 d 1 h", StatisticsViewModel.PlayingTime(49 * 3600));
        var now = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal("Never", StatisticsViewModel.Ago(null, now));
        Assert.Equal("1 day ago", StatisticsViewModel.Ago(now.AddDays(-1), now));
    }
}
