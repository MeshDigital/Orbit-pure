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
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.Rekordbox;
using Xunit;

namespace SLSKDONET.Tests.Services.AudioAnalysis;

/// <summary>Accuracy plan AC3: a grid half a beat off is corrected when the drums clearly say so, and only then.</summary>
[Collection(NonParallelCollection.Name)]
public sealed class HalfBeatGridTests : IAsyncLifetime
{
    private const int Rate = 22050;
    private const double First = 0.1, Length = 90;
    private readonly string _hash = Guid.NewGuid().ToString("N");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "half-beat-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _regenerated = new();
    private int _decodes;

    [Theory]
    [InlineData(126, false)]
    [InlineData(174, true)]
    public void Score_TellsTheBeatFromTheOffBeat(double bpm, bool drumAndBass)
    {
        var music = Drums(bpm, drumAndBass);
        Assert.True(HalfBeatCheck.Score(HalfBeatCheck.Measure(music, Rate, Grid(bpm, 0))!) > HalfBeatCheck.SureAlone);
        Assert.True(HalfBeatCheck.Score(HalfBeatCheck.Measure(music, Rate, Grid(bpm, 0.5))!) < -HalfBeatCheck.SureAlone);
    }

    [Fact]
    public void Silence_SaysNothing() =>
        Assert.Equal(0, HalfBeatCheck.Score(HalfBeatCheck.Measure(new float[(int)(Rate * Length)], Rate, Grid(126, 0))!), 6);

    [Fact]
    public void RekordboxHalfABeatAway_TheDrumsDecide()
    {
        var music = Drums(126);
        var wrong = Features(126, 0.5);
        Assert.Equal(HalfBeatOutcome.TookRekordbox, HalfBeatGridCorrector.Correct(wrong, Rekordbox(126, 0), music, Rate));
        Assert.Equal(GridWriteRules.SourceRekordbox, wrong.GridSource);
        Assert.True(OnBeat(wrong, 126));

        // The other way round, as on most drum & bass: Rekordbox is the one that is off.
        var right = Features(174, 0);
        Assert.Equal(HalfBeatOutcome.Kept, HalfBeatGridCorrector.Correct(right, Rekordbox(174, 0.5), Drums(174, true), Rate));
        Assert.True(OnBeat(right, 174));
        Assert.Equal(GridWriteRules.SourceAnalysis, right.GridSource);
    }

    [Fact]
    public void WhenTheDrumsDontSay_TheGridStays_AndIsMarkedForReview()
    {
        var f = Features(126, 0.5);
        Assert.Equal(HalfBeatOutcome.Unsure, HalfBeatGridCorrector.Correct(f, Rekordbox(126, 0), new float[(int)(Rate * Length)], Rate));
        Assert.False(OnBeat(f, 126));
        Assert.True(GridReviewQuery.NeedsReview(f.GridVerified, f.GridConfidence));
    }

    [Fact]
    public void WithoutRekordbox_AClearlyWrongGridMoves_AndAGoodOneStays()
    {
        var music = Drums(126);
        var wrong = Features(126, 0.5);
        Assert.Equal(HalfBeatOutcome.Moved, HalfBeatGridCorrector.Correct(wrong, null, music, Rate));
        Assert.True(OnBeat(wrong, 126));
        Assert.Equal(126, wrong.Bpm, 2);
        Assert.Contains(BeatGridFitter.ParseTicks(wrong.BeatGridJson), b => Math.Abs(b - wrong.DownbeatOffsetSeconds) < 0.001);

        Assert.Equal(HalfBeatOutcome.Kept, HalfBeatGridCorrector.Correct(wrong, null, music, Rate)); // and not back again
    }

