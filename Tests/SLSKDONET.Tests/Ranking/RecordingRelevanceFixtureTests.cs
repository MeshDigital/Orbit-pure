using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Ranking;
using Xunit;
using Xunit.Abstractions;

namespace SLSKDONET.Tests.Ranking;

/// <summary>
/// #868: real Soulseek result sets (saved by the UiSnapshot live harness with SNAP_RESULTS_DIR,
/// peers and share roots anonymised) replayed through the relevance pass. Each starts from the
/// score the app showed; the original recording must come out on top.
/// </summary>
public class RecordingRelevanceFixtureTests
{
    private readonly ITestOutputHelper _output;

    public RecordingRelevanceFixtureTests(ITestOutputHelper output) => _output = output;

    // Hand-labelled: the length of the original recording, checked against the release.
    [Theory]
    [InlineData("basstripper-in-the-city.json", 156)] // 2:36
    [InlineData("sub-focus-solar-system.json", 288)]  // 4:48
    [InlineData("wilkinson-afterglow.json", 225)]     // 3:45
    [InlineData("netsky-rio.json", 229)]              // 3:49
    [InlineData("camo-krooked-ember.json", 316)]      // 5:15-5:17
    public void TheOriginalRecording_RanksFirst(string fixture, int originalSeconds)
    {
        var (query, tracks) = Load(fixture);

        RecordingRelevance.Apply(query, tracks);
        var ranked = tracks.OrderByDescending(t => t.CurrentRank * t.RelevanceFactor).ToList();

        _output.WriteLine($"== {query}");
        foreach (var t in ranked.Take(8))
            _output.WriteLine($"{t.CurrentRank * t.RelevanceFactor,5:0.0} (was {t.CurrentRank,4:0.0}) {t.Length / 60}:{t.Length % 60:00} {Tail(t.Filename)} {t.RelevanceNote}");

        foreach (var top in ranked.Take(3))
        {
            Assert.InRange(top.Length ?? 0, originalSeconds - 3, originalSeconds + 3);
            Assert.DoesNotMatch(new Regex(@"\b(remix|vip|mixed|dub|flip|bootleg|edit)\b", RegexOptions.IgnoreCase), Tail(top.Filename));
        }
    }

    [Fact]
    public void WithoutTheRelevancePass_TheFixturesReproduceTheBug()
    {
        // Guards the fixtures themselves: as the app showed them, a wrong recording was on top.
        var wrongOnTop = new[] { "basstripper-in-the-city.json", "wilkinson-afterglow.json" }
            .Select(Load)
            .Count(f => f.Tracks.OrderByDescending(t => t.CurrentRank).First() is var top
                        && Regex.IsMatch(Tail(top.Filename), @"remix|^42 ", RegexOptions.IgnoreCase));

        Assert.Equal(2, wrongOnTop);
    }

    private static (string Query, Track[] Tracks) Load(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "SearchRanking", fixture);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var query = doc.RootElement.GetProperty("query").GetString()!;
        var tracks = doc.RootElement.GetProperty("results").EnumerateArray().Select(r =>
        {
            var file = r.GetProperty("path").GetString()!;
            var (artist, title, album) = SoulseekAdapter.ParsePathMetadata(file);
            return new Track
            {
                Filename = file,
                Artist = artist,
                Title = title,
                Album = album,
                Length = r.GetProperty("Length").ValueKind == JsonValueKind.Number ? r.GetProperty("Length").GetInt32() : null,
                Bitrate = r.GetProperty("Bitrate").GetInt32(),
                Format = r.GetProperty("Format").GetString(),
                CurrentRank = r.GetProperty("shownMatch").GetDouble(),
            };
        }).ToArray();
        return (query, tracks);
    }

    private static string Tail(string? path) => (path ?? "").Split('\\')[^1];
}
