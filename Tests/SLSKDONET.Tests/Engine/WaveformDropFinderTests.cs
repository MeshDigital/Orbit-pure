using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Engine.Analysis.CueDetr;
using SLSKDONET.Engine.Cueing;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.IO;
using SLSKDONET.Services.Repositories;
using Xunit;

namespace SLSKDONET.Tests.Engine;

/// <summary>Drops found where the bass returns in the stored waveform, and how cue generation uses them.</summary>
[Collection(NonParallelCollection.Name)] // the CUE-DETR test writes to the shared test DB
public sealed class WaveformDropFinderTests
{
    private const double Bpm = 120, Bar = 2.0, Downbeat = 0.5;
    private const int Bars = 128;
    private const double Duration = Downbeat + Bars * Bar;
    private const int Samples = (int)(Duration * 8);

    private static double At(double bar) => Downbeat + bar * Bar;

    /// <summary>A waveform whose bass is loud from each (start, end) bar pair and quiet elsewhere.</summary>
    private static byte[] Waveform(params (double Start, double End)[] bass)
    {
        var blob = new byte[Samples * 3];
        for (int i = 0; i < Samples; i++)
        {
            double bar = (i / 8.0 - Downbeat) / Bar;
            blob[i] = (byte)(bass.Any(b => bar >= b.Start && bar < b.End) ? 200 : 40);
            blob[Samples + i] = blob[2 * Samples + i] = 90;
        }
        return blob;
    }

    private static byte[] TwoDrops() => Waveform((32, 64), (80, 112));

    private static CueGenerationService Generator() => new(new Factory());

    private static double Drop(System.Collections.Generic.IEnumerable<CuePointEntity> cues, int number) =>
        cues.Single(c => c.Label == $"[DROP {number}]").TimestampInSeconds;

