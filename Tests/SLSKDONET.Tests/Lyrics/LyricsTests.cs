using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Services.Lyrics;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Lyrics;

public sealed class LrclibLyricsServiceTests
{
    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"lyrics-{Guid.NewGuid():N}").Options;
    private readonly FakeSite _site = new();
    private readonly LrclibLyricsService _service;

    public LrclibLyricsServiceTests()
    {
        _service = new LrclibLyricsService(new HttpClient(_site), new Factory(_options), NullLogger<LrclibLyricsService>.Instance)
        {
            RetryDelay = TimeSpan.Zero,
        };
        using var db = new AppDbContext(_options);
        db.AudioFeatures.Add(new AudioFeaturesEntity { TrackUniqueHash = "t", TrackDuration = 240 });
        db.SaveChanges();
    }

    private const string Song = """{"trackName":"Latch","artistName":"Disclosure, Sam Smith","duration":%D%,"instrumental":false,"plainLyrics":"one\ntwo","syncedLyrics":"[00:10.50]one\n[01:02.00]two"}""";
    private static string Record(double duration) => "[" + Song.Replace("%D%", FormattableString.Invariant($"{duration}")) + "]";

    private Task<TrackLyrics?> Get(string title = "Latch (feat. Sam Smith) [Extended Mix]", string artist = "Disclosure") =>
        _service.GetAsync("t", artist, title, filePath: null);

    [Fact]
    public async Task SameLength_GivesTimedLyrics_AndSendsOnlyArtistAndTitle()
    {
        _site.Reply(Record(241));
        var lyrics = await Get();

        Assert.True(lyrics!.IsTimed);
        Assert.Equal(new[] { new LyricLine(10.5, "one"), new LyricLine(62, "two") }, lyrics.Lines);
        Assert.Equal("https://lrclib.net/api/search?artist_name=Disclosure&track_name=Latch", Assert.Single(_site.Requests));
    }

    [Fact]
    public async Task OtherEdit_GivesTheWordsWithoutItsTiming()
    {
        _site.Reply(Record(256));
        var lyrics = await Get();
        Assert.False(lyrics!.IsTimed);
        Assert.Equal(new[] { "one", "two" }, lyrics.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task Remix_NeverGetsTheOriginalsTiming()
    {
        _site.Reply(Record(240));
        Assert.False((await Get("Latch (Zeds Dead Remix)"))!.IsTimed);
    }

    [Fact]
    public async Task AnotherSongOrArtist_IsNotUsed()
    {
        _site.Reply(Record(240).Replace("Disclosure, Sam Smith", "Someone Else"));
        Assert.Null(await Get());
    }

    [Fact]
    public async Task Answers_AreKept_AndNotFoundIsTriedAgainAfterAMonth()
    {
        _site.Reply("[]");
        Assert.Null(await Get());
        int asked = _site.Requests.Count;
        Assert.Null(await Get());
        Assert.Equal(asked, _site.Requests.Count);

        using (var db = new AppDbContext(_options))
        {
            db.TrackLyrics.Single().FetchedAt = DateTime.UtcNow.AddDays(-31);
            db.SaveChanges();
        }
        _site.Reply(Record(240));
        Assert.True((await Get())!.IsTimed);
        asked = _site.Requests.Count;
        Assert.True((await Get())!.IsTimed);
        Assert.Equal(asked, _site.Requests.Count);
    }

    [Fact]
    public async Task SiteDown_IsAnError_NotNoLyrics()
    {
        _site.Reply("", HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() => Get());
        Assert.Equal(3, _site.Requests.Count);
        using var db = new AppDbContext(_options);
        Assert.Empty(db.TrackLyrics);
    }

    [Fact]
    public async Task InstrumentalVersion_IsNotLookedUp()
    {
        Assert.True((await Get("Latch (Instrumental)"))!.IsInstrumental);
        Assert.Empty(_site.Requests);
    }

    [Theory]
    [InlineData("Latch (feat. Sam Smith) [Extended Mix]", "Latch")]
    [InlineData("Titanium - Radio Edit", "Titanium")]
    [InlineData("Feel So Close ft. Someone", "Feel So Close")]
    [InlineData("Song 2 - 2012 Remastered", "Song 2")]
    [InlineData("Birds (Feathers)", "Birds (Feathers)")]
    [InlineData("(I Can't Get No) Satisfaction", "(I Can't Get No) Satisfaction")]
    public void SongTitle_DropsOnlyVersionInfo(string title, string expected) =>
        Assert.Equal(expected, LrclibLyricsService.SongTitle(title));

    [Fact]
    public void ParseLrc_RepeatedLines_InTimeOrder_WithoutMetadata() =>
        Assert.Equal(
            new[] { new LyricLine(5, "chorus"), new LyricLine(8.25, "verse"), new LyricLine(65, "chorus") },
            LrclibLyricsService.ParseLrc("[ar:Someone]\n[00:05.00][01:05.00] chorus\r\n[00:08.25]verse"));

    private sealed class FakeSite : HttpMessageHandler
    {
        private string _json = "[]";
        private HttpStatusCode _status = HttpStatusCode.OK;
        public List<string> Requests { get; } = new();
        public void Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => (_json, _status) = (json, status);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}

public sealed class LyricsViewModelTests
{
    private readonly FakeLyrics _service = new();
    private readonly AppConfig _config = new();
    private readonly PlaylistTrack _track = new() { TrackUniqueHash = "a", Artist = "Artist", Title = "Title" };

    private LyricsViewModel Vm() => new(_service, _config, NullLogger<LyricsViewModel>.Instance);

    [Fact]
    public async Task NothingIsLookedUp_UntilThePanelIsOpen_AndLyricsAreTurnedOn()
    {
        var vm = Vm();
        vm.SetTrack(_track);
        vm.IsOpen = true;
        Assert.True(vm.NeedsConsent);
        Assert.Equal(0, _service.Calls);

        vm.TurnOnCommand.Execute().Subscribe();
        await vm.Loading;
        Assert.False(vm.NeedsConsent);
        Assert.Equal(1, _service.Calls);
        Assert.Equal(2, vm.Lines.Count);

        vm.IsOpen = false;
        vm.SetTrack(new PlaylistTrack { TrackUniqueHash = "b", Artist = "Artist", Title = "Other" });
        Assert.Equal(1, _service.Calls);
    }

    [Fact]
    public async Task FollowsThePlayhead_AndALineSeeks()
    {
        _config.LyricsEnabled = true;
        double? sought = null;
        var vm = Vm();
        vm.Seek = s => sought = s;
        vm.SetTrack(_track);
        vm.IsOpen = true;
        await vm.Loading;

        vm.SetPosition(5);
        Assert.Equal(-1, vm.CurrentIndex);
        vm.SetPosition(25);
        Assert.Equal(1, vm.CurrentIndex);
        Assert.True(vm.Lines[1].IsCurrent);
        vm.SetPosition(12); // seeking back
        Assert.True(vm.Lines[0].IsCurrent);
        Assert.False(vm.Lines[1].IsCurrent);

        vm.Lines[1].SeekCommand.Execute().Subscribe();
        Assert.Equal(20, sought);
    }

    [Fact]
    public async Task ClosedDuringALookup_LoadsWhenReopened()
    {
        _config.LyricsEnabled = true;
        _service.Gate = new TaskCompletionSource();
        var vm = Vm();
        vm.SetTrack(_track);
        vm.IsOpen = true;
        Assert.True(vm.IsLoading);
        vm.IsOpen = false;
        await vm.Loading;
        Assert.False(vm.IsLoading);

        _service.Gate = null;
        vm.IsOpen = true;
        await vm.Loading;
        Assert.Equal(2, vm.Lines.Count);
    }

    [Fact]
    public async Task SiteUnreachable_SaysSo_AndCanBeRetried()
    {
        _config.LyricsEnabled = true;
        _service.Fail = true;
        var vm = Vm();
        vm.SetTrack(_track);
        vm.IsOpen = true;
        await vm.Loading;
        Assert.True(vm.CanRetry);
        Assert.Contains("can't be reached", vm.Status);

        _service.Fail = false;
        vm.RetryCommand.Execute().Subscribe();
        await vm.Loading;
        Assert.False(vm.CanRetry);
        Assert.Equal(2, vm.Lines.Count);
    }

    [Fact]
    public void TheSetting_IsOffByDefault_AndSurvivesARestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"orbit-lyrics-{Guid.NewGuid():N}.ini");
        try
        {
            Assert.False(new AppConfig().LyricsEnabled);
            new ConfigManager(path).Save(new AppConfig { LyricsEnabled = true });
            Assert.True(new ConfigManager(path).Load().LyricsEnabled);
        }
        finally { File.Delete(path); }
    }

    private sealed class FakeLyrics : ILyricsService
    {
        public int Calls;
        public bool Fail;
        public TaskCompletionSource? Gate;

        public async Task<TrackLyrics?> GetAsync(string trackHash, string artist, string title, string? filePath, CancellationToken ct = default)
        {
            Calls++;
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            if (Fail) throw new HttpRequestException("offline");
            return new TrackLyrics(new[] { new LyricLine(10, "one"), new LyricLine(20, "two") }, IsTimed: true);
        }
    }
}

