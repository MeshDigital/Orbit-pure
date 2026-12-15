using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Services.Similarity;
using Xunit;

namespace SLSKDONET.Tests.Services.Similarity;

public class ClapAudioEmbeddingExtractorTests
{
    [Fact]
    public void MelSpectrogram_ProducesExpectedShapeAndFrequencySelectivity()
    {
        // 1 kHz pure sine for 1 second (short clip exercises repeatpad -> 10 s -> 1001x64).
        var wave = new float[ClapMelSpectrogramExtractor.SampleRate];
        for (int i = 0; i < wave.Length; i++)
            wave[i] = (float)Math.Sin(2.0 * Math.PI * 1000.0 * i / ClapMelSpectrogramExtractor.SampleRate);

        var mel = ClapMelSpectrogramExtractor.ExtractSingleChunk(wave);

        Assert.Equal(ClapMelSpectrogramExtractor.FrameCount * ClapMelSpectrogramExtractor.MelBins, mel.Length);
        Assert.All(mel, v => Assert.True(float.IsFinite(v)));

        // Inspect middle frame (frame 500): peak mel bin around 1 kHz should be well above silence floor (-100 dB).
        int row = 500 * ClapMelSpectrogramExtractor.MelBins;
        float maxBin = float.MinValue;
        float minBin = float.MaxValue;
        for (int m = 0; m < ClapMelSpectrogramExtractor.MelBins; m++)
        {
            float v = mel[row + m];
            if (v > maxBin) maxBin = v;
            if (v < minBin) minBin = v;
        }
        Assert.True(maxBin > minBin + 30f, $"Expected clear tonal peak in mel spectrogram (max={maxBin:0.1} dB, min={minBin:0.1} dB)");
    }

    [Fact]
    public void ExtractCrops_ProducesThreeCropsForLongTrackAndOneForShortTrack()
    {
        var shortClip = new float[ClapMelSpectrogramExtractor.SampleRate * 3]; // 3 s
        var longClip = new float[ClapMelSpectrogramExtractor.SampleRate * 40]; // 40 s

        Assert.Single(ClapMelSpectrogramExtractor.ExtractCrops(shortClip));
        Assert.Equal(3, ClapMelSpectrogramExtractor.ExtractCrops(longClip).Count);
    }

    [Fact]
    public void MoodGenreScorer_ScoresMoodsAndLinearGenreHeadWithBpm()
    {
        var emb = new float[ClapMoodGenreScorer.EmbeddingDimension];
        emb[0] = 1f;

        var moods = new Dictionary<string, float[]>
        {
            ["aggressive"] = MakeBasis(0),
            ["chill"] = MakeBasis(1),
        };
        var wDnb = new float[ClapMoodGenreScorer.EmbeddingDimension + 4];
        wDnb[0] = 1f;
        wDnb[ClapMoodGenreScorer.EmbeddingDimension + 1] = 2f; // >= 160 BPM feature
        var wHouse = new float[ClapMoodGenreScorer.EmbeddingDimension + 4];
        wHouse[1] = 1f;
        wHouse[ClapMoodGenreScorer.EmbeddingDimension + 3] = 2f; // 115-135 BPM feature

        var head = new ClapLinearGenreHead(
            new[] { "DrumAndBass", "House" },
            new[] { wDnb, wHouse },
            IncludeBpmFeatures: true);

        var scorer = new ClapMoodGenreScorer(moods, null, head);

        var moodScores = scorer.ScoreMoods(emb);
        Assert.True(moodScores["aggressive"] > 0.99f);
        Assert.True(moodScores["chill"] < 0.01f);

        var genreScores = scorer.ScoreGenres(emb, bpm: 174f);
        Assert.True(genreScores["DrumAndBass"] > genreScores["House"]);
        Assert.InRange(genreScores["DrumAndBass"] + genreScores["House"], 0.999f, 1.001f);
    }