    [Fact]
    public void Find_ReturnsTheBarsWhereTheBassComesBack()
    {
        var drops = WaveformDropFinder.Find(TwoDrops(), Samples, Duration, Bpm, Downbeat);

        Assert.Equal(new[] { At(32), At(80) }, drops.Select(d => d.Time));
        Assert.All(drops, d => Assert.InRange(d.Strength, 0.7f, 1f));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Find_StillHitsTheDrop_WhenTheBarLineIsBeatsOff(int beats)
    {
        var drops = WaveformDropFinder.Find(TwoDrops(), Samples, Duration, Bpm, Downbeat + beats * Bar / 4);

        Assert.Equal(2, drops.Count);
        Assert.Equal(At(32), drops[0].Time, 3);
        Assert.Equal(At(80), drops[1].Time, 3);
    }

    [Fact]
    public void Find_IgnoresAShortBassHitBeforeTheDrop()
    {
        var drops = WaveformDropFinder.Find(Waveform((16, 17), (32, 64)), Samples, Duration, Bpm, Downbeat);
        Assert.Equal(At(32), Assert.Single(drops).Time);
    }

    [Fact]
    public void Find_HasNoAnswer_WithoutAStepInTheBass_OrWithoutAWaveform()
    {
        Assert.Empty(WaveformDropFinder.Find(Waveform((-1, Bars + 1)), Samples, Duration, Bpm, Downbeat));
        Assert.Empty(WaveformDropFinder.Find(new byte[Samples * 3], Samples, Duration, Bpm, Downbeat));
        Assert.Empty(WaveformDropFinder.Find(null, 0, Duration, Bpm, Downbeat));
        Assert.Empty(WaveformDropFinder.Find(new byte[10], Samples, Duration, Bpm, Downbeat));
        Assert.Empty(WaveformDropFinder.Find(TwoDrops(), Samples, Duration, 0, Downbeat));
    }

    [Fact]
    public void Find_DoesNotJumpOneBeatEarly_OnPreDropFillOrRiser()
    {
        var blob = new byte[Samples * 3];
        for (int i = 0; i < Samples; i++)
        {
            double bar = (i / 8.0 - Downbeat) / Bar;
            byte low = bar >= 32 && bar < 64 ? (byte)200
                : bar >= 31.75 && bar < 32 ? (byte)115
                : bar >= 16 && bar < 31.75 ? (byte)30
                : (byte)40;
            blob[i] = low;
            blob[Samples + i] = blob[2 * Samples + i] = 90;
        }

        var drops = WaveformDropFinder.Find(blob, Samples, Duration, Bpm, Downbeat);

        Assert.Equal(At(32), Assert.Single(drops).Time, 3);
    }

    [Fact]
    public void Find_DoesNotJumpOneBeatEarly_OnSilenceGapThenPreDropSwell()
    {
        var blob = new byte[Samples * 3];
        for (int i = 0; i < Samples; i++)
        {
            double bar = (i / 8.0 - Downbeat) / Bar;
            byte low = bar >= 32 && bar < 64 ? (byte)200
                : bar >= 31.75 && bar < 32 ? (byte)105
                : bar >= 31.5 && bar < 31.75 ? (byte)10
                : bar >= 24 && bar < 31.5 ? (byte)80
                : (byte)40;
            blob[i] = low;
            blob[Samples + i] = blob[2 * Samples + i] = 90;
        }

        var drops = WaveformDropFinder.Find(blob, Samples, Duration, Bpm, Downbeat);

        Assert.Equal(At(32), Assert.Single(drops).Time, 3);
    }

    [Fact]
    public void Find_TrustedBarPhase_StaysOnBeatOne_DespiteLoudPreDropFill_ButRescuesSilentBeatOne()
    {
        var loudFill = new byte[Samples * 3];
        var silentBeatOne = new byte[Samples * 3];
        for (int i = 0; i < Samples; i++)
        {
            double bar = (i / 8.0 - Downbeat) / Bar;
            loudFill[i] = bar >= 32 && bar < 64 ? (byte)200
                : bar >= 31.75 && bar < 32 ? (byte)135
                : bar >= 16 && bar < 31.75 ? (byte)30
                : (byte)40;
            silentBeatOne[i] = bar >= 32.25 && bar < 64 ? (byte)200
                : bar >= 32 && bar < 32.25 ? (byte)20
                : (byte)40;
            loudFill[Samples + i] = loudFill[2 * Samples + i] = 90;
            silentBeatOne[Samples + i] = silentBeatOne[2 * Samples + i] = 90;
        }

        var keptDrops = WaveformDropFinder.Find(loudFill, Samples, Duration, Bpm, Downbeat, trustBarPhase: true);
        var rescuedDrops = WaveformDropFinder.Find(silentBeatOne, Samples, Duration, Bpm, Downbeat, trustBarPhase: true);

        Assert.Equal(At(32), Assert.Single(keptDrops).Time, 3);
        Assert.Equal(At(32.25), Assert.Single(rescuedDrops).Time, 3);
    }

    [Fact]
    public void Find_UsesVariableBeatTimes_WhenProvided()
    {
        var beatTimes = new double[Bars * 4];
        beatTimes[0] = Downbeat;
        double driftedBeat = 0.5 + 0.35 / 64.0;
        for (int i = 1; i < beatTimes.Length; i++)
        {
            double step = i >= 16 * 4 && i < 32 * 4 ? driftedBeat : 0.5;
            beatTimes[i] = beatTimes[i - 1] + step;
        }
        double duration = beatTimes[^1] + 0.5;
        int samples = (int)Math.Round(duration * 8);
        double dropStart = beatTimes[32 * 4];
        double dropEnd = beatTimes[64 * 4];
        var blob = new byte[samples * 3];
        for (int i = 0; i < samples; i++)
        {
            double t = i / 8.0;
            blob[i] = (byte)(t >= dropStart && t < dropEnd ? 200 : 40);
            blob[samples + i] = blob[2 * samples + i] = 90;
        }

        var drops = WaveformDropFinder.Find(blob, samples, duration, Bpm, Downbeat, beatTimes: beatTimes);

        Assert.Equal(dropStart, Assert.Single(drops).Time, 3);
    }

    [Fact]
    public void Find_NonIntegerBpm128_FindsExactDropBeat()
    {
        const double bpm = 128.0, bar = 240.0 / bpm, downbeat = 0.3;
        double duration = downbeat + Bars * bar;
        int samples = (int)Math.Round(duration * 8);
        var blob = new byte[samples * 3];
        for (int i = 0; i < samples; i++)
        {
            double b = (i / 8.0 - downbeat) / bar;
            bool loud = (b >= 32 && b < 64) || (b >= 80 && b < 112);
            blob[i] = (byte)(loud ? 200 : 40);
            blob[samples + i] = blob[2 * samples + i] = 90;
        }

        var drops = WaveformDropFinder.Find(blob, samples, duration, bpm, downbeat);

        Assert.Equal(2, drops.Count);
        Assert.Equal(downbeat + 32 * bar, drops[0].Time, 3);
        Assert.Equal(downbeat + 80 * bar, drops[1].Time, 3);
    }

    [Theory]
    [InlineData(GridWriteRules.SourceRekordbox, false, true)]
    [InlineData(GridWriteRules.SourceUser, false, true)]
    [InlineData(GridWriteRules.SourceAnalysis, true, true)]
    [InlineData(GridWriteRules.SourceAnalysis, false, false)]
    public void Builder_PopulatesBeatTimesAndTrustBarPhase(string gridSource, bool gridVerified, bool expectedTrust)
    {
        var f = Features();
        f.BeatGridJson = "[0.5, 1.0, 1.5, 2.0]";
        f.GridSource = gridSource;
        f.GridVerified = gridVerified;

        var built = AnalysisPipelineResultBuilder.Build(f);

        Assert.Equal(new[] { 0.5, 1.0, 1.5, 2.0 }, built.BeatTimes);
        Assert.Equal(expectedTrust, built.TrustBarPhase);
    }

    private static AudioFeaturesEntity Features(string hash = "h") => new()
    {
        TrackUniqueHash = hash,
        Bpm = (float)Bpm,
        TrackDuration = Duration,
        DownbeatOffsetSeconds = Downbeat,
        WaveformBlob = TwoDrops(),
        WaveformBlobSampleCount = Samples,
        AnalysisVersion = WaveformExtractionService.CurrentWaveformVersion,
        SubBassReturnTimestampsJson = "[100.5]", // a false return, halfway the first drop section
    };

    private static TrackPhraseEntity[] Phrases(string hash, string source) => new[]
    {
        Phrase(hash, source, PhraseType.Intro, 0, 24), Phrase(hash, source, PhraseType.Drop, 24, 56),
        Phrase(hash, source, PhraseType.Breakdown, 56, 72), Phrase(hash, source, PhraseType.Drop, 72, 104),
        Phrase(hash, source, PhraseType.Outro, 104, 128),
    };

    private static TrackPhraseEntity Phrase(string hash, string source, PhraseType type, int from, int to) => new()
    {
        TrackUniqueHash = hash, Source = source, Type = type, Label = type.ToString(), OrderIndex = from, Confidence = 0.9f,
        StartTimeSeconds = (float)At(from), EndTimeSeconds = (float)At(to),
    };

    [Fact]
    public void Generator_PutsTheDropsWhereTheBassReturns()
    {
        var (cues, path) = Generator().GenerateCuesWithPath("h", AnalysisPipelineResultBuilder.Build(Features()), Downbeat);

        Assert.Equal(CueGenerationPath.Dsp, path);
        Assert.Equal(At(32), Drop(cues, 1), 3);
        Assert.Equal(At(80), Drop(cues, 2), 3);
    }

    [Theory]
    [InlineData("Heuristic", 32)]     // ORBIT's own sections yield to the waveform
    [InlineData("RekordboxPSSI", 24)] // Rekordbox's and your own phrases stay in charge
    [InlineData("User", 24)]
    public void Generator_LetsOnlyOrbitsOwnPhrasesYield(string source, int expectedBar)
    {
        var phrases = PhraseSourceResolver.Resolve(Phrases("h", source), Duration);
        var cues = Generator().GenerateCues("h", AnalysisPipelineResultBuilder.Build(Features(), phrases), Downbeat);

        Assert.Equal(At(expectedBar), Drop(cues, 1), 3);
    }

    [Fact]
    public void Builder_LeavesOutAWaveformFromBeforeTheRewrite()
    {
        var old = Features();
        old.AnalysisVersion = "Essentia-2.1-beta5";

        Assert.Null(AnalysisPipelineResultBuilder.Build(old).Waveform);
        Assert.NotNull(AnalysisPipelineResultBuilder.Build(Features()).Waveform);
    }

    /// <summary>Generating through the CUE-DETR service used to leave out every phrase, Rekordbox's included.</summary>
    [Fact]
    public async Task CueDetrRegenerate_UsesTheTracksPhrases()
    {
        var hash = Guid.NewGuid().ToString("N");
        await using (var db = new AppDbContext())
        {
            db.AudioFeatures.Add(Features(hash));
            db.TrackPhrases.AddRange(Phrases(hash, "RekordboxPSSI"));
            await db.SaveChangesAsync();
        }
        try
        {
            var database = new DatabaseService(
                NullLogger<DatabaseService>.Instance,
                new SchemaMigratorService(NullLogger<SchemaMigratorService>.Instance),
                new TrackRepository(NullLogger<TrackRepository>.Instance),
                new Mock<IFileWriteService>().Object);
            using var model = new CueDetrService(NullLogger<CueDetrService>.Instance, "missing.onnx");
            var service = new CueDetrCueService(database, Generator(), model, new Factory(), NullLogger<CueDetrCueService>.Instance);

            var result = await service.RegenerateAsync(hash, null, CueSourceMode.Orbit);

            Assert.True(result.Success, result.Error);
            await using var db = new AppDbContext();
            var cues = await db.CuePoints.Where(c => c.TrackUniqueHash == hash).ToListAsync();
            Assert.Equal(At(24), Drop(cues, 1), 3);
        }
        finally
        {
            await using var db = new AppDbContext();
            await db.AudioFeatures.Where(f => f.TrackUniqueHash == hash).ExecuteDeleteAsync();
            await db.TrackPhrases.Where(f => f.TrackUniqueHash == hash).ExecuteDeleteAsync();
            await db.CuePoints.Where(f => f.TrackUniqueHash == hash).ExecuteDeleteAsync();
        }
    }

    private sealed class Factory : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new();
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(new AppDbContext());
    }
}
