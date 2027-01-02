using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NAudio.Wave;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.AudioAnalysis;
using SLSKDONET.Services.EditLab;
using Xunit;

namespace SLSKDONET.Tests.Services.EditLab;

/// <summary>Track blends: what gets laid out, and what comes out of the renderer.</summary>
[Collection(Audio.PlayableAudioCacheCollection.Name)]
public sealed class BlendLayoutTests : IDisposable
{
    private const int Rate = 44100;
    private static readonly EditStem[] Stems = { EditStem.Vocals, EditStem.Drums, EditStem.Bass, EditStem.Other };
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "orbit-editlab-blend", Guid.NewGuid().ToString("N"));

    public BlendLayoutTests()
    {
        Directory.CreateDirectory(_dir);
        SLSKDONET.Services.Audio.PlayableAudio.CacheDirectory = Path.Combine(_dir, "cache");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* temp dir */ }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private string Wav(string name, double seconds, Func<long, double> sample)
    {
        var path = Path.Combine(_dir, name + ".wav");
        using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        var block = new float[(int)(seconds * Rate) * 2];
        for (int i = 0; i < block.Length; i++) block[i] = (float)sample(i / 2);
        w.WriteSamples(block, 0, block.Length);
        return path;
    }

    private static EditSource Source(string hash, double bpm, double seconds, string path = "", double downbeat = 0) =>
        new() { TrackHash = hash, Title = hash, Bpm = bpm, DurationSeconds = seconds, FilePath = path, SampleRate = Rate, DownbeatSeconds = downbeat };

    private static EditProject Project(EditSource a, EditSource b) =>
        new() { Bpm = a.Bpm, BaseTrackHash = a.TrackHash, Sources = { a, b } };

    private static EditProject Blend(EditSource a, EditSource b, double outBar, double inBar, int bars, bool stems, BlendRecipe? recipe = null)
    {
        var p = Project(a, b);
        p.Blend = new BlendSettings
        {
            TrackA = a.TrackHash, TrackB = b.TrackHash, OutBar = outBar, InBar = inBar, LengthBars = bars, UseStems = stems,
            Moves = BlendRecipe.CompleteMoves((recipe ?? BlendRecipe.BuiltIn[0]).Moves),
        };
        BlendLayout.Apply(p);
        return p;
    }

    private static float[] RenderMono(EditProject p, double fromSeconds, double seconds)
    {
        var plan = EditRenderPlan.Compile(p, Rate);
        Assert.Empty(plan.Problems);
        using var r = new EditTimelineRenderer(plan, (long)Math.Round(fromSeconds * Rate), throwOnVoiceError: true);
        var buf = new float[(int)(seconds * Rate) * 2];
        r.Read(buf, 0, buf.Length);
        return Enumerable.Range(0, buf.Length / 2).Select(i => buf[i * 2]).ToArray();
    }

    private static double Rms(IEnumerable<float> s) => Math.Sqrt(s.Average(v => (double)v * v));

    private static EditClip ClipOn(EditProject p, string lane) => p.Lanes.Single(l => l.Name == lane).Clips.Single();

    // ── layout ───────────────────────────────────────────────────────────────

    [Fact]
    public void Layout_PlaysAThenTheLayersThenB_OnTheRightSourcePositions()
    {
        // A 120 BPM (2 s bars), downbeat 0.5 s. B 126 BPM, downbeat 1 s.
        var p = Blend(Source("a", 120, 200, downbeat: 0.5), Source("b", 126, 200, downbeat: 1), outBar: 64, inBar: 8, bars: 16, stems: true);

        // A starts a bar early so the half second before its downbeat is kept.
        var bodyA = ClipOn(p, "A · a");
        Assert.Equal((0.0, 65.0), (bodyA.StartBar, bodyA.EndBar));
        Assert.Equal(0.5 - 2, bodyA.SourceInSeconds, 9);

        // "Bass swap": both basses cut at the halfway beat, bar 73 of the project.
        var bassA = ClipOn(p, "A bass");
        var bassB = ClipOn(p, "B bass");
        Assert.Equal(73, bassA.EndBar, 9);
        Assert.Equal(73, bassB.StartBar + bassB.FadeInBars, 9);
        double barB = 4 * 60 / 126.0;
        Assert.Equal(1 + 8 * barB + (bassB.StartBar - 65) * barB, bassB.SourceInSeconds, 9);

        var bodyB = ClipOn(p, "B · b");
        Assert.Equal(81, bodyB.StartBar, 9);
        Assert.Equal(1 + 24 * barB, bodyB.SourceInSeconds, 9);
        Assert.Equal(200, bodyB.SourceInSeconds + bodyB.LengthBars * barB, 6); // to the very end of B
        Assert.Equal((61.0, 85.0), (p.LoopStartBar!.Value, p.LoopEndBar!.Value));
        Assert.True(p.Limiter);
    }

    [Fact]
    public void Suggest_LeavesAtTheOutro_AndLandsTheDropAtTheEnd()
    {
        var a = Source("a", 120, 240);
        a.Phrases.Add(new EditPhrase { Label = "Intro", StartSeconds = 0, DurationSeconds = 32 });
        a.Phrases.Add(new EditPhrase { Label = "Drop", StartSeconds = 64, DurationSeconds = 64 });
        a.Phrases.Add(new EditPhrase { Label = "Outro", StartSeconds = 192.02, DurationSeconds = 48 });
        var b = Source("b", 120, 240);
        b.Phrases.Add(new EditPhrase { Label = "Intro", StartSeconds = 0, DurationSeconds = 48 });
        b.Phrases.Add(new EditPhrase { Label = "Drop 1", StartSeconds = 48, DurationSeconds = 64 });

        var s = BlendLayout.Suggest(Project(a, b), a, b);
        Assert.Equal((96.0, 8.0, 16), (s.OutBar, s.InBar, s.LengthBars)); // B's bar 24 (the drop) is 16 bars after bar 8
        Assert.False(s.UseStems);
    }

    [Fact]
    public void Suggest_WithoutPhrases_StaysInsideBothTracks()
    {
        var a = Source("a", 120, 61);
        var b = Source("b", 120, 9);
        var p = Project(a, b);
        p.Blend = BlendLayout.Suggest(p, a, b);
        BlendLayout.Apply(p);
        Assert.Equal(2, p.Blend.LengthBars);
        Assert.True(p.Blend.OutBar + p.Blend.LengthBars <= 30.5);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(120, 0)]
    public void Blocker_ExplainsTracksThatWereNotAnalysed(double bpm, double seconds) =>
        Assert.Contains("Analyse it", BlendLayout.Blocker(Source("a", 120, 60), Source("b", bpm, seconds)));

    [Fact]
    public void HandEdits_AreNoticed_MutesAndTempoAreNot()
    {
        var p = Blend(Source("a", 120, 200, downbeat: 0.3), Source("b", 126, 200), 64, 8, 16, stems: true);
        p.Blend!.NudgeMs = 12;
        BlendLayout.Apply(p);
        Assert.True(BlendLayout.Matches(p));
        p.Lanes[1].Muted = true;
        p.Bpm = 123;
        Assert.True(BlendLayout.Matches(p));

        var id = p.Lanes[1].Id;
        BlendLayout.Apply(p);
        Assert.Equal((true, id), (p.Lanes[1].Muted, p.Lanes[1].Id)); // laying out again keeps the mute

        p.Lanes[2].Clips[0].GainDb = -3;
        Assert.False(BlendLayout.Matches(p));
        var reloaded = EditProjectStore.Deserialize(EditProjectStore.Serialize(p));
        Assert.Equal(p.Blend.Moves, reloaded.Blend!.Moves);
    }

    [Fact]
    public void LevelMatch_BringsBToA_AndNudgePlaysItLater()
    {
        var a = Source("a", 120, 200);
        var b = Source("b", 120, 200);
        (a.LoudnessLufs, b.LoudnessLufs) = (-9, -7.5);
        var p = Blend(a, b, 64, 0, 16, stems: false);
        Assert.Equal(-1.5, ClipOn(p, "B · b").GainDb);
        Assert.Equal(0, ClipOn(p, "A · a").GainDb);
        double before = ClipOn(p, "B · b").SourceInSeconds;
        p.Blend!.NudgeMs = 10;
        BlendLayout.Apply(p);
        Assert.Equal(before - 0.010, ClipOn(p, "B · b").SourceInSeconds, 9);
    }

    // ── sound ────────────────────────────────────────────────────────────────

    /// <summary>Busy but repeatable "music", low enough that two of them don't reach the limiter.</summary>
    private static double Music(long f, double root) =>
        0.1 * (Math.Sin(2 * Math.PI * root * f / Rate) + Math.Sin(2 * Math.PI * root * 7.3 * f / Rate) + Math.Sin(2 * Math.PI * root * 31.7 * f / Rate));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Joins_AreInaudible_WhenNothingMoves(bool stems)
    {
        // Track A never leaves and B is silent: through the join at 8 s the result must be A itself.
        var a = Source("a", 120, 40, Wav("a", 40, f => Music(f, 55)));
        var b = Source("b", 120, 40, Wav("b", 40, _ => 0));
        foreach (var (stem, share) in Stems.Zip(new[] { 0.4, 0.3, 0.2, 0.1 }))
        {
            a.StemPaths[stem] = Wav("a" + stem, 40, f => share * Music(f, 55));
            b.StemPaths[stem] = b.FilePath;
        }
        var stay = new BlendRecipe { Moves = Enum.GetValues<BlendLayer>().ToDictionary(l => l, _ => new BlendMove(1, 1, 0, 0)) };
        var p = Blend(a, b, outBar: 4, inBar: 0, bars: 4, stems, stay);

        var mono = RenderMono(p, 7.5, 2);
        for (int i = 0; i < mono.Length; i++) Assert.InRange(mono[i] - Music((long)(7.5 * Rate) + i, 55), -2e-4, 2e-4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void JoinIntoAStretchedB_HasNoDip(bool keyLock)
    {
        // B 124 → 120 BPM. Its level through the join (16 s) must stay what it is afterwards.
        var a = Source("a", 120, 40, Wav("a", 40, _ => 0));
        var b = Source("b", 124, 60, Wav("b", 60, f => Music(f, 110)));
        foreach (var stem in Stems)
        {
            a.StemPaths[stem] = a.FilePath;
            b.StemPaths[stem] = Wav("b" + stem, 60, f => 0.25 * Music(f, 110));
        }
        var p = Blend(a, b, outBar: 4, inBar: 0, bars: 4, stems: true, new BlendRecipe { Moves = Enum.GetValues<BlendLayer>().ToDictionary(l => l, _ => new BlendMove(1, 1, 0, 0)) });
        p.Blend!.KeyLock = keyLock;
        BlendLayout.Apply(p);

        var mono = RenderMono(p, 15, 3);
        double steady = Rms(mono.Skip(2 * Rate));
        int window = Rate / 20; // 50 ms
        var worst = Enumerable.Range(0, mono.Length / window).Select(i => Rms(mono.Skip(i * window).Take(window)) / steady).ToList();
        Assert.InRange(20 * Math.Log10(worst.Min()), keyLock ? -4 : -0.6, 0);
        Assert.InRange(20 * Math.Log10(worst.Max()), 0, keyLock ? 3.5 : 0.6);
    }

    [Fact]
    public void ShiftedClip_StartsAtFullLevel()
    {
        var src = Source("a", 120, 20, Wav("a", 20, f => 0.5 * Math.Sin(2 * Math.PI * 440 * f / Rate)));
        var p = new EditProject { Bpm = 123, Sources = { src }, BaseTrackHash = "a", Lanes = { new EditLane { Clips = { new EditClip { SourceHash = "a", SourceInSeconds = 4, LengthBars = 2 } } } } };
        var mono = RenderMono(p, 0, 3);
        double steady = Rms(mono.Skip(Rate).Take(Rate));
        Assert.InRange(Rms(mono.Take(Rate / 50)) / steady, 0.85, 1.15); // the first 20 ms
    }

    [Fact]
    public void BassSwap_CutsOnTheBeat_WithoutStems()
    {
        // A's bass is 50 Hz, B's is 90 Hz; both also carry a 3 kHz top.
        var a = Source("a", 120, 60, Wav("a", 60, f => 0.3 * Math.Sin(2 * Math.PI * 50 * f / Rate) + 0.1 * Math.Sin(2 * Math.PI * 3000 * f / Rate)));
        var b = Source("b", 120, 60, Wav("b", 60, f => 0.3 * Math.Sin(2 * Math.PI * 90 * f / Rate) + 0.1 * Math.Sin(2 * Math.PI * 3000 * f / Rate)));
        var p = Blend(a, b, outBar: 4, inBar: 0, bars: 4, stems: false);
        double swap = 8 + 4; // halfway through 8 s .. 16 s

        static double Level(float[] x, double hz) // amplitude at hz
        {
            double re = 0, im = 0;
            for (int i = 0; i < x.Length; i++)
            {
                re += x[i] * Math.Cos(2 * Math.PI * hz * i / Rate);
                im += x[i] * Math.Sin(2 * Math.PI * hz * i / Rate);
            }
            return 2 * Math.Sqrt(re * re + im * im) / x.Length;
        }

        var before = RenderMono(p, swap - 0.5, 0.4);
        var after = RenderMono(p, swap, 0.4);
        Assert.InRange(Level(before, 50), 0.28, 0.32);
        Assert.InRange(Level(before, 90), 0, 0.01);
        Assert.InRange(Level(after, 90), 0.28, 0.32);
        Assert.InRange(Level(after, 50), 0, 0.01);
    }

    [Fact]
    public void BandSplit_AddsUpToTheOriginal_AndSeparatesBass()
    {
        float[] Band(EditBand band, double hz)
        {
            var src = Source("a", 120, 4, Wav($"{band}{hz}", 4, f => 0.5 * Math.Sin(2 * Math.PI * hz * f / Rate)));
            return RenderMono(new EditProject { Bpm = 120, Sources = { src }, Lanes = { new EditLane { Clips = { new EditClip { SourceHash = "a", Band = band, LengthBars = 2 } } } } }, 0, 4);
        }

        foreach (double hz in new[] { 60.0, 180, 1000 })
        {
            float[] low = Band(EditBand.Low, hz), high = Band(EditBand.High, hz);
            for (int i = 0; i < low.Length - Rate / 10; i++)
                Assert.Equal(0.5 * Math.Sin(2 * Math.PI * hz * i / Rate), low[i] + high[i], 4);
            var (kept, removed) = hz < 180 ? (low, high) : (high, low);
            if (hz != 180) Assert.True(Rms(removed.Skip(Rate).Take(Rate)) < 0.005 * Rms(kept.Skip(Rate).Take(Rate)));
        }
    }

    [Fact]
    public void Limiter_HoldsPeaks_AndLeavesEverythingElseAlone()
    {
        double Loud(long f) => (f is > 30000 and < 32000 ? 1.8 : 0.9) * Math.Sin(2 * Math.PI * 200 * f / Rate);
        var src = Source("a", 120, 6, Wav("loud", 6, Loud));
        var p = new EditProject { Bpm = 120, Limiter = true, Sources = { src }, Lanes = { new EditLane { Clips = { new EditClip { SourceHash = "a", LengthBars = 3 } } } } };
        var mono = RenderMono(p, 0, 6);
        Assert.InRange(mono.Max(Math.Abs), 0.9, PeakLimiter.Ceiling + 1e-6);
        for (int i = 0; i < 29000; i++) Assert.Equal((float)Loud(i), mono[i]);
        for (int i = 5 * Rate; i < mono.Length; i++) Assert.Equal((float)Loud(i), mono[i]);
    }

    // ── real files ───────────────────────────────────────────────────────────

    private string Encode(string wav, string name, string args)
    {
        var path = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo(AudioIngestionPipeline.ResolveFfmpegPath(), $"-v error -y -i \"{wav}\" {args} \"{path}\"") { UseShellExecute = false };
        using var ffmpeg = Process.Start(psi)!;
        ffmpeg.WaitForExit();
        Assert.Equal(0, ffmpeg.ExitCode);
        return path;
    }

    /// <summary>A kick-like burst on every beat of 120 BPM.</summary>
    private static double Kick(long f)
    {
        double t = f % (Rate / 2) / (double)Rate;
        return 0.4 * Math.Exp(-t * 60) * Math.Sin(2 * Math.PI * 400 * t);
    }

    private static double PlayerDelaySeconds(string path)
    {
        using var reader = SLSKDONET.Services.Audio.PlayableAudio.Open(path, out _);
        var heard = new float[Rate * 2];
        reader.Read(heard, 0, heard.Length);
        return SLSKDONET.Services.Audio.DecoderOffsetEstimator.EstimateOffsetMs(Enumerable.Range(0, Rate).Select(i => (float)Kick(i)).ToArray(),
            Enumerable.Range(0, Rate).Select(i => heard[i * 2]).ToArray(), Rate) / 1000;
    }

    [Theory]
    [InlineData("a.mp3", "-c:a libmp3lame -b:a 320k", "b.flac", "-c:a flac")]
    [InlineData("a.flac", "-c:a flac", "b.aiff", "-c:a pcm_s24be")]
    [InlineData("a.aiff", "-c:a pcm_s16be", "b.mp3", "-c:a libmp3lame -q:a 0")]
    public async Task Mp3FlacAndAiff_LineUpToTheMillisecond(string nameA, string argsA, string nameB, string argsB)
    {
        if (!AudioIngestionPipeline.IsFfmpegAvailable()) return; // no ffmpeg on the CI machines
        var wav = Wav("kicks", 24, Kick);
        // The analysis puts the grid where the player plays the first kick: on Windows an MP3 comes later.
        EditSource Analysed(string hash, string path) => Source(hash, 120, 24, path, Math.Max(0, PlayerDelaySeconds(path)));
        var a = Analysed("a", Encode(wav, nameA, argsA));
        var b = Analysed("b", Encode(wav, nameB, argsB));
        var p = Blend(a, b, outBar: 4, inBar: 0, bars: 4, stems: false, BlendRecipe.BuiltIn[1]);

        var plan = await new EditLabSourceService(null, null, null).CompilePlanAsync(p);
        Assert.Empty(plan.Problems);

        float[] At(string path, double seconds)
        {
            using var r = new EditTimelineRenderer(new EditRenderPlan(Rate, plan.Clips.Where(c => c.AudioPath == path).ToList(), plan.SecondsPerBar, Array.Empty<string>()), (long)(seconds * Rate), true);
            var buf = new float[Rate * 2];
            r.Read(buf, 0, buf.Length);
            return Enumerable.Range(0, Rate).Select(i => buf[i * 2]).ToArray();
        }
        var files = plan.Clips.Select(c => c.AudioPath).Distinct().ToList();
        Assert.Equal(2, files.Count);
        foreach (var file in files)
        {
            var heard = At(file, 12); // the middle of the blend: both tracks are playing
            double offset = SLSKDONET.Services.Audio.DecoderOffsetEstimator.EstimateOffsetMs(Enumerable.Range(0, Rate).Select(i => (float)Kick(i)).ToArray(), heard, Rate);
            Assert.InRange(offset, -1, 1);
        }
    }

    [Theory]
    [InlineData(EditRenderFormat.Wav)]
    [InlineData(EditRenderFormat.Flac)]
    [InlineData(EditRenderFormat.Aiff)]
    [InlineData(EditRenderFormat.Mp3)]
    public async Task EveryExportFormat_WritesAPlayableFile(EditRenderFormat format)
    {
        if (format != EditRenderFormat.Wav && !AudioIngestionPipeline.IsFfmpegAvailable()) return; // no ffmpeg on the CI machines
        var wav = Wav("kicks", 24, Kick);
        var p = Blend(Source("a", 120, 24, wav), Source("b", 120, 24, wav), 4, 0, 4, stems: false);
        var plan = EditRenderPlan.Compile(p, Rate);
        var path = Path.Combine(_dir, "out" + EditOfflineRenderer.ExtensionOf(format));
        var result = await EditOfflineRenderer.RenderAsync(plan, path, format, 0, 10 * Rate);
        Assert.Equal(0, result.ClippedSamples);
        using var tags = TagLib.File.Create(path);
        Assert.InRange(tags.Properties.Duration.TotalSeconds, 9.9, 10.1);
        Assert.Equal(format == EditRenderFormat.Mp3 ? 320 : tags.Properties.AudioBitrate, tags.Properties.AudioBitrate);
    }

    // ── own blends ───────────────────────────────────────────────────────────

    [Fact]
    public async Task OwnBlends_AreSavedReplacedAndDeleted()
    {
        var store = new BlendRecipeStore(_dir);
        Assert.Empty(await store.LoadAsync());
        var recipe = new BlendRecipe { Name = " Mine ", Moves = { [BlendLayer.Bass] = new(0.1, 0.2, 0.3, 0.4) } };
        await store.SaveAsync(recipe);
        recipe.Name = "MINE";
        recipe.Moves[BlendLayer.Bass] = new(0.9, 0.5, -1, double.NaN); // out of range: made valid
        await store.SaveAsync(recipe);

        var saved = Assert.Single(await new BlendRecipeStore(_dir).LoadAsync());
        Assert.Equal("MINE", saved.Name);
        Assert.Equal(new BlendMove(0.9, 0.9, 0, 0), saved.Moves[BlendLayer.Bass]);
        Assert.Equal(5, saved.Moves.Count);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(new BlendRecipe { Name = "bass swap" }));
        await store.DeleteAsync("mine");
        Assert.Empty(await store.LoadAsync());
    }

    [Fact]
    public async Task AnUnreadableFile_IsNeverOverwritten()
    {
        var path = Path.Combine(_dir, "blend-recipes.json");
        await File.WriteAllTextAsync(path, "{ broken");
        var store = new BlendRecipeStore(_dir);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new BlendRecipe { Name = "New" }));
        Assert.Equal("{ broken", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public void BuiltInBlends_EndWithAGoneAndBComplete()
    {
        foreach (var recipe in BlendRecipe.BuiltIn)
        {
            Assert.Equal(5, recipe.Moves.Count);
            Assert.All(recipe.Moves.Values, m => Assert.Equal(m, m.Normalized()));
            Assert.True(recipe.Moves[BlendLayer.Bass].OutTo <= recipe.Moves[BlendLayer.Bass].InTo, "two basslines at once in " + recipe.Name);
        }
    }
}