    [Fact]
    public void YourGrid_RekordboxsGrid_AndOtherTempos_AreLeftAlone()
    {
        var music = Drums(126);
        foreach (var change in new Action<AudioFeaturesEntity>[]
                 { f => f.GridSource = GridWriteRules.SourceUser, f => f.GridVerified = true, f => f.GridSource = GridWriteRules.SourceRekordbox, f => f.IsVariableTempo = true })
        {
            var f = Features(126, 0.5);
            change(f);
            var before = f.BeatGridJson;
            Assert.Equal(HalfBeatOutcome.NotChecked, HalfBeatGridCorrector.Correct(f, Rekordbox(126, 0), music, Rate));
            Assert.Equal(before, f.BeatGridJson);
        }
        Assert.False(HalfBeatGridCorrector.NeedsAudio(Features(174, 0.5), null));
        Assert.False(HalfBeatGridCorrector.NeedsAudio(Features(126, 0), Rekordbox(126, 0))); // they agree
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.5, 0.5)]
    [InlineData(0.2, 0.2)]
    [InlineData(-0.2, -0.2)]
    public void MedianOffset_IsInBeats(double shift, double expected)
    {
        double offset = BeatGridFitter.MedianOffsetBeats(Grid(126, 4 + shift), Grid(126, 0));
        Assert.Equal(expected, Math.Abs(expected) == 0.5 ? Math.Abs(offset) : offset, 3);
    }

    [Fact]
    public async Task Repair_CorrectsTheStoredGrid_RefreshesAutoCues_AndRunsOnce()
    {
        await SeedAsync(Features(126, 0.5));
        var result = await RunAsync();
        Assert.Equal(new HalfBeatRepairResult(1, 0, 1, 0, 1, 0, 0), result with { FilesMissing = 0 }); // other tests may have left rows without files
        await using (var db = new AppDbContext())
            Assert.True(OnBeat(await db.AudioFeatures.SingleAsync(f => f.TrackUniqueHash == _hash), 126));
        Assert.Equal(new[] { _hash }, _regenerated);
        Assert.Single(Directory.GetFiles(_dir, "library.db.bak-*"));

        Assert.Equal(0, (await RunAsync()).Checked);
        Assert.Equal(1, _decodes);
    }

    [Fact]
    public async Task Repair_LeavesAGoodGrid_WithoutABackup()
    {
        await SeedAsync(Features(126, 0));
        Assert.Equal(new HalfBeatRepairResult(1, 0, 0, 0, 0, 0, 0), (await RunAsync()) with { FilesMissing = 0 });
        Assert.Empty(_regenerated);
        Assert.Empty(Directory.GetFiles(_dir, "library.db.bak-*"));
    }

    [Fact]
    public async Task Repair_TriesAMissingFileAgainNextTime()
    {
        await SeedAsync(Features(126, 0.5));
        var file = Path.Combine(_dir, "track.flac");
        File.Delete(file);
        Assert.True((await RunAsync()).FilesMissing >= 1);
        await File.WriteAllTextAsync(file, "x");
        Assert.Equal(1, (await RunAsync()).Moved);
    }

    [Fact]
    public async Task Repair_KeepsAGridEditedWhileTheFileWasRead()
    {
        await SeedAsync(Features(126, 0.5));
        var result = await RunAsync(whileDecoding: async () =>
        {
            await using var db = new AppDbContext();
            var f = await db.AudioFeatures.SingleAsync(x => x.TrackUniqueHash == _hash);
            f.GridSource = GridWriteRules.SourceUser;
            f.GridVerified = true;
            await db.SaveChangesAsync();
        });
        Assert.Equal(0, result.Moved);
    }

    // ── Made-up music ────────────────────────────────────────────────────

    private static double[] Grid(double bpm, double shiftBeats)
    {
        double p = 60 / bpm;
        return Enumerable.Range(0, (int)((Length - First) / p) - 5).Select(k => Math.Round(First + (k + shiftBeats) * p, 4)).ToArray();
    }

    private static AudioFeaturesEntity Features(double bpm, double shiftBeats)
    {
        var grid = Grid(bpm, shiftBeats);
        return new AudioFeaturesEntity
        {
            Bpm = (float)bpm, BeatGridJson = JsonSerializer.Serialize(grid), DownbeatOffsetSeconds = grid[0], TrackDuration = Length,
            GridSource = GridWriteRules.SourceAnalysis, GridConfidence = 0.9f,
        };
    }

    private static RekordboxBeat[] Rekordbox(double bpm, double shiftBeats) =>
        Grid(bpm, shiftBeats).Select((t, i) => new RekordboxBeat(i % 4 + 1, bpm, t)).ToArray();

    private static bool OnBeat(AudioFeaturesEntity f, double bpm) =>
        Math.Abs(BeatGridFitter.MedianOffsetBeats(BeatGridFitter.ParseTicks(f.BeatGridJson), Grid(bpm, 0))) < 0.05;

    /// <summary>House: kick on every beat, clap on 2 and 4, hi-hat between. Drum &amp; bass: kick on 1 and 3½, snare on 2 and 4, hats on every half.</summary>
    private static float[] Drums(double bpm, bool drumAndBass = false)
    {
        var x = new float[(int)(Rate * Length)];
        var noise = new Random(1);
        void Hit(double beat, double hz, double level, double decay, double noisy)
        {
            int at = (int)((First + beat * 60 / bpm) * Rate);
            for (int i = 0; i < Rate / 6 && at + i < x.Length; i++)
                x[at + i] += (float)(level * Math.Exp(-i / (Rate * decay)) * ((1 - noisy) * Math.Sin(2 * Math.PI * hz * i / Rate) + noisy * (noise.NextDouble() * 2 - 1)));
        }
        for (int bar = 0; bar * 240 / bpm < Length - 2; bar++)
        {
            double b = bar * 4;
            foreach (var k in drumAndBass ? new[] { 0, 2.5 } : new[] { 0, 1.0, 2, 3 }) Hit(b + k, 55, 0.7, 0.05, 0.05);
            foreach (var s in new[] { 1.0, 3 }) Hit(b + s, 220, 0.5, 0.04, 0.5);
            for (int h = 0; h < 4; h++) { Hit(b + h + 0.5, 5000, 0.05, 0.01, 1); if (drumAndBass) Hit(b + h, 5000, 0.05, 0.01, 1); }
        }
        return x;
    }

    // ── The repair ───────────────────────────────────────────────────────

    private async Task SeedAsync(AudioFeaturesEntity features)
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "track.flac");
        await File.WriteAllTextAsync(file, "x");
        features.TrackUniqueHash = _hash;
        await using var db = new AppDbContext();
        db.AudioFeatures.Add(features);
        db.LibraryEntries.Add(new LibraryEntryEntity { UniqueHash = _hash, FilePath = file, Artist = "x", Title = "y" });
        db.CuePoints.Add(new CuePointEntity { TrackUniqueHash = _hash, TimestampInSeconds = 10, Label = "Auto", IsAutoGenerated = true });
        await db.SaveChangesAsync();
    }

    private Task<HalfBeatRepairResult> RunAsync(Func<Task>? whileDecoding = null) => new HalfBeatGridRepairService(
        NullLogger<HalfBeatGridRepairService>.Instance, new DatabaseService(NullLogger<DatabaseService>.Instance, null!, null!, null!), new Mock<IRekordboxPssiService>().Object, new EventBusService(),
        async (path, ct) => { _decodes++; if (whileDecoding != null) await whileDecoding(); return (Drums(126), Rate); },
        (hash, ct) => { _regenerated.Add(hash); return Task.FromResult(CueRegenerationOutcome.Regenerated); },
        () => false) { DataDirectory = _dir }.RunAsync();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await using var db = new AppDbContext();
        db.AudioFeatures.RemoveRange(db.AudioFeatures.Where(f => f.TrackUniqueHash == _hash));
        db.LibraryEntries.RemoveRange(db.LibraryEntries.Where(e => e.UniqueHash == _hash));
        db.CuePoints.RemoveRange(db.CuePoints.Where(c => c.TrackUniqueHash == _hash));
        await db.SaveChangesAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
