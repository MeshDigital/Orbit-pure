using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Rekordbox;
using Xunit;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>Accuracy plan AC1: rule-based phrases stored as Rekordbox's get their own name back, and the
/// real import returns. Uses the isolated DB and a throwaway data dir.</summary>
[Collection(NonParallelCollection.Name)]
public sealed class PhraseSourceRepairTests : IAsyncLifetime
{
    private readonly string _hash = Guid.NewGuid().ToString("N");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phrase-repair-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IRekordboxPssiService> _rekordbox = new();

    public Task InitializeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RuleBasedRowsAreRelabelled_AndRekordboxIsReadAgain()
    {
        await SeedAsync(stored: Segments(60, 120), rows: new[] { Row(44, ruleBased: true), Row(88, ruleBased: true) });
        Rekordbox(Segments(64, 128));

        var result = await RunAsync();

        Assert.Equal(new PhraseSourceRepairResult(1, 1, 0, 0), result);
        Assert.Equal(new[] { 44f, 88f }, await StartsAsync("Heuristic"));
        Assert.Equal(new[] { 64f, 128f }, await StartsAsync("RekordboxPSSI"));
        Assert.Equal(new[] { 64f, 128f }, (await ResolveAsync()).Select(s => s.Start)); // what cue placement now uses
        Assert.NotEmpty(Directory.GetFiles(_dir, "library.db.bak-*"));

        Assert.Equal(0, (await RunAsync()).Relabelled); // once only
    }

    [Fact]
    public async Task WithoutRekordboxsFiles_TheStoredImportIsUsed()
    {
        await SeedAsync(stored: Segments(60, 120), rows: new[] { Row(44, ruleBased: true) });
        Assert.Equal(new PhraseSourceRepairResult(1, 0, 1, 0), await RunAsync());
        Assert.Equal(new[] { 60f, 120f }, await StartsAsync("RekordboxPSSI"));
    }

    [Fact]
    public async Task AnImportPastTheEndOfTheSong_IsNotUsed()
    {
        await SeedAsync(stored: Segments(60, 400), rows: new[] { Row(44, ruleBased: true), Row(88, ruleBased: true) });
        Rekordbox(Segments(64, 500));
        Assert.Equal(new PhraseSourceRepairResult(1, 0, 0, 1), await RunAsync());
        Assert.Empty(await StartsAsync("RekordboxPSSI"));
        Assert.All(await ResolveAsync(), s => Assert.Equal("Heuristic", s.Source));
    }

    [Fact]
    public async Task ARealImport_IsRefreshed_ButKeptWhenNothingBetterIsFound()
    {
        await SeedAsync(stored: Segments(60, 400), rows: new[] { Row(60), Row(120) });
        Assert.Equal(new PhraseSourceRepairResult(0, 0, 0, 1), await RunAsync());
        Assert.Equal(new[] { 60f, 120f }, await StartsAsync("RekordboxPSSI"));
    }

    [Fact]
    public async Task ATrackWithoutAnalysisData_IsStillRelabelled()
    {
        await SeedAsync(stored: Segments(60, 120), rows: new[] { Row(44, ruleBased: true) }, analysed: false);
        Assert.Equal(new PhraseSourceRepairResult(1, 0, 0, 1), await RunAsync());
        Assert.Equal(new[] { 44f }, await StartsAsync("Heuristic"));
    }

    [Fact]
    public async Task YourOwnPhrasesStayInCharge()
    {
        var mine = new[] { Row(50), Row(100) };
        foreach (var row in mine) row.Source = "User";
        await SeedAsync(stored: Segments(60, 120), rows: mine.Append(Row(44, ruleBased: true)).ToArray());
        Rekordbox(Segments(64, 128));
        await RunAsync();
        Assert.Equal(new[] { 50f, 100f }, await StartsAsync("User"));
        Assert.All(await ResolveAsync(), s => Assert.Equal("User", s.Source));
    }

    private static PhraseSegment[] Segments(params float[] starts) =>
        starts.Select(s => new PhraseSegment { Label = "Drop", Start = s, Duration = 16, Confidence = 0.9f }).ToArray();

    private TrackPhraseEntity Row(float start, bool ruleBased = false) => new()
    {
        TrackUniqueHash = _hash, Type = PhraseType.Drop, Label = "Drop", StartTimeSeconds = start, EndTimeSeconds = start + 16,
        StartBar = 1, BarCount = 8, Source = "RekordboxPSSI", SectionEmbeddingJson = ruleBased ? "[0.1,0.2]" : null,
    };

    private void Rekordbox(PhraseSegment[] segments) => _rekordbox
        .Setup(r => r.AnalyzeAsync("/none/a.flac", It.IsAny<double>(), It.IsAny<double>(), It.IsAny<IReadOnlyList<double>?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(segments);

    private async Task SeedAsync(PhraseSegment[] stored, TrackPhraseEntity[] rows, bool analysed = true)
    {
        await using var db = new AppDbContext();
        if (analysed) db.AudioFeatures.Add(new AudioFeaturesEntity
        {
            TrackUniqueHash = _hash, Bpm = 120, TrackDuration = 200, BeatGridJson = "[0.0,0.5,1.0]",
            PhraseSegmentsSource = "RekordboxPSSI", PhraseSegmentsJson = JsonSerializer.Serialize(stored),
        });
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = _hash, FilePath = "/none/a.flac", Artist = "x", Title = "y" });
        db.TrackPhrases.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private Task<PhraseSourceRepairResult> RunAsync() =>
        new PhraseSourceRepairService(NullLogger<PhraseSourceRepairService>.Instance, _rekordbox.Object, new EventBusService()) { DataDirectory = _dir }.RunAsync();

    private async Task<float[]> StartsAsync(string source)
    {
        await using var db = new AppDbContext();
        return await db.TrackPhrases.Where(p => p.TrackUniqueHash == _hash && p.Source == source)
            .OrderBy(p => p.StartTimeSeconds).Select(p => (float)p.StartTimeSeconds).ToArrayAsync();
    }

    private async Task<List<PhraseSegment>> ResolveAsync()
    {
        await using var db = new AppDbContext();
        return PhraseSourceResolver.Resolve(await db.TrackPhrases.Where(p => p.TrackUniqueHash == _hash).ToListAsync(), 200);
    }

    public async Task DisposeAsync()
    {
        await using var db = new AppDbContext();
        db.AudioFeatures.RemoveRange(db.AudioFeatures.Where(f => f.TrackUniqueHash == _hash));
        db.TrackPhrases.RemoveRange(db.TrackPhrases.Where(p => p.TrackUniqueHash == _hash));
        db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.UniqueHash == _hash));
        await db.SaveChangesAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
