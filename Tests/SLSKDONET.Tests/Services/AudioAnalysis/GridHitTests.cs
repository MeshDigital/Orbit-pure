using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Transitions;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using Xunit;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>A grid with the right beats that sits beside the hits is moved onto them, so double drops hit together.</summary>
[Collection(NonParallelCollection.Name)]
public sealed class GridHitTests : IAsyncLifetime
{
    private const int Rate = 44100;
    private const double First = 0.5, Bpm = 174, Period = 60 / Bpm, Length = 90;
    private readonly string _hash = Guid.NewGuid().ToString("N");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "grid-hits-" + Guid.NewGuid().ToString("N"));
    private static readonly float[] Music = Drums();

    [Theory]
    [InlineData(0)]
    [InlineData(0.012)]
    [InlineData(-0.025)]
    [InlineData(0.04)]
    public void TheDistanceToTheHits_IsMeasured(double hitsAfterGrid)
    {
        var hits = GridHitCheck.Measure(Music, Rate, Grid(-hitsAfterGrid))!;
        Assert.InRange(hits.Offset - hitsAfterGrid, -0.002, 0.002);
        Assert.Equal(0, hits.PerBeat);
    }

    [Fact]
    public void DrumsLateInALongTrack_AreHeardToo()
    {
        const int start = 60; // seconds of silence; whole numbers of samples ran over at 48 s
        var music = new float[start * Rate + Music.Length];
        Music.CopyTo(music, start * Rate);
        var grid = Enumerable.Range(0, (int)((start + Length - 3) / Period)).Select(k => (start + First) % Period + k * Period - 0.02).Where(t => t > 0).ToArray();
        Assert.InRange(GridHitCheck.Measure(music, Rate, grid)!.Offset, 0.018, 0.022);
    }

    [Fact]
    public void AGridThatSlidesAlongTheHits_GetsTheirTempo()
    {
        var f = Features(Enumerable.Range(0, 250).Select(k => Math.Round(First + k * 60 / 173.97, 4)).ToArray(), 173.97);
        Assert.Equal(GridHitOutcome.Moved, GridHitAligner.Correct(f, Music, Rate));
        Assert.Equal(174, f.Bpm, 2);
        AssertOnHits(f);
    }

    [Fact]
    public void OwnGridMoves_BarAndConfidenceStay()
    {
        var f = Features(Grid(-0.03));
        f.DownbeatOffsetSeconds = BeatGridFitter.ParseTicks(f.BeatGridJson)[2];
        Assert.Equal(GridHitOutcome.Moved, GridHitAligner.Correct(f, Music, Rate));
        AssertOnHits(f);
        Assert.InRange(f.DownbeatOffsetSeconds - (First + 2 * Period), -0.002, 0.002);
        Assert.Equal((0.9f, 0d, GridWriteRules.SourceAnalysis), (f.GridConfidence, f.GridHitMs, f.GridSource));
        Assert.Equal(GridHitOutcome.Kept, GridHitAligner.Correct(f, Music, Rate)); // and stays there
    }

    [Fact]
    public void ABeatThatFallsOffTheStart_LeavesTheBarOnItsBeat()
    {
        var f = Features(Enumerable.Range(0, 240).Select(k => 0.01 + k * Period).ToArray());
        Assert.True(BeatGridFitter.MoveOntoHits(f, -0.03, 0));
        Assert.InRange(f.DownbeatOffsetSeconds, 0.01 + 4 * Period - 0.0301, 0.01 + 4 * Period - 0.0299);
    }

    [Theory]
    [InlineData(GridWriteRules.SourceRekordbox, false)]
    [InlineData(GridWriteRules.SourceUser, false)]
    [InlineData(GridWriteRules.SourceAnalysis, true)]
    public void YourGrid_AndRekordboxs_AreOnlyMeasured(string source, bool verified)
    {
        var f = Features(Grid(-0.03));
        (f.GridSource, f.GridVerified) = (source, verified);
        string before = f.BeatGridJson;
        Assert.Equal(GridHitOutcome.Kept, GridHitAligner.Correct(f, Music, Rate));
        Assert.Equal(before, f.BeatGridJson);
        Assert.InRange(f.GridHitMs!.Value, 28, 32);
    }

    [Fact]
    public void SilenceAndNoise_MoveNothing()
    {
        var random = new Random(3);
        foreach (var music in new[] { new float[Music.Length], Enumerable.Range(0, Music.Length).Select(_ => (float)random.NextDouble() - 0.5f).ToArray() })
        {
            var f = Features(Grid(-0.03));
            string before = f.BeatGridJson;
            Assert.Equal(GridHitOutcome.Unclear, GridHitAligner.Correct(f, music, Rate));
            Assert.Equal((before, null), (f.BeatGridJson, f.GridHitMs));
        }
    }

    [Theory]
    [InlineData(GridWriteRules.SourceRekordbox, 30d, 0.03, true)] // counted in, while the stored grid stays
    [InlineData(GridWriteRules.SourceUser, 30d, 0, true)]
    [InlineData(GridWriteRules.SourceAnalysis, null, 0, false)]
    public void AMix_UsesTheHits_AndKnowsWhenNobodyHeardThem(string source, double? hitMs, double shift, bool heard)
    {
        var f = Features(Grid(0));
        (f.GridSource, f.GridHitMs) = (source, hitMs);
        string before = f.BeatGridJson;
        var track = SLSKDONET.Services.Transitions.TransitionPlanService.BuildStructure(f, Array.Empty<CuePointEntity>());
        Assert.Equal(First + shift, track.FirstDownbeat, 3);
        Assert.Equal(First + shift + 100 * Period, track.BeatGrid![100], 3);
        Assert.Equal(heard, SyncGrid.From(track).Heard);
        Assert.Equal(before, f.BeatGridJson);
    }

    [Fact]
    public async Task AnMp3_IsAnalysedInThePlayersTime()
    {
        if (!OperatingSystem.IsWindows()) return; // the player uses FFmpeg there as well
        Directory.CreateDirectory(_dir);
        var mp3 = Path.Combine(_dir, "clicks.mp3");
        var clicks = new float[Rate * 5];
        for (int i = 0; i < 200; i++) clicks[Rate * 2 + i] = i % 2 == 0 ? 0.9f : -0.9f;
        var wave = new WaveFormat(Rate, 16, 2);
        var bytes = clicks.SelectMany(s => BitConverter.GetBytes((short)(s * 32000)).Concat(BitConverter.GetBytes((short)(s * 32000)))).ToArray();
        try { MediaFoundationEncoder.EncodeToMp3(new RawSourceWaveStream(new MemoryStream(bytes), wave), mp3); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return; } // Windows without the media features

        var wav = await new AudioIngestionPipeline(NullLogger<AudioIngestionPipeline>.Instance).DecodeToTempWavAsync(new TrackAudioSource(mp3));
        try { Assert.InRange(FirstSound(wav) - FirstSound(mp3), -0.001, 0.001); }
        finally { File.Delete(wav); }

        static double FirstSound(string path)
        {
            using var reader = new AudioFileReader(path);
            var buffer = new float[2];
            for (int i = 0; reader.Read(buffer, 0, 2) == 2; i++) if (Math.Abs(buffer[0]) > 0.2) return i / (double)reader.WaveFormat.SampleRate;
            return double.NaN;
        }
    }

    [Fact]
    public async Task Repair_MovesTheGridAndAutomaticCues_NotYours_AndRunsOnce()
    {
        var grid = Grid(-0.03);
        await SeedAsync(Features(grid), new CuePointEntity { TimestampInSeconds = grid[64], Label = "Auto" },
            new CuePointEntity { TimestampInSeconds = grid[32], Label = "Mine", IsAutoGenerated = false },
            new CuePointEntity { TimestampInSeconds = grid[16] + 0.1, Label = "Between beats" });
        var result = await RunAsync();
        Assert.Equal((1, 1, 1), (result.Checked, result.Moved, result.CuesMoved));
        await using (var db = new AppDbContext())
        {
            AssertOnHits(await db.AudioFeatures.SingleAsync(f => f.TrackUniqueHash == _hash));
            var cues = await db.CuePoints.Where(c => c.TrackUniqueHash == _hash).ToDictionaryAsync(c => c.Label, c => c.TimestampInSeconds);
            Assert.InRange(cues["Auto"] - (First + 64 * Period), -0.002, 0.002);
            Assert.Equal(grid[32], cues["Mine"]);
            Assert.Equal(grid[16] + 0.1, cues["Between beats"]);
        }
        Assert.Single(Directory.GetFiles(_dir, "library.db.bak-*"));
        Assert.Equal(0, (await RunAsync()).Checked);
    }

    [Fact]
    public async Task Repair_LeavesALockedCueSet_AndAGridEditedMeanwhile()
    {
        var grid = Grid(-0.03);
        await SeedAsync(Features(grid), new CuePointEntity { TimestampInSeconds = grid[64], Label = "Auto" });
        await using (var db = new AppDbContext())
        {
            db.CueSetProtections.Add(new CueSetProtectionEntity { TrackUniqueHash = _hash, IsLocked = true });
            await db.SaveChangesAsync();
        }
        Assert.Equal((1, 0), (await RunAsync()) is var r ? (r.Moved, r.CuesMoved) : default);

        Directory.Delete(_dir, true);
        await CleanAsync();
        await SeedAsync(Features(grid));
        Assert.Equal(0, (await RunAsync(async () =>
        {
            await using var db = new AppDbContext();
            (await db.AudioFeatures.SingleAsync(f => f.TrackUniqueHash == _hash)).GridSource = GridWriteRules.SourceUser;
            await db.SaveChangesAsync();
        })).Moved);
    }

    // ── Made-up music and rows ───────────────────────────────────────────

    private static double[] Grid(double shift) =>
        Enumerable.Range(0, (int)((Length - First) / Period) - 5).Select(k => Math.Round(First + shift + k * Period, 4)).ToArray();

    private static void AssertOnHits(AudioFeaturesEntity f) =>
        Assert.All(BeatGridFitter.ParseTicks(f.BeatGridJson).Select((t, k) => t - (First + k * Period)), d => Assert.InRange(d, -0.004, 0.004));

    private static AudioFeaturesEntity Features(double[] grid, double bpm = Bpm) => new()
    {
        Bpm = (float)bpm, BeatGridJson = JsonSerializer.Serialize(grid), DownbeatOffsetSeconds = grid[0], TrackDuration = Length,
        GridSource = GridWriteRules.SourceAnalysis, GridConfidence = 0.9f,
    };

    /// <summary>Drum &amp; bass with hats on the off-beats and a bass line that ignores the beat.</summary>
    private static float[] Drums()
    {
        var x = new float[(int)(Rate * Length)];
        var noise = new Random(1);
        void Hit(double beat, double hz, double level, double decay, double noisy)
        {
            int at = (int)((First + beat * Period) * Rate);
            for (int i = 0; i < Rate / 6 && at + i < x.Length; i++)
                x[at + i] += (float)(level * Math.Exp(-i / (Rate * decay)) * ((1 - noisy) * Math.Sin(2 * Math.PI * hz * i / Rate) + noisy * (noise.NextDouble() * 2 - 1)));
        }
        for (int bar = 0; bar * 4 * Period < Length - 2; bar++)
        {
            foreach (var k in new[] { 0, 2.5 }) Hit(bar * 4 + k, 90, 0.6, 0.05, 0.2);
            foreach (var s in new[] { 1.0, 3 }) Hit(bar * 4 + s, 220, 0.5, 0.04, 0.5);
            for (int h = 0; h < 4; h++) Hit(bar * 4 + h + 0.5, 6000, 0.05, 0.01, 1);
        }
        for (int i = 0; i < x.Length; i++) x[i] += (float)(0.15 * Math.Sin(2 * Math.PI * 50 * i / Rate) * Math.Sin(2 * Math.PI * 0.7 * i / Rate));
        return x;
    }

    private async Task SeedAsync(AudioFeaturesEntity features, params CuePointEntity[] cues)
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "track.flac");
        await File.WriteAllTextAsync(file, "x");
        features.TrackUniqueHash = _hash;
        await using var db = new AppDbContext();
        db.AudioFeatures.Add(features);
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = _hash, FilePath = file, Artist = "x", Title = "y" });
        foreach (var cue in cues) cue.TrackUniqueHash = _hash;
        db.CuePoints.AddRange(cues);
        await db.SaveChangesAsync();
    }

    private Task<GridHitRepairResult> RunAsync(Func<Task>? whileDecoding = null) => new GridHitRepairService(
        NullLogger<GridHitRepairService>.Instance, new DatabaseService(NullLogger<DatabaseService>.Instance, null!, null!, null!), new EventBusService(),
        async (path, features, ct) => { if (whileDecoding != null) await whileDecoding(); return (Music, Rate); }, () => false) { DataDirectory = _dir }.RunAsync();

    public Task InitializeAsync() => Task.CompletedTask;

    private async Task CleanAsync()
    {
        await using var db = new AppDbContext();
        db.AudioFeatures.RemoveRange(db.AudioFeatures.Where(f => f.TrackUniqueHash == _hash));
        db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.UniqueHash == _hash));
        db.CuePoints.RemoveRange(db.CuePoints.Where(c => c.TrackUniqueHash == _hash));
        db.CueSetProtections.RemoveRange(db.CueSetProtections.Where(p => p.TrackUniqueHash == _hash));
        await db.SaveChangesAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    public async Task DisposeAsync()
    {
        await CleanAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
