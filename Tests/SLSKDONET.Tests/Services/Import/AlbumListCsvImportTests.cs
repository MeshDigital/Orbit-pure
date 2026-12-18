using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Enrichment;
using SLSKDONET.Services.Enrichment.Providers;
using SLSKDONET.Services.Import;
using SLSKDONET.Services.ImportProviders;
using SLSKDONET.Services.InputParsers;
using SLSKDONET.Tests.Services.Enrichment;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.Services.Import;

public sealed class AlbumListCsvImportTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ORBIT_ALBUM_CSV_{Guid.NewGuid():N}");

    public AlbumListCsvImportTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string WriteCsv(string content)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class FakeAlbumLookup : IAlbumTracklistLookup
    {
        private readonly Func<string?, string, AlbumTracklistResult> _resolve;
        public List<(string? Artist, string Album)> Calls { get; } = new();

        public FakeAlbumLookup(Func<string?, string, AlbumTracklistResult> resolve) => _resolve = resolve;

        public Task<AlbumTracklistResult> LookupAlbumTracksAsync(string? artist, string album, CancellationToken ct = default)
        {
            Calls.Add((artist, album));
            return Task.FromResult(_resolve(artist, album));
        }
    }

    private static CsvImportProvider CreateProvider(IAlbumTracklistLookup lookup) => new(
        NullLogger<CsvImportProvider>.Instance,
        new CsvInputSource(),
        Mock.Of<ISpotifyMetadataService>(),
        lookup);

    private static ImportPreviewViewModel CreatePreview()
    {
        var queue = new Mock<IImportQueueGateway>();
        var library = new Mock<ILibraryService>();
        library.Setup(l => l.LoadAllLibraryEntriesAsync()).ReturnsAsync(new List<LibraryEntry>());
        library.Setup(l => l.LoadAllPlaylistJobsAsync()).ReturnsAsync(new List<PlaylistJob>());
        var vm = new ImportPreviewViewModel(
            NullLogger<ImportPreviewViewModel>.Instance,
            queue.Object,
            Mock.Of<INavigationService>(),
            library.Object);
        vm.RunOnUiThread = a => { a(); return Task.CompletedTask; };
        vm.InitializeStreamingPreview("CSV", "CSV", Guid.NewGuid(), null);
        return vm;
    }

    private static MusicBrainzProvider CreateMusicBrainz(FakeHttpHandler handler) => new(
        new HttpClient(handler),
        new RateLimitAndBreakerTests.NoCache(),
        NullLogger<MusicBrainzProvider>.Instance,
        new ProviderRuntime(MusicBrainzProvider.ProviderName, RatePolicy.Unlimited));

    [Fact]
    public async Task TwoAlbumCsv_ExpandsTracksIntoPreview_SelectedAsNew()
    {
        var path = WriteCsv("""
            Artist,Album
            Daft Punk,Discovery
            Bicep,Isles
            """);
        var lookup = new FakeAlbumLookup((artist, album) => album switch
        {
            "Discovery" => new AlbumTracklistResult(AlbumLookupStatus.Found, "Discovery", "Daft Punk", new[]
            {
                new AlbumTrackEntry("One More Time", "Daft Punk", "Discovery", 320, "GBDUW0000059"),
                new AlbumTrackEntry("Aerodynamic", "Daft Punk", "Discovery", 207, "GBDUW0000060"),
            }),
            "Isles" => new AlbumTracklistResult(AlbumLookupStatus.Found, "Isles", "Bicep", new[]
            {
                new AlbumTrackEntry("Atlas", "Bicep", "Isles", 292, null),
            }),
            _ => new AlbumTracklistResult(AlbumLookupStatus.NotFound),
        });

        var provider = CreateProvider(lookup);
        var preview = CreatePreview();
        await foreach (var batch in provider.ImportStreamAsync(path))
        {
            await preview.AddTracksToPreviewAsync(batch.Tracks);
            if (!string.IsNullOrEmpty(batch.Notice)) preview.SourceNotice = batch.Notice;
        }
        preview.CompleteLoading();

        Assert.Equal(2, lookup.Calls.Count);
        Assert.Equal(3, preview.ImportedTracks.Count);
        Assert.Equal(new[] { "One More Time", "Aerodynamic", "Atlas" }, preview.ImportedTracks.Select(r => r.Title));
        Assert.All(preview.ImportedTracks, row =>
        {
            Assert.Equal(ImportRowStatus.New, row.Status);
            Assert.True(row.IsSelected);
            Assert.False(row.IsUnresolvedAlbum);
        });
        Assert.Contains("Expanded 2 of 2 albums (3 tracks).", preview.SourceNotice);
    }

    [Fact]
    public async Task UnknownAlbum_ShowsUnresolvedStatusAndOffersSearchThisAlbum()
    {
        var path = WriteCsv("""
            Artist,Album
            Unknown Producer,Rare White Label LP
            """);
        var provider = CreateProvider(new FakeAlbumLookup((_, _) => new AlbumTracklistResult(AlbumLookupStatus.NotFound)));
        var preview = CreatePreview();

        string? requestedSearch = null;
        preview.SearchAlbumRequested += (_, query) => requestedSearch = query;

        await foreach (var batch in provider.ImportStreamAsync(path))
        {
            await preview.AddTracksToPreviewAsync(batch.Tracks);
            if (!string.IsNullOrEmpty(batch.Notice)) preview.SourceNotice = batch.Notice;
        }
        preview.CompleteLoading();

        var row = Assert.Single(preview.ImportedTracks);
        Assert.Equal(ImportRowStatus.NoMatch, row.Status);
        Assert.False(row.IsSelected);
        Assert.True(row.IsUnresolvedAlbum);
        Assert.Contains("No track list found on MusicBrainz", row.StatusTooltip);
        Assert.True(row.SearchAlbumCommand.CanExecute(null));

        row.SearchAlbumCommand.Execute(null);
        Assert.Equal("Unknown Producer Rare White Label LP", requestedSearch);
        Assert.Contains("1 album had no MusicBrainz track list", preview.SourceNotice);
    }

    [Fact]
    public async Task SameAlbumTwice_LooksUpOnceAndReportsSkippedDuplicate()
    {
        var path = WriteCsv("""
            Artist,Album
            Bicep,Isles
            bicep,isles
            """);
        var lookup = new FakeAlbumLookup((_, _) => new AlbumTracklistResult(AlbumLookupStatus.Found, "Isles", "Bicep", new[]
        {
            new AlbumTrackEntry("Atlas", "Bicep", "Isles", 292, null),
            new AlbumTrackEntry("Apricots", "Bicep", "Isles", 246, null),
        }));

        var provider = CreateProvider(lookup);
        var batches = new List<ImportBatchResult>();
        await foreach (var batch in provider.ImportStreamAsync(path))
            batches.Add(batch);

        Assert.Single(lookup.Calls);
        Assert.Equal(2, batches.SelectMany(b => b.Tracks).Count());
        var notice = Assert.Single(batches).Notice;
        Assert.Contains("Skipped 1 row listed twice.", notice);
        Assert.Contains("Expanded 1 of 1 album (2 tracks).", notice);
    }

    [Fact]
    public async Task NoNetwork_MusicBrainzReturnsUnavailableAndPreviewAllowsAlbumSearchFallback()
    {
        var path = WriteCsv("""
            Artist,Album
            Moderat,II
            """);
        var handler = new FakeHttpHandler(_ => throw new HttpRequestException("offline"));
        var mb = CreateMusicBrainz(handler);

        var lookupResult = await mb.LookupAlbumTracksAsync("Moderat", "II");
        Assert.Equal(AlbumLookupStatus.Unavailable, lookupResult.Status);

        var provider = CreateProvider(mb);
        var preview = CreatePreview();
        string? requestedSearch = null;
        preview.SearchAlbumRequested += (_, query) => requestedSearch = query;

        await foreach (var batch in provider.ImportStreamAsync(path))
        {
            await preview.AddTracksToPreviewAsync(batch.Tracks);
            if (!string.IsNullOrEmpty(batch.Notice)) preview.SourceNotice = batch.Notice;
        }
        preview.CompleteLoading();

        var row = Assert.Single(preview.ImportedTracks);
        Assert.Equal(ImportRowStatus.NoMatch, row.Status);
        Assert.True(row.IsUnresolvedAlbum);
        Assert.Contains("Couldn't reach MusicBrainz", row.StatusTooltip);
        Assert.Contains("Couldn't reach MusicBrainz", preview.SourceNotice);

        row.SearchAlbumCommand.Execute(null);
        Assert.Equal("Moderat II", requestedSearch);
    }

    [Fact]
    public async Task MusicBrainzProvider_LookupAlbumTracksAsync_ParsesTracksRejectsMismatchAndHandles503()
    {
        const string searchJson = """
            {"releases":[
              {"id":"rel-1","title":"Discovery","status":"Official","date":"2001-03-12",
               "artist-credit":[{"name":"Daft Punk"}]}
            ]}
            """;
        const string releaseJson = """
            {"id":"rel-1","title":"Discovery","artist-credit":[{"name":"Daft Punk"}],
             "media":[
               {"tracks":[
                 {"title":"One More Time","length":320357,
                  "recording":{"title":"One More Time","length":320357,"isrcs":["GBDUW0000059"]}},
                 {"title":"Aerodynamic","length":207000,
                  "recording":{"title":"Aerodynamic","length":207000}}
               ]}
             ]}
            """;

        var okHandler = new FakeHttpHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/ws/2/release" => FakeHttpHandler.Json(searchJson),
            "/ws/2/release/rel-1" => FakeHttpHandler.Json(releaseJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var found = await CreateMusicBrainz(okHandler).LookupAlbumTracksAsync("Daft Punk", "Discovery");
        Assert.Equal(AlbumLookupStatus.Found, found.Status);
        Assert.NotNull(found.Tracks);
        Assert.Equal(2, found.Tracks!.Count);
        Assert.Equal(("One More Time", "Daft Punk", "Discovery", 320, "GBDUW0000059"),
            (found.Tracks[0].Title, found.Tracks[0].Artist, found.Tracks[0].Album, found.Tracks[0].LengthSeconds, found.Tracks[0].Isrc));

        // Mismatched artist returns NotFound rather than expanding the wrong album
        var mismatchHandler = new FakeHttpHandler(_ => FakeHttpHandler.Json("""
            {"releases":[{"id":"rel-x","title":"Something Completely Different","status":"Official","artist-credit":[{"name":"Other Artist"}]}]}
            """));
        var mismatch = await CreateMusicBrainz(mismatchHandler).LookupAlbumTracksAsync("Daft Punk", "Discovery");
        Assert.Equal(AlbumLookupStatus.NotFound, mismatch.Status);

        // HTTP 503 returns Unavailable
        var downHandler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var down = await CreateMusicBrainz(downHandler).LookupAlbumTracksAsync("Daft Punk", "Discovery");
        Assert.Equal(AlbumLookupStatus.Unavailable, down.Status);
    }
}