public sealed class CueForgeLyricsLaneTests
{
    private readonly AppConfig _config = new();
    private readonly StubLyrics _lyrics = new();

    private CueForgeViewModel CreateVm()
    {
        var cues = new Moq.Mock<SLSKDONET.Services.ICuePointService>();
        cues.Setup(s => s.GetByTrackIdAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CuePointEntity>());

        var transport = new Moq.Mock<ICueForgeTransport> { DefaultValue = Moq.DefaultValue.Mock };
        transport.SetupGet(t => t.CurrentTrackChanged).Returns(System.Reactive.Linq.Observable.Never<CueForgeTrackRef>());
        transport.SetupGet(t => t.PositionChanged).Returns(System.Reactive.Linq.Observable.Never<(double, double)>());
        transport.SetupGet(t => t.IsPlayingChanged).Returns(System.Reactive.Linq.Observable.Never<bool>());
        transport.SetupGet(t => t.IncomingMixChanged).Returns(System.Reactive.Linq.Observable.Never<CueForgeIncomingMixInfo>());

        return new CueForgeViewModel(
            cues.Object, transport.Object, _config,
            ui: a => { a(); return Task.CompletedTask; },
            lyricsService: _lyrics);
    }

    [Fact]
    public async Task OffByDefault_NeverLooksUpUntilEnabledAndShown()
    {
        using var vm = CreateVm();
        await vm.LoadTrackAsync("h1", "Latch", "Disclosure");
        await vm.LyricsLoading;
        Assert.Equal(0, _lyrics.Calls);

        vm.ShowLyrics = true;
        await vm.LyricsLoading;
        Assert.Equal(0, _lyrics.Calls);
        Assert.True(vm.NeedsLyricsConsent);
        Assert.False(string.IsNullOrWhiteSpace(vm.LyricsStatus));

        vm.EnableLyricsCommand.Execute().Subscribe();
        await vm.LyricsLoading;
        Assert.Equal(1, _lyrics.Calls);
        Assert.False(vm.NeedsLyricsConsent);
        Assert.Equal(2, vm.TimedLyricLines!.Count);
        Assert.Equal("2 timed lines", vm.LyricsStatus);
    }