    [Fact]
    public async Task Extractor_DegradesGracefullyWhenModelFileIsMissing()
    {
        using var extractor = new ClapAudioEmbeddingExtractor(
            NullLogger<ClapAudioEmbeddingExtractor>.Instance,
            modelPath: @"C:\nonexistent\clap_htsat_audio_fp32.onnx");

        Assert.False(extractor.IsAvailable);
        Assert.Null(extractor.ModelTag);

        var result = await extractor.ExtractAsync(new float[ClapMelSpectrogramExtractor.SampleRate * 2]);
        Assert.Null(result);
    }

    [Fact]
    public void Extractor_DoesNotLockOutFutureLoads_WhenModelWasMissingInitially()
    {
        var tempModel = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"orbit-clap-hotload-{Guid.NewGuid():N}.onnx");

        try
        {
            using var extractor = new ClapAudioEmbeddingExtractor(
                NullLogger<ClapAudioEmbeddingExtractor>.Instance,
                modelPath: tempModel);

            // Missing on first check: must remain false without permanently poisoning _loadAttempted.
            Assert.False(extractor.IsAvailable);
            Assert.False(extractor.HasAttemptedLoad);

            // Once a file lands on disk later in the same session, the next check tries to load it.
            System.IO.File.WriteAllBytes(tempModel, new byte[] { 0x00, 0x01, 0x02, 0x03 });
            Assert.False(extractor.IsAvailable);
            Assert.True(extractor.HasAttemptedLoad);
        }
        finally
        {
            if (System.IO.File.Exists(tempModel))
                System.IO.File.Delete(tempModel);
        }
    }

    [Fact]
    public void MoodGenreScorer_PicksUpLabelsInstalledWhileRunning()
    {
        // The model loads without a restart; labels read only at startup left tracks with an
        // embedding but no mood or genre, which still count as analysed.
        var dir = System.IO.Directory.CreateTempSubdirectory("orbit-clap-labels").FullName;
        try
        {
            var path = System.IO.Path.Combine(dir, "clap_text_prototypes.json");
            var scorer = ClapMoodGenreScorer.LoadWhenInstalled(() => (path, null));
            Assert.False(scorer.HasMoodPrototypes);
            Assert.Empty(scorer.ScoreMoods(MakeBasis(0)));

            System.IO.File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
            {
                moods = new { aggressive = MakeBasis(0), chill = MakeBasis(1) },
                genres = new { House = MakeBasis(0), Techno = MakeBasis(1) },
            }));

            Assert.True(scorer.HasMoodPrototypes);
            Assert.True(scorer.HasGenrePrototypes);
            Assert.True(scorer.ScoreMoods(MakeBasis(0))["aggressive"] > 0.99f);
            Assert.True(scorer.ScoreGenres(MakeBasis(0))["House"] > 0.99f);
        }
        finally
        {
            System.IO.Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MoodGenreScorer_DamagedLabels_AreReportedOnce_AndDoNotThrow()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "{ not json");
            var errors = new List<Exception>();
            var scorer = ClapMoodGenreScorer.LoadWhenInstalled(() => (path, null), errors.Add);

            Assert.False(scorer.HasMoodPrototypes);
            Assert.False(scorer.HasGenrePrototypes);
            Assert.Single(errors);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void ResampleTo48k_ReturnsIdentityAt48kAndScalesLengthFrom44100()
    {
        var input48k = new float[1000];
        Assert.Same(input48k, ClapMelSpectrogramExtractor.ResampleTo48k(input48k, 48_000));

        var input44k = new float[44_100];
        var resampled = ClapMelSpectrogramExtractor.ResampleTo48k(input44k, 44_100);
        Assert.Equal(48_000, resampled.Length);
    }

    private static float[] MakeBasis(int idx)
    {
        var v = new float[ClapMoodGenreScorer.EmbeddingDimension];
        v[idx] = 1f;
        return v;
    }
}
