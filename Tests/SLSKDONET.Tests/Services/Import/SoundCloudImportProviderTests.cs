using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services.ImportProviders;
using Xunit;
using Xunit.Abstractions;

namespace SLSKDONET.Tests.Services.Import;

public sealed class SoundCloudImportProviderTests
{
    private readonly ITestOutputHelper _out;

    public SoundCloudImportProviderTests(ITestOutputHelper output) => _out = output;

    private sealed class StubHttpFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class MockHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> RequestedUrls { get; } = new();

        public MockHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(_respond(request));
        }
    }

    [Theory]
    [InlineData("https://soundcloud.com/tap22/sets/group-b-vibes", true)]
    [InlineData("https://www.soundcloud.com/tap22/sets/group-b-vibes", true)]
    [InlineData("https://m.soundcloud.com/tap22/sets/group-b-vibes", true)]
    [InlineData("https://on.soundcloud.com/abc123XYZ", true)]
    [InlineData("https://soundcloud.com/klausveen/unleashed", true)]
    [InlineData("https://soundcloud.com/discover", false)]
    [InlineData("https://soundcloud.com/tap22/likes", false)]
    [InlineData("https://soundcloud.com/search?q=house", false)]
    [InlineData("https://open.spotify.com/playlist/123", false)]
    public void CanHandle_RoutesPlaylistsSingleTracksAndShortLinks(string url, bool expected)
    {
        var provider = new SoundCloudImportProvider(
            new StubHttpFactory(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            NullLogger<SoundCloudImportProvider>.Instance);

        Assert.Equal(expected, provider.CanHandle(url));
    }

    [Theory]
    [InlineData("1. Old On", "JACK MARLOW", null, "JACK MARLOW", "Old On")]
    [InlineData("DR. GABBA - Plasma [FREE DL]", "aj~reilly", null, "DR. GABBA", "Plasma")]
    [InlineData("Rally Ferrari (Free Download)", "Vault 99", "vano1337", "vano1337", "Rally Ferrari")]
    [InlineData("Klaus Veen - Unleashed", "Klaus Veen", null, "Klaus Veen", "Unleashed")]
    public void NormalizeSoundCloudTrack_CleansNumbersPromoTagsAndUsesPublisherArtist(
        string rawTitle, string uploader, string? pubArtist, string expectedArtist, string expectedTitle)
    {
        var (artist, title) = SoundCloudImportProvider.NormalizeSoundCloudTrack(rawTitle, uploader, pubArtist);
        Assert.Equal(expectedArtist, artist);
        Assert.Equal(expectedTitle, title);
    }

    [Fact]
    public async Task ImportAsync_ResolvesHydratedTracksAndBatchedStubIdsInOrder()
    {
        // Build a 60-track playlist: 5 hydrated + 55 stub IDs (forces 2 api-v2 batches: 50 + 5).
        var hydratedTracks = Enumerable.Range(1, 5).Select(i => (object)new
        {
            id = 1000 + i,
            title = $"Artist {i} - Track {i} [FREE DL]",
            duration = 180_000,
            genre = "House",
            artwork_url = "https://i1.sndcdn.com/artworks-abc-large.jpg",
            user = new { username = $"Uploader {i}" },
            publisher_metadata = new { artist = $"Artist {i}", isrc = $"USXX0000000{i}" },
        });
        var stubTracks = Enumerable.Range(6, 55).Select(i => (object)new { id = 1000 + i, kind = "track" });

        var hydration = JsonSerializer.Serialize(new object[]
        {
            new
            {
                hydratable = "playlist",
                data = new
                {
                    title = "Group B Vibes",
                    track_count = 60,
                    user = new { username = "tap22" },
                    tracks = hydratedTracks.Concat(stubTracks).ToArray(),
                }
            }
        });

        var html = $"""
            <html><head>
            <script crossorigin src="https://a-v2.sndcdn.com/assets/55-deadbeef.js"></script>
            </head><body>
            <script>window.__sc_hydration = {hydration};</script>
            </body></html>
            """;

        var handler = new MockHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/sets/group-b-vibes"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

            if (url.Contains("a-v2.sndcdn.com/assets/55-deadbeef.js"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("var cfg={client_id:\"AbCdEfGhIjKlMnOpQrStUvWxYz012345\"};") };

            if (url.StartsWith("https://api-v2.soundcloud.com/tracks?ids="))
            {
                var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
                Assert.Equal("AbCdEfGhIjKlMnOpQrStUvWxYz012345", query["client_id"]);
                var ids = query["ids"]!.Split(',').Select(long.Parse).Reverse().ToList(); // reverse intentionally to verify order preservation!
                var payload = JsonSerializer.Serialize(ids.Select(id => new
                {
                    id,
                    title = $"{id - 1000}. Stub Track {id - 1000}",
                    duration = 200_000,
                    genre = "Deep House",
                    artwork_url = "https://i1.sndcdn.com/artworks-xyz-large.jpg",
                    user = new { username = $"DJ {id - 1000}" },
                }));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = new SoundCloudImportProvider(new StubHttpFactory(handler), NullLogger<SoundCloudImportProvider>.Instance);
        var result = await provider.ImportAsync("https://soundcloud.com/tap22/sets/group-b-vibes");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Group B Vibes", result.SourceTitle);
        Assert.Equal(60, result.Tracks.Count);

        // Verify order preserved despite reversed API response
        Assert.Equal("Track 1", result.Tracks[0].Title);
        Assert.Equal("USXX00000001", result.Tracks[0].ISRC);
        Assert.Equal("https://i1.sndcdn.com/artworks-abc-t500x500.jpg", result.Tracks[0].AlbumArtUrl);
        Assert.Equal("Stub Track 6", result.Tracks[5].Title);
        Assert.Equal("DJ 6", result.Tracks[5].Artist);
        Assert.Equal("Stub Track 60", result.Tracks[59].Title);
        Assert.Equal("Deep House", result.Tracks[59].Genres);
        Assert.Equal("tap22", result.Tracks[59].SourceOwner);

        // Verify exactly 2 api-v2 batch calls (50 + 5)
        Assert.Equal(2, handler.RequestedUrls.Count(u => u.StartsWith("https://api-v2.soundcloud.com/tracks")));
    }

    [Fact]
    public async Task ImportAsync_SingleTrackUrl_ParsesSoundHydratable()
    {
        var hydration = JsonSerializer.Serialize(new object[]
        {
            new
            {
                hydratable = "sound",
                data = new
                {
                    id = 999,
                    title = "Klaus Veen - Unleashed",
                    duration = 377_000,
                    genre = "House",
                    user = new { username = "Klaus Veen" },
                }
            }
        });
        var html = $"<html><body><script>window.__sc_hydration = {hydration};</script></body></html>";
        var handler = new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) });
        var provider = new SoundCloudImportProvider(new StubHttpFactory(handler), NullLogger<SoundCloudImportProvider>.Instance);

        var result = await provider.ImportAsync("https://soundcloud.com/klausveen/unleashed");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(result.Tracks);
        Assert.Equal("Klaus Veen", result.Tracks[0].Artist);
        Assert.Equal("Unleashed", result.Tracks[0].Title);
        Assert.Equal(377, result.Tracks[0].Length);
    }

    /// <summary>
    /// Opt-in live test against https://soundcloud.com/tap22/sets/group-b-vibes (351 tracks).
    /// Set ORBIT_LIVE_SOUNDCLOUD_TEST=1 to run against live SoundCloud; skipped by default in CI.
    /// </summary>
    [Fact]
    public async Task Live_GroupBVibesPlaylist_ImportsFullTracklist()
    {
        if (Environment.GetEnvironmentVariable("ORBIT_LIVE_SOUNDCLOUD_TEST") != "1")
            return;

        using var httpHandler = new HttpClientHandler { AllowAutoRedirect = true };
        var provider = new SoundCloudImportProvider(new StubHttpFactory(httpHandler), NullLogger<SoundCloudImportProvider>.Instance);

        var result = await provider.ImportAsync("https://soundcloud.com/tap22/sets/group-b-vibes");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Group B Vibes", result.SourceTitle);
        _out.WriteLine($"Live Group B Vibes import: {result.Tracks.Count} tracks");
        foreach (var t in result.Tracks.Take(10))
            _out.WriteLine($"  - {t.Artist} — {t.Title} ({t.Length}s, {t.Genres ?? "no genre"})");

        Assert.True(result.Tracks.Count >= 300, $"Expected full playlist (~351 tracks), got {result.Tracks.Count}");
    }
}