    [Fact]
    public async Task NoMatch_AndUntimedWords_ShowClearStatusNeverBlank()
    {
        _config.LyricsEnabled = true;
        _config.WaveformShowLyrics = true;
        using var vm = CreateVm();

        _lyrics.Result = null;
        await vm.LoadTrackAsync("h-none", "Unknown", "Artist");
        await vm.LyricsLoading;
        Assert.Null(vm.TimedLyricLines);
        Assert.Equal("No lyrics found.", vm.LyricsStatus);

        _lyrics.Result = new TrackLyrics(new[] { new LyricLine(0, "words only") }, IsTimed: false);
        await vm.LoadTrackAsync("h-words", "Edit", "Artist");
        await vm.LyricsLoading;
        Assert.Null(vm.TimedLyricLines);
        Assert.Contains("Words only", vm.LyricsStatus);
    }

    [Fact]
    public async Task SiteUnreachable_SetsCanRetry_AndRetryRecovers()
    {
        _config.LyricsEnabled = true;
        _config.WaveformShowLyrics = true;
        _lyrics.Fail = true;
        using var vm = CreateVm();

        await vm.LoadTrackAsync("h-err", "Latch", "Disclosure");
        await vm.LyricsLoading;
        Assert.True(vm.CanRetryLyrics);
        Assert.Contains("can't be reached", vm.LyricsStatus);

        _lyrics.Fail = false;
        vm.RetryLyricsCommand.Execute().Subscribe();
        await vm.LyricsLoading;
        Assert.False(vm.CanRetryLyrics);
        Assert.Equal(2, vm.TimedLyricLines!.Count);
    }

    private sealed class StubLyrics : ILyricsService
    {
        public int Calls;
        public bool Fail;
        public TrackLyrics? Result = new(new[] { new LyricLine(10, "one"), new LyricLine(20, "two") }, IsTimed: true);

        public Task<TrackLyrics?> GetAsync(string trackHash, string artist, string title, string? filePath, CancellationToken ct = default)
        {
            Calls++;
            if (Fail) throw new HttpRequestException("offline");
            return Task.FromResult(Result);
        }
    }
}
